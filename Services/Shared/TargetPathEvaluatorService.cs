using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MailArchiver.Models;
using Microsoft.Extensions.Options;

namespace MailArchiver.Services.Shared
{
    /// <summary>
    /// Decides where the original of an archived email is stored, relative to
    /// <c>RawMessages:FileSystem:BasePath</c>.
    /// <para>
    /// date-sender layout (default):
    /// <c>{yyyy}/{account}/{correspondent}/{yyyyMMddHHmmssffff}_{subject}.eml</c>, uncompressed.
    /// The account is the email address of the archive account the mail belongs to. The
    /// correspondent is the sender, or for outgoing mail the first recipient. Year and
    /// timestamp come from <see cref="ArchivedEmail.SentDate"/> as stored.
    /// </para>
    /// <para>
    /// id layout: <c>ab/cd/{id}.eml.gz</c>, see <see cref="RawMessagePathResolver"/>.
    /// </para>
    /// <para>
    /// Sender and subject come from the message, so they are sanitized into names that are
    /// valid and harmless on Windows, Linux and macOS. The result is a relative path with
    /// forward slashes, the form stored in <c>RawMessages.StoragePath</c>.
    /// </para>
    /// </summary>
    public class TargetPathEvaluatorService
    {
        /// <summary>Extension of a date-sender file.</summary>
        public const string PlainExtension = ".eml";

        /// <summary>Fallback correspondent of an incoming email without sender address.</summary>
        public const string UnknownSender = "_unknown-sender";

        /// <summary>Fallback correspondent of an outgoing email without recipients.</summary>
        public const string UnknownRecipient = "_unknown-recipient";

        /// <summary>Prefix of the fallback account folder, followed by the account id.</summary>
        public const string UnknownAccountPrefix = "_account-";

        /// <summary>Fallback for an empty subject.</summary>
        public const string NoSubject = "no-subject";

        /// <summary>Separator between the name and the email id appended on a collision.</summary>
        public const string CollisionSeparator = "__";

        private const int MaxCorrespondentChars = 100;
        private const int MaxCorrespondentBytes = 200;
        private const string TimestampFormat = "yyyyMMddHHmmssffff";

        private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        // 18 timestamp digits, underscore, anything, .eml - the file names this layout writes.
        private static readonly Regex DateSenderFileName = new(
            @"^\d{18}_.+\.eml$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private readonly RawMessagePathResolver _paths;
        private readonly int _maxSubjectChars;

        public TargetPathEvaluatorService(IOptions<RawMessageOptions> options, RawMessagePathResolver paths)
            : this(options.Value, paths)
        {
        }

        public TargetPathEvaluatorService(RawMessageOptions options, RawMessagePathResolver paths)
        {
            _paths = paths;
            Layout = RawMessageFileLayout.Normalize(options.FileSystem.Layout);
            _maxSubjectChars = Math.Clamp(options.FileSystem.MaxSubjectLength, 20, 150);
        }

        /// <summary>The normalized layout new files are written in.</summary>
        public string Layout { get; }

        /// <summary>
        /// Relative path the original of <paramref name="mail"/> is written to. The account
        /// folder comes from <c>mail.MailAccount</c>; when that is not loaded, use the overload
        /// that takes the account address.
        /// </summary>
        public string EvaluateTargetPath(ArchivedEmail mail) => EvaluateTargetPath(mail, disambiguate: false);

        /// <summary>
        /// Relative path the original of <paramref name="mail"/> is written to. With
        /// <paramref name="disambiguate"/> the email id is appended to the file name, the path
        /// used when the plain one is already taken by another email.
        /// </summary>
        public string EvaluateTargetPath(ArchivedEmail mail, bool disambiguate)
            => EvaluateTargetPath(mail, mail?.MailAccount?.EmailAddress, disambiguate);

        /// <summary>
        /// Relative path the original of <paramref name="mail"/> is written to, filed under the
        /// account with the email address <paramref name="accountAddress"/>. Without an address
        /// the account folder is <c>_account-{MailAccountId}</c>.
        /// </summary>
        public string EvaluateTargetPath(ArchivedEmail mail, string? accountAddress, bool disambiguate = false)
        {
            ArgumentNullException.ThrowIfNull(mail);

            if (Layout == RawMessageFileLayout.Id)
            {
                return _paths.GetRelativePath(mail.Id);
            }

            var sent = mail.SentDate;
            var year = sent.Year.ToString("D4", CultureInfo.InvariantCulture);
            var timestamp = sent.ToString(TimestampFormat, CultureInfo.InvariantCulture);

            var account = SanitizeSegment(
                accountAddress?.ToLowerInvariant(),
                MaxCorrespondentChars, MaxCorrespondentBytes,
                UnknownAccountPrefix + mail.MailAccountId.ToString(CultureInfo.InvariantCulture));

            var fallback = mail.IsOutgoing ? UnknownRecipient : UnknownSender;
            var correspondent = SanitizeSegment(
                SelectCorrespondent(mail)?.ToLowerInvariant(),
                MaxCorrespondentChars, MaxCorrespondentBytes, fallback);

            var subject = SanitizeSegment(mail.Subject, _maxSubjectChars, _maxSubjectChars * 2, NoSubject);
            var name = $"{timestamp}_{subject}";
            if (disambiguate)
            {
                name += CollisionSeparator + mail.Id.ToString(CultureInfo.InvariantCulture);
            }

            return $"{year}/{account}/{correspondent}/{name}{PlainExtension}";
        }

        /// <summary>
        /// Appends the email id to the file name of a relative path, keeping its extension:
        /// the path a file goes to when the evaluated one is taken. Gives the same result as
        /// <see cref="EvaluateTargetPath(ArchivedEmail, bool)"/> with disambiguate for a path
        /// that came from it.
        /// </summary>
        public static string AppendIdSuffix(string relativePath, int emailId)
        {
            var extension = relativePath.EndsWith(".eml.gz", StringComparison.OrdinalIgnoreCase)
                ? ".eml.gz"
                : Path.GetExtension(relativePath);
            var stem = relativePath[..^extension.Length];
            return stem + CollisionSeparator + emailId.ToString(CultureInfo.InvariantCulture) + extension;
        }

        /// <summary>Whether a file name (without directory) is one the date-sender layout writes.</summary>
        public static bool IsDateSenderFileName(string fileName) => DateSenderFileName.IsMatch(fileName);

        /// <summary>
        /// The address a file is filed under: the sender of an incoming email, the first
        /// recipient (To, then Cc, then Bcc) of an outgoing one. Null when there is none.
        /// </summary>
        public static string? SelectCorrespondent(ArchivedEmail mail)
        {
            if (!mail.IsOutgoing)
            {
                return FirstAddress(mail.From);
            }

            return FirstAddress(mail.To) ?? FirstAddress(mail.Cc) ?? FirstAddress(mail.Bcc);
        }

        /// <summary>
        /// Turns message content into one path segment: NFC, forbidden and control characters
        /// replaced, whitespace collapsed, trailing dots and spaces trimmed, Windows device
        /// names escaped, truncated on whole text elements to <paramref name="maxChars"/>
        /// characters and <paramref name="maxBytes"/> UTF-8 bytes. Returns
        /// <paramref name="fallback"/> when nothing usable is left.
        /// </summary>
        public static string SanitizeSegment(string? value, int maxChars, int maxBytes, string fallback)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return fallback;
            }

            var builder = new StringBuilder(value.Length);
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];

                // A lone surrogate cannot be encoded in a file name; a valid pair is kept.
                if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    builder.Append(c).Append(value[++i]);
                    continue;
                }

                if (char.IsSurrogate(c))
                {
                    builder.Append('_');
                }
                else if (c is '\t' or '\r' or '\n')
                {
                    builder.Append(' ');
                }
                else if (char.IsControl(c) || c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*')
                {
                    builder.Append('_');
                }
                else
                {
                    builder.Append(c);
                }
            }

            var text = Regex.Replace(builder.ToString().Normalize(NormalizationForm.FormC), " {2,}", " ");
            text = TrimEnds(text);

            if (text.Length == 0 || text == "." || text == "..")
            {
                return fallback;
            }

            var dot = text.IndexOf('.');
            var baseName = (dot >= 0 ? text[..dot] : text).TrimEnd();
            if (DeviceNames.Contains(baseName))
            {
                text = "_" + text;
            }

            text = TrimEnds(Truncate(text, maxChars, maxBytes));
            return text.Length == 0 ? fallback : text;
        }

        private static string? FirstAddress(string? addresses)
        {
            if (string.IsNullOrWhiteSpace(addresses))
            {
                return null;
            }

            foreach (var part in addresses.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = part.Trim();
                if (trimmed.Length > 0)
                {
                    return trimmed;
                }
            }

            return null;
        }

        /// <summary>Leading spaces, trailing spaces and dots (Windows drops trailing dots silently).</summary>
        private static string TrimEnds(string text) => text.TrimStart(' ').TrimEnd(' ', '.');

        private static string Truncate(string text, int maxChars, int maxBytes)
        {
            if (text.Length <= maxChars && Encoding.UTF8.GetByteCount(text) <= maxBytes)
            {
                return text;
            }

            var result = new StringBuilder();
            var bytes = 0;
            var elements = StringInfo.GetTextElementEnumerator(text);
            while (elements.MoveNext())
            {
                var element = elements.GetTextElement();
                var elementBytes = Encoding.UTF8.GetByteCount(element);
                if (result.Length + element.Length > maxChars || bytes + elementBytes > maxBytes)
                {
                    break;
                }

                result.Append(element);
                bytes += elementBytes;
            }

            return result.ToString();
        }
    }
}
