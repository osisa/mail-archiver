using MailArchiver.Data;
using MailArchiver.Models;
using MailArchiver.Services.Shared;
using MailArchiver.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MailArchiver.Tests.Services;

/// <summary>
/// The date-sender file layout end to end against Postgres: plain <c>.eml</c> files named
/// <c>{yyyy}/{account}/{correspondent}/{timestamp}_{subject}.eml</c>, collisions, orphan cleanup by
/// recorded path, storage migration and the relayout of id-layout files.
/// </summary>
[Collection(TestDbFixture.CollectionName)]
public class RawMessageDateSenderLayoutTests : IDisposable
{
    private readonly TestDbFixture _fixture;
    private readonly string _basePath;

    public RawMessageDateSenderLayoutTests(TestDbFixture fixture)
    {
        _fixture = fixture;
        _basePath = Path.Combine(Path.GetTempPath(), "rawds-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_basePath);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_basePath))
            {
                Directory.Delete(_basePath, recursive: true);
            }
        }
        catch
        {
            // A leftover temp directory must not fail the test run.
        }
    }

    private RawMessageOptions BuildOptions(
        string storage = RawMessageStorage.FileSystem, string layout = RawMessageFileLayout.DateSender) => new()
    {
        Enabled = true,
        Storage = storage,
        MaxMessageSizeMb = 50,
        FileSystem = new RawMessageFileSystemOptions
        {
            BasePath = _basePath,
            Layout = layout,
            ShardDepth = 2,
            VerifyChecksumOnRead = true
        }
    };

    private RawMessagePathResolver Resolver(RawMessageOptions options) => new(options.FileSystem, _basePath);

    private static FileSystemRawMessageStore Store(
        MailArchiverDbContext ctx, RawMessageOptions options, RawMessagePathResolver resolver)
        => new(ctx, Options.Create(options), resolver, NullLogger<FileSystemRawMessageStore>.Instance);

    private static byte[] SampleMessage(string marker)
        => System.Text.Encoding.ASCII.GetBytes(
            "From: alice@example.com\r\nTo: bob@example.com\r\nSubject: " + marker + "\r\n\r\nBody " + marker + "\r\n");

    private static async Task<ArchivedEmail> NewEmailAsync(
        MailArchiverDbContext ctx, string subject = "Quarterly report", string from = "Alice@Example.com")
    {
        var account = new MailAccount
        {
            Name = "rawds-" + Guid.NewGuid().ToString("N")[..8],
            EmailAddress = "test@example.com",
            Username = "test@example.com",
            Password = "x",
            Provider = ProviderType.IMPORT,
            IsEnabled = false
        };
        ctx.MailAccounts.Add(account);
        await ctx.SaveChangesAsync();

        var email = new ArchivedEmail
        {
            MailAccountId = account.Id,
            MessageId = "<" + Guid.NewGuid().ToString("N") + "@example.com>",
            Subject = subject,
            From = from,
            To = "bob@example.com",
            Cc = string.Empty,
            Bcc = string.Empty,
            SentDate = new DateTime(2026, 12, 9, 9, 30, 15),
            ReceivedDate = DateTime.UtcNow,
            IsOutgoing = false,
            HasAttachments = false,
            Body = "body",
            HtmlBody = string.Empty,
            FolderName = "INBOX"
        };
        ctx.ArchivedEmails.Add(email);
        await ctx.SaveChangesAsync();
        return email;
    }

    /// <summary>Archives an original through the filesystem store, as the archive flow does.</summary>
    private static async Task<RawMessage> ArchiveOriginalAsync(
        MailArchiverDbContext ctx, IRawMessageStore store, ArchivedEmail email, byte[] bytes)
    {
        var capture = new RawMessageCapture(bytes, RawMessageSource.Imap);
        var row = store.CreateRow(email, capture)!;
        email.RawMessage = row;
        await store.PersistAsync(row, capture);
        await ctx.SaveChangesAsync();
        return row;
    }

    [Fact]
    public async Task Store_WritesAPlainEmlFileUnderTheReadableName()
    {
        await using var scope = await _fixture.CreateTransactionalContextAsync();
        var ctx = scope.Context;
        var options = BuildOptions();
        var resolver = Resolver(options);
        var store = Store(ctx, options, resolver);

        var email = await NewEmailAsync(ctx);
        var bytes = SampleMessage("plain");
        var row = await ArchiveOriginalAsync(ctx, store, email, bytes);

        Assert.Equal("2026/test@example.com/alice@example.com/202612090930150000_Quarterly report.eml", row.StoragePath);
        var file = resolver.GetAbsolutePath(row.StoragePath!);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(file)); // not compressed

        var read = await store.ReadAsync(email.Id);
        Assert.NotNull(read);
        Assert.Equal(bytes, read!.Bytes);
        Assert.Null(await store.VerifyAsync(email.Id));

        await scope.RollbackAsync();
    }

    [Fact]
    public async Task Store_DetectsATamperedPlainFile()
    {
        await using var scope = await _fixture.CreateTransactionalContextAsync();
        var ctx = scope.Context;
        var options = BuildOptions();
        var resolver = Resolver(options);
        var store = Store(ctx, options, resolver);

        var email = await NewEmailAsync(ctx);
        var row = await ArchiveOriginalAsync(ctx, store, email, SampleMessage("original"));

        await File.WriteAllBytesAsync(resolver.GetAbsolutePath(row.StoragePath!), SampleMessage("tampered"));

        await Assert.ThrowsAsync<RawMessageIntegrityException>(() => store.ReadAsync(email.Id));
        Assert.Contains("checksum mismatch", await store.VerifyAsync(email.Id));

        await scope.RollbackAsync();
    }

    [Fact]
    public async Task Store_ACollisionGetsTheIdSuffixAndBothStayReadable()
    {
        await using var scope = await _fixture.CreateTransactionalContextAsync();
        var ctx = scope.Context;
        var options = BuildOptions();
        var resolver = Resolver(options);
        var store = Store(ctx, options, resolver);

        // Same sender, date and subject - e.g. one message archived from two folders.
        var first = await NewEmailAsync(ctx);
        var second = await NewEmailAsync(ctx);
        var firstRow = await ArchiveOriginalAsync(ctx, store, first, SampleMessage("one"));
        var secondRow = await ArchiveOriginalAsync(ctx, store, second, SampleMessage("two"));

        Assert.Equal("2026/test@example.com/alice@example.com/202612090930150000_Quarterly report.eml", firstRow.StoragePath);
        Assert.Equal($"2026/test@example.com/alice@example.com/202612090930150000_Quarterly report__{second.Id}.eml", secondRow.StoragePath);

        Assert.Equal(SampleMessage("one"), (await store.ReadAsync(first.Id))!.Bytes);
        Assert.Equal(SampleMessage("two"), (await store.ReadAsync(second.Id))!.Bytes);

        await scope.RollbackAsync();
    }

    [Fact]
    public async Task OrphanCollector_RemovesUnreferencedReadableFilesOnly()
    {
        await using var scope = await _fixture.CreateTransactionalContextAsync();
        var ctx = scope.Context;
        var options = BuildOptions();
        var resolver = Resolver(options);
        var store = Store(ctx, options, resolver);

        var email = await NewEmailAsync(ctx);
        var row = await ArchiveOriginalAsync(ctx, store, email, SampleMessage("kept"));
        var referenced = resolver.GetAbsolutePath(row.StoragePath!);

        var orphanDir = Path.Combine(_basePath, "2020", "gone@example.com");
        Directory.CreateDirectory(orphanDir);
        var orphan = Path.Combine(orphanDir, "202001010000000000_Old.eml");
        var foreign = Path.Combine(_basePath, "2026", "my-notes.eml");
        var staleTemp = referenced + ".tmp";
        await File.WriteAllTextAsync(orphan, "orphan");
        await File.WriteAllTextAsync(foreign, "not ours");
        await File.WriteAllTextAsync(staleTemp, "interrupted write");
        foreach (var path in new[] { referenced, orphan, foreign, staleTemp })
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
        }

        var collector = new RawMessageOrphanCollector(
            ctx, resolver, Options.Create(options), NullLogger<RawMessageOrphanCollector>.Instance);
        var result = await collector.CollectAsync(TimeSpan.FromHours(24), default);

        Assert.Equal(2, result.Removed);
        Assert.True(File.Exists(referenced));
        Assert.True(File.Exists(foreign));
        Assert.False(File.Exists(orphan));
        Assert.False(File.Exists(staleTemp));
        Assert.False(Directory.Exists(orphanDir)); // emptied directories go with the file

        await scope.RollbackAsync();
    }

    [Fact]
    public async Task Migrator_PostgresToFileSystemWritesTheReadableLayoutAndBack()
    {
        await using var scope = await _fixture.CreateTransactionalContextAsync();
        var ctx = scope.Context;
        var options = BuildOptions();
        var resolver = Resolver(options);

        var email = await NewEmailAsync(ctx);
        var bytes = SampleMessage("migrate");
        var pg = new PostgresRawMessageStore(ctx, Options.Create(BuildOptions(RawMessageStorage.Postgres)));
        await ArchiveOriginalAsync(ctx, pg, email, bytes);

        var migrator = new RawMessageStorageMigrator(
            ctx, Options.Create(options), resolver, NullLogger<RawMessageStorageMigrator>.Instance);

        var toFiles = await migrator.MigrateAsync(RawMessageStorage.Postgres, RawMessageStorage.FileSystem);
        Assert.Equal(1, toFiles.Moved);

        var row = await ctx.RawMessages.AsNoTracking().SingleAsync(r => r.ArchivedEmailId == email.Id);
        Assert.Equal("2026/test@example.com/alice@example.com/202612090930150000_Quarterly report.eml", row.StoragePath);
        var file = resolver.GetAbsolutePath(row.StoragePath!);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(file));

        var back = await migrator.MigrateAsync(RawMessageStorage.FileSystem, RawMessageStorage.Postgres);
        Assert.Equal(1, back.Moved);
        Assert.False(File.Exists(file));

        var read = await pg.ReadAsync(email.Id);
        Assert.Equal(bytes, read!.Bytes);

        await scope.RollbackAsync();
    }

    [Fact]
    public async Task Relayout_MovesIdLayoutFilesToReadableNames()
    {
        await using var scope = await _fixture.CreateTransactionalContextAsync();
        var ctx = scope.Context;

        // Written while the id layout was configured.
        var idOptions = BuildOptions(layout: RawMessageFileLayout.Id);
        var resolver = Resolver(idOptions);
        var email = await NewEmailAsync(ctx);
        var bytes = SampleMessage("relayout");
        var idRow = await ArchiveOriginalAsync(ctx, Store(ctx, idOptions, resolver), email, bytes);
        var oldFile = resolver.GetAbsolutePath(idRow.StoragePath!);
        Assert.EndsWith(".eml.gz", oldFile);

        var options = BuildOptions();
        var migrator = new RawMessageStorageMigrator(
            ctx, Options.Create(options), resolver, NullLogger<RawMessageStorageMigrator>.Instance);

        // Dry run: reports, changes nothing.
        var dry = await migrator.RelayoutAsync(dryRun: true);
        Assert.Equal(1, dry.Moved);
        Assert.Equal(email.Id, dry.LastEmailId);
        Assert.True(File.Exists(oldFile));
        Assert.Equal(idRow.StoragePath,
            (await ctx.RawMessages.AsNoTracking().SingleAsync(r => r.ArchivedEmailId == email.Id)).StoragePath);

        var result = await migrator.RelayoutAsync();
        Assert.Equal(1, result.Moved);
        Assert.Equal(0, result.Failed);

        var row = await ctx.RawMessages.AsNoTracking().SingleAsync(r => r.ArchivedEmailId == email.Id);
        Assert.Equal("2026/test@example.com/alice@example.com/202612090930150000_Quarterly report.eml", row.StoragePath);
        Assert.False(File.Exists(oldFile));
        Assert.False(Directory.Exists(Path.GetDirectoryName(oldFile))); // emptied shard directory

        var read = await Store(ctx, options, resolver).ReadAsync(email.Id);
        Assert.Equal(bytes, read!.Bytes);

        // Nothing left to do.
        var again = await migrator.RelayoutAsync(afterEmailId: 0);
        Assert.DoesNotContain(again.Moves, m => m.EmailId == email.Id);

        await scope.RollbackAsync();
    }

    [Fact]
    public async Task Relayout_IsRefusedWhenTheLayoutIsId()
    {
        await using var scope = await _fixture.CreateTransactionalContextAsync();
        var ctx = scope.Context;
        var options = BuildOptions(layout: RawMessageFileLayout.Id);
        var migrator = new RawMessageStorageMigrator(
            ctx, Options.Create(options), Resolver(options), NullLogger<RawMessageStorageMigrator>.Instance);

        var result = await migrator.RelayoutAsync();

        Assert.Equal(0, result.Moved);
        Assert.Single(result.Errors);
        Assert.Equal(0, result.LastEmailId);

        await scope.RollbackAsync();
    }
}
