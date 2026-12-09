using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MailArchiver.Migrations
{
    /// <summary>
    /// Index for looking up original message files by their recorded path.
    /// </summary>
    public partial class AddRawMessageStoragePathIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The date-sender file layout names files after sender, date and subject, so the
            // orphan cleanup can no longer read the email id from a file name. It checks each
            // file it finds against "StoragePath" instead, in batches of 5,000 paths; without
            // an index every batch is a sequential scan of the table.
            //
            // Partial: only filesystem rows carry a path. Not CONCURRENTLY, because migrations
            // run inside a transaction. Idempotent, and SQL only like the other performance
            // indexes that are not declared on the model.
            migrationBuilder.Sql(@"
                DO $$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1 FROM pg_indexes
                        WHERE schemaname = 'mail_archiver'
                          AND indexname = 'ix_rawmessages_storagepath'
                    ) THEN
                        CREATE INDEX ix_rawmessages_storagepath
                            ON mail_archiver.""RawMessages"" (""StoragePath"")
                            WHERE ""StoragePath"" IS NOT NULL;
                    END IF;
                END $$;
            ");

            migrationBuilder.Sql(@"
                COMMENT ON INDEX mail_archiver.ix_rawmessages_storagepath IS
                    'Looks up original message files by relative path (orphan cleanup of the date-sender layout).';
            ");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
                DROP INDEX IF EXISTS mail_archiver.ix_rawmessages_storagepath;
            ");
        }
    }
}
