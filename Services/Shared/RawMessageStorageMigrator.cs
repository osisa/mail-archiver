using MailArchiver.Data;
using MailArchiver.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MailArchiver.Services.Shared
{
    /// <summary>Outcome of a storage migration run.</summary>
    public sealed record RawMessageMigrationResult(
        int Moved,
        int Skipped,
        int Failed,
        IReadOnlyList<string> Errors)
    {
        /// <summary>
        /// The emails that failed in this batch. They stay on the source backend, so a caller
        /// that loops over batches can exclude them from the next selection instead of retrying
        /// them (and reporting them again) until the source is drained.
        /// </summary>
        public IReadOnlyList<int> FailedEmailIds { get; init; } = Array.Empty<int>();

        /// <summary>
        /// Files moved (or, in a dry run, to be moved) by a relayout run: old and new relative
        /// path per email.
        /// </summary>
        public IReadOnlyList<RawMessageRelayoutMove> Moves { get; init; } = Array.Empty<RawMessageRelayoutMove>();

        /// <summary>
        /// Highest email id the run looked at; the next relayout batch starts after it. Zero
        /// when nothing was selected.
        /// </summary>
        public int LastEmailId { get; init; }

        public bool Success => Failed == 0;
    }

    /// <summary>One file of a relayout run: the email and its old and new relative path.</summary>
    public sealed record RawMessageRelayoutMove(int EmailId, string From, string To);

    /// <summary>
    /// Moves stored original messages between the Postgres and filesystem backends.
    /// <para>
    /// Every message is read through its current backend, verified against the recorded
    /// checksum, written through the target backend and only then removed from the source. A
    /// message whose content does not match its checksum is left where it is and reported, so a
    /// corrupt original is never propagated and never silently dropped.
    /// </para>
    /// <para>
    /// The run is batched and resumable: candidates are selected by the storage column, so an
    /// interrupted run can simply be started again and continues with what is still on the
    /// source backend.
    /// </para>
    /// </summary>
    public class RawMessageStorageMigrator
    {
        private readonly MailArchiverDbContext _context;
        private readonly RawMessageOptions _options;
        private readonly RawMessagePathResolver _paths;
        private readonly TargetPathEvaluatorService _targetPaths;
        private readonly ILogger<RawMessageStorageMigrator> _logger;

        public RawMessageStorageMigrator(
            MailArchiverDbContext context,
            IOptions<RawMessageOptions> options,
            RawMessagePathResolver paths,
            ILogger<RawMessageStorageMigrator> logger,
            TargetPathEvaluatorService? targetPaths = null)
        {
            _context = context;
            _options = options.Value;
            _paths = paths;
            _targetPaths = targetPaths ?? new TargetPathEvaluatorService(_options, paths);
            _logger = logger;
        }

        /// <summary>
        /// Moves up to <paramref name="batchSize"/> messages from <paramref name="from"/> to
        /// <paramref name="to"/>. Pass null for either to use the configured backend.
        /// <paramref name="excludeEmailIds"/> skips rows a previous batch already failed on.
        /// </summary>
        public async Task<RawMessageMigrationResult> MigrateAsync(
            string? from = null,
            string? to = null,
            int batchSize = 200,
            CancellationToken cancellationToken = default,
            IReadOnlyCollection<int>? excludeEmailIds = null)
        {
            var source = RawMessageStorage.Normalize(from ?? _options.EffectiveStorage);
            var target = RawMessageStorage.Normalize(to ?? _options.EffectiveStorage);

            if (source == target)
            {
                return new RawMessageMigrationResult(0, 0, 0, Array.Empty<string>());
            }

            var moved = 0;
            var failed = 0;
            var errors = new List<string>();
            var failedEmailIds = new List<int>();

            var query = _context.RawMessages.Where(r => r.StorageType == source);
            if (excludeEmailIds is { Count: > 0 })
            {
                var excluded = excludeEmailIds.ToList();
                query = query.Where(r => !excluded.Contains(r.ArchivedEmailId));
            }

            if (target == RawMessageStorage.FileSystem)
            {
                // The file is named after the email (account, sender, date, subject).
                query = query.Include(r => r.ArchivedEmail).ThenInclude(e => e.MailAccount);
            }

            var candidates = await query
                .OrderBy(r => r.ArchivedEmailId)
                .Take(batchSize)
                .ToListAsync(cancellationToken);

            // Files to remove once the batch is committed. Deleting them earlier would destroy
            // the only copy if the save below fails.
            var filesToDelete = new List<string>();

            foreach (var row in candidates)
            {
                try
                {
                    if (target == RawMessageStorage.FileSystem)
                    {
                        await MoveToFileSystemAsync(row, cancellationToken);
                    }
                    else
                    {
                        await MoveToPostgresAsync(row, cancellationToken, filesToDelete);
                    }

                    moved++;
                }
                catch (Exception ex) when (ex is RawMessageIntegrityException or IOException
                    or UnauthorizedAccessException or InvalidDataException)
                {
                    failed++;
                    failedEmailIds.Add(row.ArchivedEmailId);
                    errors.Add($"Email {row.ArchivedEmailId}: {ex.Message}");
                    _logger.LogError(ex,
                        "Raw message storage migration failed for email {EmailId}", row.ArchivedEmailId);
                }
            }

            if (moved > 0)
            {
                await _context.SaveChangesAsync(cancellationToken);

                // Only now is the database the authoritative copy of these messages.
                DeleteFiles(filesToDelete);
            }

            var skipped = candidates.Count - moved - failed;

            _logger.LogInformation(
                "Raw message storage migration {From} -> {To}: {Moved} moved, {Skipped} skipped, {Failed} failed",
                source, target, moved, skipped, failed);

            return new RawMessageMigrationResult(moved, skipped, failed, errors)
            {
                FailedEmailIds = failedEmailIds
            };
        }

        /// <summary>
        /// Moves files of the id layout (<c>ab/cd/{id}.eml.gz</c>) to the date-sender layout,
        /// up to <paramref name="batchSize"/> emails with an id above
        /// <paramref name="afterEmailId"/>.
        /// <para>
        /// Per file: read and verify against the recorded checksum, write the new uncompressed
        /// file, record the new path, and only after the batch is saved delete the old file. A
        /// crash at any point leaves every message readable; at worst an extra copy remains,
        /// which the orphan cleanup removes. A message that fails verification stays where it is
        /// and is reported.
        /// </para>
        /// <para>
        /// With <paramref name="dryRun"/> nothing is written; <see cref="RawMessageMigrationResult.Moves"/>
        /// lists what would happen. Callers loop with
        /// <see cref="RawMessageMigrationResult.LastEmailId"/> until nothing is selected.
        /// </para>
        /// </summary>
        public async Task<RawMessageMigrationResult> RelayoutAsync(
            int batchSize = 200,
            bool dryRun = false,
            int afterEmailId = 0,
            CancellationToken cancellationToken = default)
        {
            if (_targetPaths.Layout != RawMessageFileLayout.DateSender)
            {
                return new RawMessageMigrationResult(0, 0, 0, new[]
                {
                    "RawMessages:FileSystem:Layout is not date-sender; there is nothing to relayout to."
                });
            }

            var candidates = await _context.RawMessages
                .Include(r => r.ArchivedEmail).ThenInclude(e => e.MailAccount)
                .Where(r => r.StorageType == RawMessageStorage.FileSystem
                    && r.ArchivedEmailId > afterEmailId
                    && (r.StoragePath == null || r.StoragePath == "" || r.StoragePath.EndsWith(".eml.gz")))
                .OrderBy(r => r.ArchivedEmailId)
                .Take(batchSize)
                .ToListAsync(cancellationToken);

            var moved = 0;
            var failed = 0;
            var errors = new List<string>();
            var failedEmailIds = new List<int>();
            var moves = new List<RawMessageRelayoutMove>();
            var filesToDelete = new List<string>();

            foreach (var row in candidates)
            {
                var oldRelative = string.IsNullOrEmpty(row.StoragePath)
                    ? _paths.GetRelativePath(row.ArchivedEmailId)
                    : row.StoragePath;

                try
                {
                    var oldAbsolute = _paths.GetAbsolutePath(oldRelative);
                    if (!File.Exists(oldAbsolute))
                    {
                        throw new FileNotFoundException($"the message file is missing at {oldAbsolute}", oldAbsolute);
                    }

                    var bytes = RawMessageCodec.DecodeFromFile(
                        await File.ReadAllBytesAsync(oldAbsolute, cancellationToken), oldAbsolute, row.Size);
                    var actual = RawMessageCodec.ComputeSha256(bytes);
                    if (!string.Equals(actual, row.Sha256, StringComparison.Ordinal))
                    {
                        throw new RawMessageIntegrityException(row.ArchivedEmailId, row.Sha256, actual);
                    }

                    var newRelative = _targetPaths.EvaluateTargetPath(row.ArchivedEmail);
                    if (!dryRun)
                    {
                        newRelative = await FileSystemRawMessageStore.WriteFileAsync(
                            _paths, newRelative, row.ArchivedEmailId, bytes, cancellationToken);
                        row.StoragePath = newRelative;
                        filesToDelete.Add(oldAbsolute);
                    }

                    moves.Add(new RawMessageRelayoutMove(row.ArchivedEmailId, oldRelative, newRelative));
                    moved++;
                }
                catch (Exception ex) when (ex is RawMessageIntegrityException or IOException
                    or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
                {
                    failed++;
                    failedEmailIds.Add(row.ArchivedEmailId);
                    errors.Add($"Email {row.ArchivedEmailId}: {ex.Message}");
                    _logger.LogError(ex, "Relayout of the original message of email {EmailId} failed", row.ArchivedEmailId);
                }
            }

            if (!dryRun && moved > 0)
            {
                await _context.SaveChangesAsync(cancellationToken);

                // Only now does the database point at the new files.
                foreach (var path in filesToDelete)
                {
                    DeleteFiles(new[] { path });
                    FileSystemRawMessageStore.RemoveEmptyParents(_paths.BasePath, path);
                }
            }

            _logger.LogInformation(
                "Raw message relayout{DryRun}: {Moved} moved, {Failed} failed",
                dryRun ? " (dry run)" : string.Empty, moved, failed);

            return new RawMessageMigrationResult(moved, 0, failed, errors)
            {
                FailedEmailIds = failedEmailIds,
                Moves = moves,
                LastEmailId = candidates.Count > 0 ? candidates[^1].ArchivedEmailId : 0
            };
        }

        /// <summary>
        /// Number of messages still stored on a backend, i.e. the work a migration would have
        /// to do.
        /// </summary>
        public Task<int> CountAsync(string storage, CancellationToken cancellationToken = default)
        {
            var normalized = RawMessageStorage.Normalize(storage);
            return _context.RawMessages.CountAsync(r => r.StorageType == normalized, cancellationToken);
        }

        private async Task MoveToFileSystemAsync(RawMessage row, CancellationToken cancellationToken)
        {
            var bytes = RawMessageCodec.Decompress(row);

            // Verify before writing: a corrupt row must neither be copied nor deleted.
            var actual = RawMessageCodec.ComputeSha256(bytes);
            if (!string.Equals(actual, row.Sha256, StringComparison.Ordinal))
            {
                throw new RawMessageIntegrityException(row.ArchivedEmailId, row.Sha256, actual);
            }

            var relative = await FileSystemRawMessageStore.WriteFileAsync(
                _paths, _targetPaths.EvaluateTargetPath(row.ArchivedEmail), row.ArchivedEmailId, bytes, cancellationToken);

            // The column is cleared in the same save that flips the backend, so there is no
            // window in which the bytes exist nowhere.
            row.Content = null;
            row.StorageType = RawMessageStorage.FileSystem;
            row.StoragePath = relative;
        }

        private async Task MoveToPostgresAsync(
            RawMessage row, CancellationToken cancellationToken, List<string> filesToDelete)
        {
            var absolute = _paths.GetAbsolutePath(
                string.IsNullOrEmpty(row.StoragePath)
                    ? _paths.GetRelativePath(row.ArchivedEmailId)
                    : row.StoragePath);

            if (!File.Exists(absolute))
            {
                throw new FileNotFoundException(
                    $"the message file is missing at {absolute}", absolute);
            }

            var fileContent = await File.ReadAllBytesAsync(absolute, cancellationToken);
            var bytes = RawMessageCodec.DecodeFromFile(fileContent, absolute, row.Size);

            var actual = RawMessageCodec.ComputeSha256(bytes);
            if (!string.Equals(actual, row.Sha256, StringComparison.Ordinal))
            {
                throw new RawMessageIntegrityException(row.ArchivedEmailId, row.Sha256, actual);
            }

            // The database always keeps the bytes gzip-compressed.
            row.Content = RawMessageCodec.IsCompressedPath(absolute) ? fileContent : RawMessageCodec.Compress(bytes);
            row.StorageType = RawMessageStorage.Postgres;
            row.StoragePath = null;

            filesToDelete.Add(absolute);
        }

        private void DeleteFiles(IEnumerable<string> paths)
        {
            foreach (var path in paths)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex,
                        "Could not delete the old original message file {Path}; the orphan cleanup will retry", path);
                }
            }
        }
    }
}
