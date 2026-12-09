using MailArchiver.Data;
using MailArchiver.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MailArchiver.Services.Shared
{
    /// <summary>
    /// Removes original message files that no longer belong to any email.
    /// <para>
    /// The delete paths remove a message's file together with its row, but the two cannot be
    /// committed atomically: the file lives outside the database. Anything that interrupts the
    /// pair - a crash, a permission problem, a row deleted by hand, or a retention run from
    /// before this cleanup existed - leaves a file behind. This collector is the net under all
    /// of them: it trusts only the actual reference state, exactly like the attachment orphan
    /// cleanup does.
    /// </para>
    /// <para>
    /// Only files older than the grace period are removed, so an import that has just written a
    /// file but not yet committed its row is never collected.
    /// </para>
    /// </summary>
    public class RawMessageOrphanCollector
    {
        private readonly MailArchiverDbContext _context;
        private readonly RawMessagePathResolver _paths;
        private readonly RawMessageOptions _options;
        private readonly ILogger<RawMessageOrphanCollector> _logger;

        public RawMessageOrphanCollector(
            MailArchiverDbContext context,
            RawMessagePathResolver paths,
            IOptions<RawMessageOptions> options,
            ILogger<RawMessageOrphanCollector> logger)
        {
            _context = context;
            _paths = paths;
            _options = options.Value;
            _logger = logger;
        }

        /// <summary>Result of one collection run.</summary>
        public sealed record Result(int Scanned, int Removed, int Kept);

        /// <summary>
        /// Walks the base directory once and deletes every file that no row points at.
        /// </summary>
        public async Task<Result> CollectAsync(TimeSpan grace, CancellationToken cancellationToken)
        {
            var basePath = _paths.BasePath;
            if (!Directory.Exists(basePath))
            {
                return new Result(0, 0, 0);
            }

            // Files are checked against the database in batches, not by loading every row: an
            // archive with a million messages would otherwise hold a million paths in memory for
            // a walk that only needs to answer "does a row still point at this file?".
            var cutoff = DateTime.UtcNow - grace;
            var scanned = 0;
            var removed = 0;
            var kept = 0;

            // Candidates of the current batch, checked in one query each way.
            const int batchSize = 5000;
            var pending = new List<(string RelativePath, int? LegacyEmailId, string Path)>(batchSize);

            async Task FlushAsync()
            {
                if (pending.Count == 0)
                {
                    return;
                }

                // A file is referenced when a filesystem row records exactly its path. A file of
                // the id layout is also referenced by a row of its email that recorded no path,
                // because reads derive that path from the id.
                var relativePaths = pending.Select(p => p.RelativePath).Distinct().ToList();
                var referencedPaths = (await _context.RawMessages
                    .AsNoTracking()
                    .Where(r => r.StorageType == RawMessageStorage.FileSystem && relativePaths.Contains(r.StoragePath!))
                    .Select(r => r.StoragePath!)
                    .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

                var legacyIds = pending.Where(p => p.LegacyEmailId.HasValue).Select(p => p.LegacyEmailId!.Value).Distinct().ToList();
                var referencedLegacyIds = legacyIds.Count == 0
                    ? new HashSet<int>()
                    : (await _context.RawMessages
                        .AsNoTracking()
                        .Where(r => r.StorageType == RawMessageStorage.FileSystem
                            && legacyIds.Contains(r.ArchivedEmailId)
                            && (r.StoragePath == null || r.StoragePath == ""))
                        .Select(r => r.ArchivedEmailId)
                        .ToListAsync(cancellationToken)).ToHashSet();

                foreach (var (relativePath, legacyEmailId, path) in pending)
                {
                    // A .tmp file past the grace period is an interrupted write, never the
                    // stored original, even when the final file next to it is referenced.
                    var isTemp = path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
                    var referenced = !isTemp
                        && (referencedPaths.Contains(relativePath)
                            || (legacyEmailId.HasValue && referencedLegacyIds.Contains(legacyEmailId.Value)));
                    if (referenced)
                    {
                        kept++;
                        continue;
                    }

                    try
                    {
                        File.Delete(path);
                        removed++;
                        FileSystemRawMessageStore.RemoveEmptyParents(basePath, path);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning(ex, "Could not remove orphaned original message file {Path}", path);
                    }
                }

                pending.Clear();
            }

            foreach (var file in Directory.EnumerateFiles(basePath, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                scanned++;

                // A file written moments ago may belong to an import that has not committed its
                // row yet; a .tmp file is a write in progress and follows the same rule.
                if (File.GetLastWriteTimeUtc(file) > cutoff)
                {
                    kept++;
                    continue;
                }

                if (!IsMessageFile(file, out var legacyEmailId))
                {
                    // Not a file this feature wrote; leave it alone rather than guess.
                    kept++;
                    continue;
                }

                var relative = Path.GetRelativePath(basePath, file).Replace(Path.DirectorySeparatorChar, '/');
                pending.Add((relative, legacyEmailId, file));
                if (pending.Count >= batchSize)
                {
                    await FlushAsync();
                }
            }

            await FlushAsync();

            if (removed > 0)
            {
                _logger.LogInformation(
                    "Removed {Removed} orphaned original message file(s) that no email refers to " +
                    "({Kept} referenced, {Scanned} scanned)", removed, kept, scanned);
            }

            return new Result(scanned, removed, kept);
        }

        /// <summary>
        /// Whether a file is one this feature wrote: <c>{id}.eml.gz</c> of the id layout (its
        /// email id is returned) or <c>{yyyyMMddHHmmssffff}_{subject}.eml</c> of the date-sender
        /// layout, each optionally with the <c>.tmp</c> suffix of a write in progress. Anything
        /// else in the folder is never touched.
        /// </summary>
        private static bool IsMessageFile(string path, out int? legacyEmailId)
        {
            legacyEmailId = null;
            var name = StripTmp(Path.GetFileName(path));

            if (name.EndsWith(".eml.gz", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(name[..^7], out var emailId))
                {
                    legacyEmailId = emailId;
                    return true;
                }

                return false;
            }

            return TargetPathEvaluatorService.IsDateSenderFileName(name);
        }

        private static string StripTmp(string name)
            => name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }
}
