using AIUsage.Data;
using AIUsage.Tests.Helpers;

namespace AIUsage.Tests;

public class MigrationsTests
{
    [Fact]
    public void Run_stamps_the_current_schema_version()
    {
        using var db = new TestDb();
        Assert.Equal(10, db.Scalar<int>("SELECT version FROM SchemaVersion"));
    }

    [Fact]
    public void Run_adds_the_tickets_provider_column()
    {
        using var db = new TestDb();
        Assert.Equal(1, db.Scalar<long>(
            "SELECT COUNT(*) FROM pragma_table_info('Tickets') WHERE name='provider'"));
    }

    [Theory]
    [InlineData("Sessions")]
    [InlineData("Tickets")]
    [InlineData("SessionTicketLinks")]
    [InlineData("ToolUsage")]
    [InlineData("SessionDailyTokens")]
    [InlineData("ReplyUsage")]
    [InlineData("ManualEntries")]
    [InlineData("Settings")]
    [InlineData("ActivityCategories")]
    [InlineData("ScanState")]
    [InlineData("SchemaVersion")]
    public void Run_creates_the_expected_tables(string table)
    {
        using var db = new TestDb();
        var count = db.Scalar<long>(
            $"SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='{table}'");
        Assert.Equal(1, count);
    }

    [Fact]
    public void Run_seeds_the_activity_categories()
    {
        using var db = new TestDb();
        Assert.Equal(7, db.Scalar<long>("SELECT COUNT(*) FROM ActivityCategories"));
        Assert.Equal(1, db.Scalar<long>(
            "SELECT COUNT(*) FROM ActivityCategories WHERE name='Debugged'"));
    }

    [Fact]
    public void Run_is_idempotent()
    {
        using var db = new TestDb();

        // TestDb already ran migrations once; running again must not throw or duplicate anything.
        Migrations.Run(db.Conn);
        Migrations.Run(db.Conn);

        Assert.Equal(10, db.Scalar<int>("SELECT version FROM SchemaVersion"));
        Assert.Equal(1, db.Scalar<long>("SELECT COUNT(*) FROM SchemaVersion"));
        Assert.Equal(7, db.Scalar<long>("SELECT COUNT(*) FROM ActivityCategories"));
    }

    [Fact]
    public void Run_on_a_fresh_db_does_not_flag_a_toolusage_backfill()
    {
        using var db = new TestDb();
        // Backfill is only for DBs upgrading from an older version that already had sessions.
        var flag = db.Scalar<string>(
            "SELECT value FROM Settings WHERE key='toolusage_backfill_pending'");
        Assert.Null(flag);
    }

    [Fact]
    public void Run_on_a_fresh_db_does_not_flag_a_replyusage_backfill()
    {
        using var db = new TestDb();
        Assert.Null(db.Scalar<string>(
            "SELECT value FROM Settings WHERE key='replyusage_backfill_pending'"));
    }

    [Fact]
    public void Run_flags_a_replyusage_backfill_when_upgrading_a_db_that_has_sessions()
    {
        using var db = new TestDb();
        db.Exec("INSERT INTO Sessions(id, file_path) VALUES ('s1', '/f.jsonl')");
        db.Exec("UPDATE SchemaVersion SET version = 8");   // pretend this DB predates v9

        Migrations.Run(db.Conn);

        Assert.Equal("1", db.Scalar<string>(
            "SELECT value FROM Settings WHERE key='replyusage_backfill_pending'"));
    }

    [Fact]
    public void Run_backfills_jira_provider_for_previously_synced_tickets_on_upgrade()
    {
        using var db = new TestDb();
        db.Exec("INSERT INTO Tickets(key, last_synced) VALUES ('ABC-1', '2026-07-01T00:00:00Z')");
        db.Exec("INSERT INTO Tickets(key, last_synced) VALUES ('ABC-2', NULL)");   // never fetched
        db.Exec("UPDATE SchemaVersion SET version = 7");   // pretend this DB predates v8

        Migrations.Run(db.Conn);

        Assert.Equal("jira", db.Scalar<string>("SELECT provider FROM Tickets WHERE key='ABC-1'"));
        Assert.Null(db.Scalar<string>("SELECT provider FROM Tickets WHERE key='ABC-2'"));
    }

    [Fact]
    public void Run_reinfers_links_of_stored_sessions_once_on_upgrade()
    {
        using var db = new TestDb();
        db.Exec("""
            INSERT INTO Sessions(id, file_path, title, review_state) VALUES
                ('titled', '/a', '86b1abcde Fix the login page', 'linked'),
                ('noise', '/b', 'Encoding fix', 'linked'),
                ('dismissed', '/c', '86b1abcde Other', 'not_ticket_related'),
                ('unrelated', '/d', 'Lunch ideas', 'not_ticket_related');
            INSERT INTO Tickets(key) VALUES ('UTF-8'), ('SHA-256');
            INSERT INTO SessionTicketLinks(session_id, ticket_key, source) VALUES
                ('titled', 'UTF-8', 'auto'), ('noise', 'UTF-8', 'auto'), ('titled', 'SHA-256', 'manual');
            UPDATE SchemaVersion SET version = 9;
            """);

        Migrations.Run(db.Conn);

        Assert.Equal("dismissed:86b1abcde,titled:86b1abcde,titled:SHA-256", db.Scalar<string>(
            "SELECT GROUP_CONCAT(x) FROM (SELECT session_id || ':' || ticket_key AS x FROM SessionTicketLinks ORDER BY x)"));
        Assert.Equal("pending", db.Scalar<string>("SELECT review_state FROM Sessions WHERE id='noise'"));
        Assert.Equal("linked", db.Scalar<string>("SELECT review_state FROM Sessions WHERE id='dismissed'"));
        Assert.Equal("not_ticket_related", db.Scalar<string>("SELECT review_state FROM Sessions WHERE id='unrelated'"));
        Assert.Equal(0L, db.Scalar<long>("SELECT COUNT(*) FROM Tickets WHERE key='UTF-8'"));

        db.Exec("DELETE FROM SessionTicketLinks WHERE ticket_key='86b1abcde'");   // the user removes it
        db.Exec("UPDATE Sessions SET review_state='not_ticket_related' WHERE id='dismissed'");       // and dismisses again
        Migrations.Run(db.Conn);
        Assert.Equal(0L, db.Scalar<long>("SELECT COUNT(*) FROM SessionTicketLinks WHERE ticket_key='86b1abcde'"));
        Assert.Equal("not_ticket_related", db.Scalar<string>("SELECT review_state FROM Sessions WHERE id='dismissed'"));
    }
}
