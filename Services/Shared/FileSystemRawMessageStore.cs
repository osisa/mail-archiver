using MailArchiver.Data;
using MailArchiver.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MailArchiver.Services.Shared
{
    /// <summary>
    /// Stores original messages as files next to the archive; the metadata row (checksum, size,
    /// capture source, relative path) stays in Postgres. Where a file goes is decided by
    /// <see cref="TargetPathEvaluatorService"/>: readable plain <c>.eml</c> names by default,
    /// or gzip files named after the email id. Reads always follow the path on the row, so both
    /// kinds can live side by side.
    /// </summary>
    public class FileSystemRawMessageStore : IRawMessageStore
    {
        private readonly MailArchiverDbContext _context;
        private readonly RawMessageOptions _options;
        private readonly RawMessagePathResolver _paths;
        private readonly TargetPathEvaluatorService _targetPaths;
        private readonly ILogger<FileSystemRawMessageStore> _logger;

        public FileSystemRawMessageStore(
            MailArchiverDbContext context,
            IOptions<RawMessageOptions> options,
            RawMessagePathResolver paths,
            ILogger<FileSystemRawMessageStore> logger,
            TargetPathEvaluatorService? targetPaths = null)
        {
            _context = context;
            _options = options.Value;
            _paths = paths;
            _targetPaths = targetPaths ?? new TargetPathEvaluatorService(_options, paths);
            _logger = logger;
        }

        public string StorageType => RawMessageStorage.FileSystem;

        public RawMessage? CreateRow(ArchivedEmail email, RawMessageCapture? capture)
        {
            if (!RawMessageCodec.ShouldStore(capture, _options))
            {
                return null;
            }

            var row = RawMessageCodec.CreateFileSystemBacked(
                capture, _options, _targetPaths.EvaluateTargetPath(email, AccountAddressOf(email)));
            if (row != null)
            {
                // The id is needed by PersistAsync to resolve a name collision; setting the
                // foreign key value is consistent with attaching the row to this email.
                row.ArchivedEmailId = email.Id;
            }

            return row;
        }

        /// <summary>
        /// Email address of the account a mail belongs to, for the account folder. The archive
        /// flow sets only <see cref="ArchivedEmail.MailAccountId"/>, so the account is taken from
        /// the change tracker or read from the database. The navigation is never set here: an
        /// untracked account attached to the mail would be inserted again on save.
        /// </summary>
        private string? AccountAddressOf(ArchivedEmail email)
        {
            if (email.MailAccount != null)
            {
                return email.MailAccount.EmailAddress;
            }

            if (email.MailAccountId <= 0)
            {
                return null;
            }

            return _context.MailAccounts.Local.FirstOrDefault(a => a.Id == email.MailAccountId)?.EmailAddress
                ?? _context.MailAccounts
                    .AsNoTracking()
                    .Where(a => a.Id == email.MailAccountId)
                    .Select(a => a.EmailAddress)
                    .FirstOrDefault();
        }

        /// <summary>
        /// Writes the message file. The row is saved after this call, so when the evaluated
        /// name is already taken by another email the path that was finally used is written
        /// back to <see cref="RawMessage.StoragePath"/>. A failure here leaves no row, so
        /// <see cref="ReadAsync"/> never points at a missing or half-written file.
        /// </summary>
        public async Task PersistAsync(RawMessage row, RawMessageCapture? capture)
        {
            if (!row.IsFileSystemBacked || capture == null || string.IsNullOrEmpty(row.StoragePath))
            {
                return;
            }

            row.StoragePath = await WriteFileAsync(_paths, row.StoragePath, row.ArchivedEmailId, capture.Bytes);
        }

        /// <summary>
        /// Writes <paramref name="message"/> to <paramref name="relativePath"/> and returns the
        /// relative path that was used.
        /// <para>
        /// The bytes go to a temporary name first and are then moved into place, so an
        /// interrupted write never leaves a half-written file under the final name. A
        /// date-sender name is never overwritten: if it is taken, the email id is appended
        /// (<see cref="TargetPathEvaluatorService.AppendIdSuffix"/>). That name is unique to the
        /// email, so it may replace a leftover of an earlier attempt for the same email. An id
        /// layout name is unique to the email as well and is overwritten, as before.
        /// </para>
        /// </summary>
        public static async Task<string> WriteFileAsync(
            RawMessagePathResolver paths,
            string relativePath,
            int emailId,
            byte[] message,
            CancellationToken cancellationToken = default)
        {
            var absolute = paths.GetAbsolutePath(relativePath);
            var directory = Path.GetDirectoryName(absolute);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temp = absolute + ".tmp";
            await File.WriteAllBytesAsync(temp, RawMessageCodec.EncodeForFile(message, relativePath), cancellationToken);

            var readableName = TargetPathEvaluatorService.IsDateSenderFileName(Path.GetFileName(relativePath));
            if (!readableName)
            {
                File.Move(temp, absolute, overwrite: true);
                return relativePath;
            }

            try
            {
                File.Move(temp, absolute, overwrite: false);
                return relativePath;
            }
            catch (IOException) when (File.Exists(absolute))
            {
                var unique = TargetPathEvaluatorService.AppendIdSuffix(relativePath, emailId);
                try
                {
                    File.Move(temp, paths.GetAbsolutePath(unique), overwrite: true);
                }
                catch
                {
                    TryDelete(temp);
                    throw;
                }

                return unique;
            }
            catch
            {
                TryDelete(temp);
                throw;
            }
        }

        public async Task<bool> ExistsAsync(int emailId)
        {
            var row = await _context.RawMessages
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.ArchivedEmailId == emailId);

            if (row == null)
            {
                return false;
            }

            // A row whose file vanished is not a stored original; report it as absent so the
            // caller falls back to the rebuilt .eml instead of hitting a 500.
            var absolute = ResolvePath(row);
            return absolute != null && File.Exists(absolute);
        }

        public async Task<RawMessageContent?> ReadAsync(int emailId)
        {
            var row = await _context.RawMessages
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.ArchivedEmailId == emailId);

            if (row == null)
            {
                return null;
            }

            var absolute = ResolvePath(row);
            if (absolute == null || !File.Exists(absolute))
            {
                _logger.LogWarning(
                    "Original message file for email {EmailId} is missing at {Path}", emailId, absolute ?? "(no path recorded)");
                return null;
            }

            var bytes = RawMessageCodec.DecodeFromFile(await File.ReadAllBytesAsync(absolute), absolute, row.Size);

            if (_options.FileSystem.VerifyChecksumOnRead)
            {
                var actual = RawMessageCodec.ComputeSha256(bytes);
                if (!string.Equals(actual, row.Sha256, StringComparison.Ordinal))
                {
                    _logger.LogError(
                        "Checksum mismatch for original message of email {EmailId} at {Path}: " +
                        "recorded {Expected}, file has {Actual}",
                        emailId, absolute, row.Sha256, actual);
                    throw new RawMessageIntegrityException(emailId, row.Sha256, actual);
                }
            }

            return new RawMessageContent(bytes, row.Sha256, row.Source, row.StorageType);
        }

        public async Task<string?> VerifyAsync(int emailId)
        {
            var row = await _context.RawMessages
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.ArchivedEmailId == emailId);

            if (row == null)
            {
                return null;
            }

            var absolute = ResolvePath(row);
            if (absolute == null)
            {
                return "no file path recorded";
            }

            if (!File.Exists(absolute))
            {
                return $"file missing at {absolute}";
            }

            var bytes = RawMessageCodec.DecodeFromFile(await File.ReadAllBytesAsync(absolute), absolute, row.Size);
            var actual = RawMessageCodec.ComputeSha256(bytes);

            return string.Equals(actual, row.Sha256, StringComparison.Ordinal)
                ? null
                : $"checksum mismatch (recorded {row.Sha256}, file has {actual})";
        }

        /// <summary>
        /// Absolute path of a row's file. An empty column falls back to the path the id layout
        /// derives from the email id, which keeps an id-layout row readable after a manual
        /// database fix-up. A readable name cannot be derived, so nothing is guessed for it.
        /// </summary>
        private string? ResolvePath(RawMessage row)
        {
            if (!string.IsNullOrEmpty(row.StoragePath))
            {
                return _paths.GetAbsolutePath(row.StoragePath);
            }

            return _targetPaths.Layout == RawMessageFileLayout.Id
                ? _paths.GetAbsolutePath(_paths.GetRelativePath(row.ArchivedEmailId))
                : null;
        }

        /// <summary>
        /// Reads the recorded file paths of the given emails. Call this before deleting the
        /// emails: the metadata rows go with them through the cascade, and a readable file name
        /// cannot be derived from the id afterwards. Every id gets an entry; one without a
        /// filesystem row carries no path.
        /// </summary>
        public async Task<IReadOnlyList<RawMessageFileRef>> CollectFilesAsync(
            IReadOnlyCollection<int> emailIds, CancellationToken cancellationToken = default)
        {
            if (emailIds.Count == 0)
            {
                return Array.Empty<RawMessageFileRef>();
            }

            var ids = emailIds.Distinct().ToList();
            var recorded = await _context.RawMessages
                .AsNoTracking()
                .Where(r => ids.Contains(r.ArchivedEmailId) && r.StorageType == RawMessageStorage.FileSystem)
                .Select(r => new { r.ArchivedEmailId, r.StoragePath })
                .ToDictionaryAsync(r => r.ArchivedEmailId, r => r.StoragePath, cancellationToken);

            return ids
                .Select(id => new RawMessageFileRef(id, recorded.TryGetValue(id, out var path) ? path : null))
                .ToList();
        }

        /// <summary>
        /// Deletes the message files of emails whose rows are already gone, using the paths
        /// <see cref="CollectFilesAsync"/> read before the deletion. An entry without a path
        /// falls back to the path the id layout derives from the email id, which finds every
        /// file the id layout wrote. Directories left empty are removed up to the base path.
        /// A file that cannot be removed is logged and left to the orphan collector.
        /// <para>
        /// Emails that still exist are skipped. That is what makes the call safe to place after
        /// a deletion that may have failed or rolled back: an original is never removed while
        /// its email is still in the archive.
        /// </para>
        /// </summary>
        public async Task DeleteAsync(IReadOnlyCollection<RawMessageFileRef> files, CancellationToken cancellationToken = default)
        {
            if (files.Count == 0)
            {
                return;
            }

            var ids = files.Select(f => f.EmailId).Distinct().ToList();

            // Only emails that are really gone; a failed or rolled-back deletion leaves its
            // email in place, and its original must survive with it.
            var stillPresent = (await _context.ArchivedEmails
                .AsNoTracking()
                .Where(e => ids.Contains(e.Id))
                .Select(e => e.Id)
                .ToListAsync(cancellationToken)).ToHashSet();

            foreach (var file in files)
            {
                if (stillPresent.Contains(file.EmailId))
                {
                    continue;
                }

                string absolute;
                try
                {
                    absolute = _paths.GetAbsolutePath(
                        string.IsNullOrEmpty(file.StoragePath) ? _paths.GetRelativePath(file.EmailId) : file.StoragePath);
                }
                catch (InvalidOperationException ex)
                {
                    _logger.LogWarning(ex, "Skipping the original message file of email {EmailId}", file.EmailId);
                    continue;
                }

                try
                {
                    if (File.Exists(absolute))
                    {
                        File.Delete(absolute);
                    }

                    RemoveEmptyParents(_paths.BasePath, absolute);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex,
                        "Could not delete the original message file of email {EmailId} at {Path}; " +
                        "the orphan cleanup will retry", file.EmailId, absolute);
                }
            }
        }

        /// <summary>
        /// Removes the directories above a deleted file that are now empty, stopping at (and
        /// never removing) <paramref name="basePath"/>. A directory that is not empty, or that
        /// another writer fills at the same moment, is left alone.
        /// </summary>
        public static void RemoveEmptyParents(string basePath, string absoluteFile)
        {
            var root = Path.GetFullPath(basePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var directory = Path.GetDirectoryName(Path.GetFullPath(absoluteFile));

            while (!string.IsNullOrEmpty(directory)
                && directory.Length > root.Length
                && directory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                try
                {
                    if (!Directory.Exists(directory) || Directory.EnumerateFileSystemEntries(directory).Any())
                    {
                        return;
                    }

                    // Sync clients such as OneDrive mark their folders read-only, and Windows
                    // refuses to remove a read-only directory even when it is empty.
                    var info = new DirectoryInfo(directory);
                    if (info.Attributes.HasFlag(FileAttributes.ReadOnly))
                    {
                        info.Attributes &= ~FileAttributes.ReadOnly;
                    }

                    Directory.Delete(directory, recursive: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return;
                }

                directory = Path.GetDirectoryName(directory);
            }
        }

        private static void TryDelete(string path)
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
                // A leftover .tmp file is collected by the orphan cleanup.
            }
        }
    }
}
