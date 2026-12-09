using MailArchiver.Models;
using MailArchiver.Services.Shared;
using Xunit;

namespace MailArchiver.Tests.Shared;

/// <summary>
/// Path evaluation for original message files: the date-sender pattern
/// <c>{yyyy}/{correspondent}/{yyyyMMddHHmmssffff}_{subject}.eml</c> and the sanitizing that
/// keeps message content from producing invalid or escaping paths.
/// </summary>
public class TargetPathEvaluatorServiceTests
{
    private static readonly string BasePath = Path.Combine(Path.GetTempPath(), "tpe-tests");

    private static TargetPathEvaluatorService Evaluator(
        string layout = RawMessageFileLayout.DateSender, int maxSubjectLength = 80)
    {
        var options = new RawMessageOptions
        {
            FileSystem = new RawMessageFileSystemOptions
            {
                BasePath = BasePath,
                Layout = layout,
                MaxSubjectLength = maxSubjectLength,
                ShardDepth = 2
            }
        };
        return new TargetPathEvaluatorService(options, new RawMessagePathResolver(options.FileSystem, BasePath));
    }

    private static ArchivedEmail Mail(
        string from = "Alice@Example.com",
        string subject = "Hello",
        DateTime? sent = null,
        bool outgoing = false,
        string to = "bob@example.com",
        string cc = "",
        string bcc = "",
        int id = 42) => new()
    {
        Id = id,
        MailAccountId = 7,
        MailAccount = new MailAccount { Id = 7, EmailAddress = "Archive@Example.com" },
        From = from,
        To = to,
        Cc = cc,
        Bcc = bcc,
        Subject = subject,
        SentDate = sent ?? new DateTime(2026, 12, 9, 9, 0, 0),
        IsOutgoing = outgoing
    };

    [Fact]
    public void DateSender_BuildsYearSenderTimestampSubject()
    {
        var path = Evaluator().EvaluateTargetPath(Mail(subject: "Re: Offer: Q1/2027?"));

        Assert.Equal("2026/archive@example.com/alice@example.com/202612090900000000_Re_ Offer_ Q1_2027_.eml", path);
    }

    [Fact]
    public void DateSender_TimestampKeepsTenThousandthsOfASecond()
    {
        var sent = new DateTime(2026, 1, 2, 3, 4, 5).AddTicks(1234_567); // 0.1234567 s

        var path = Evaluator().EvaluateTargetPath(Mail(sent: sent));

        Assert.Equal("2026/archive@example.com/alice@example.com/202601020304051234_Hello.eml", path);
    }

    [Fact]
    public void DateSender_YearComesFromTheSameValueAsTheTimestamp()
    {
        var path = Evaluator().EvaluateTargetPath(Mail(sent: new DateTime(2025, 12, 31, 23, 59, 59)));

        Assert.StartsWith("2025/", path);
        Assert.Contains("/20251231235959", path);
    }

    [Fact]
    public void AccountFolder_ComesFromTheAccountAddress()
    {
        var mail = Mail();
        mail.MailAccount = null;

        Assert.Equal("2026/archive@example.org/alice@example.com/202612090900000000_Hello.eml",
            Evaluator().EvaluateTargetPath(mail, "Archive@Example.org"));
        Assert.Equal("2026/_account-7/alice@example.com/202612090900000000_Hello.eml",
            Evaluator().EvaluateTargetPath(mail));
    }

    [Fact]
    public void AccountFolder_IsSanitized()
    {
        var path = Evaluator().EvaluateTargetPath(Mail(), "../evil:account");

        Assert.Equal(".._evil_account", path.Split('/')[1]);
    }

    [Fact]
    public void OutgoingMail_IsFiledUnderTheFirstRecipient()
    {
        var path = Evaluator().EvaluateTargetPath(
            Mail(from: "me@example.com", outgoing: true, to: "Carol@Example.org, dave@example.org"));

        Assert.Equal("2026/archive@example.com/carol@example.org/202612090900000000_Hello.eml", path);
    }

    [Fact]
    public void OutgoingMail_WithoutTo_UsesCcThenBcc()
    {
        Assert.Contains("/cc@example.org/", Evaluator().EvaluateTargetPath(
            Mail(outgoing: true, to: "", cc: "cc@example.org", bcc: "bcc@example.org")));
        Assert.Contains("/bcc@example.org/", Evaluator().EvaluateTargetPath(
            Mail(outgoing: true, to: " ", cc: "", bcc: "bcc@example.org")));
    }

    [Fact]
    public void MissingCorrespondentAndSubject_UseFallbacks()
    {
        Assert.Equal("2026/archive@example.com/_unknown-sender/202612090900000000_no-subject.eml",
            Evaluator().EvaluateTargetPath(Mail(from: "", subject: "")));
        Assert.Equal("2026/archive@example.com/_unknown-recipient/202612090900000000_no-subject.eml",
            Evaluator().EvaluateTargetPath(Mail(outgoing: true, to: "", subject: "   ")));
    }

    [Fact]
    public void Disambiguate_AppendsTheEmailId()
    {
        var evaluator = Evaluator();
        var mail = Mail(id: 4711);

        var plain = evaluator.EvaluateTargetPath(mail);
        var unique = evaluator.EvaluateTargetPath(mail, disambiguate: true);

        Assert.Equal("2026/archive@example.com/alice@example.com/202612090900000000_Hello__4711.eml", unique);
        Assert.Equal(unique, TargetPathEvaluatorService.AppendIdSuffix(plain, 4711));
    }

    [Fact]
    public void IdLayout_KeepsTheIdBasedPath()
    {
        Assert.Equal("42/00/42.eml.gz", Evaluator(RawMessageFileLayout.Id).EvaluateTargetPath(Mail()));
    }

    [Fact]
    public void UnknownLayoutValue_FallsBackToDateSender()
    {
        Assert.Equal(RawMessageFileLayout.DateSender, Evaluator("something").Layout);
        Assert.Equal(RawMessageFileLayout.Id, Evaluator(" ID ").Layout);
    }

    [Theory]
    [InlineData("a<b>c:d\"e/f\\g|h?i*j", "a_b_c_d_e_f_g_h_i_j")]
    [InlineData("tab\there\r\nnext", "tab here next")]
    [InlineData("bell\u0007char", "bell_char")]
    [InlineData("  many    spaces  ", "many spaces")]
    [InlineData("trailing dots...", "trailing dots")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("com1", "_com1")]
    [InlineData("CONSOLE", "CONSOLE")]
    [InlineData(".", "fallback")]
    [InlineData("..", "fallback")]
    [InlineData("...", "fallback")]
    [InlineData("", "fallback")]
    [InlineData(null, "fallback")]
    public void SanitizeSegment_ProducesSafeNames(string? input, string expected)
    {
        Assert.Equal(expected, TargetPathEvaluatorService.SanitizeSegment(input, 80, 160, "fallback"));
    }

    [Fact]
    public void SanitizeSegment_NormalizesToNfc()
    {
        var decomposed = "Cafe\u0301"; // e + combining acute

        Assert.Equal("Caf\u00e9", TargetPathEvaluatorService.SanitizeSegment(decomposed, 80, 160, "x"));
    }

    [Fact]
    public void SanitizeSegment_ReplacesLoneSurrogates()
    {
        Assert.Equal("a_b", TargetPathEvaluatorService.SanitizeSegment("a\ud800b", 80, 160, "x"));
    }

    [Fact]
    public void Subject_IsTruncatedToTheConfiguredLength()
    {
        var path = Evaluator(maxSubjectLength: 20).EvaluateTargetPath(Mail(subject: new string('x', 200)));

        Assert.EndsWith("_" + new string('x', 20) + ".eml", path);
    }

    [Fact]
    public void Subject_TruncationRespectsTheUtf8ByteLimit()
    {
        // 3 bytes per character: 80 characters would be 240 bytes, the limit is 160.
        var subject = new string('\u20ac', 100);

        var segment = TargetPathEvaluatorService.SanitizeSegment(subject, 80, 160, "x");

        Assert.Equal(53, segment.Length);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(segment) <= 160);
    }

    [Fact]
    public void Subject_TruncationNeverSplitsASurrogatePair()
    {
        var subject = new string('a', 19) + "\U0001F600tail"; // emoji at the cut position

        var segment = TargetPathEvaluatorService.SanitizeSegment(subject, 20, 160, "x");

        Assert.Equal(new string('a', 19), segment);
    }

    [Fact]
    public void LongSender_IsTruncated()
    {
        var path = Evaluator().EvaluateTargetPath(Mail(from: new string('s', 150) + "@example.com"));

        Assert.Equal(100, path.Split('/')[2].Length);
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("..\\..\\windows")]
    [InlineData("C:\\temp\\x")]
    [InlineData("/absolute/path")]
    public void TraversalAttempts_StayInsideTheBasePath(string hostile)
    {
        var evaluator = Evaluator();
        var resolver = new RawMessagePathResolver(new RawMessageFileSystemOptions { BasePath = BasePath }, BasePath);

        var relative = evaluator.EvaluateTargetPath(Mail(from: hostile, subject: hostile));

        Assert.Equal(4, relative.Split('/').Length);
        var absolute = resolver.GetAbsolutePath(relative);
        Assert.StartsWith(Path.GetFullPath(BasePath) + Path.DirectorySeparatorChar, absolute);
    }

    [Theory]
    [InlineData("202612090900000000_Hello.eml", true)]
    [InlineData("202612090900000000_Hello__42.eml", true)]
    [InlineData("202612090900000000_.eml", false)]
    [InlineData("2026120909000000_Hello.eml", false)]
    [InlineData("42.eml.gz", false)]
    [InlineData("my-notes.eml", false)]
    [InlineData("202612090900000000_Hello.txt", false)]
    public void IsDateSenderFileName_MatchesOnlyFilesThisLayoutWrites(string name, bool expected)
    {
        Assert.Equal(expected, TargetPathEvaluatorService.IsDateSenderFileName(name));
    }
}
