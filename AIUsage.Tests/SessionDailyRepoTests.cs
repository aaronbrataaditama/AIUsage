using AIUsage.Data.Repositories;
using AIUsage.Scanner;
using AIUsage.Tests.Helpers;

namespace AIUsage.Tests;

/// <summary>
/// Per-day token buckets — the source of the Live Code "last 7 days" figure. The property that
/// matters is that a rolling window sees only the days inside it. How the buckets are derived is
/// covered by ReplyUsageRepoTests.
/// </summary>
public class SessionDailyRepoTests
{
    private const string File1 = "/transcripts/f1.jsonl";

    /// <summary>Local day N days before today — the buckets and the rolling query both work in
    /// local time, so tests must too (otherwise they'd flip near midnight or in a non-UTC zone).</summary>
    private static string DaysAgo(int n) => DateTime.Now.AddDays(-n).ToString("yyyy-MM-dd");

    private static void Store(TestDb db, string id, params (string Day, long In, long Out)[] days)
    {
        SessionRepo.Upsert(db.Conn, new SessionAggregate { SessionId = id, FilePath = File1 });
        ReplyUsageRepo.Upsert(db.Conn, id, File1, isSubagent: false,
            days.Select(d => new Reply($"{id}-{d.Day}", null, d.Day, d.In, d.Out, 0, 0, 0)));
        ReplyUsageRepo.RecomputeSession(db.Conn, id);
    }

    [Fact]
    public void RollingTokens_counts_only_days_inside_the_window()
    {
        using var db = new TestDb();
        Store(db, "s1",
            (DaysAgo(0), 10, 1),
            (DaysAgo(6), 100, 2),     // last day still inside a 7-day window
            (DaysAgo(7), 1000, 3));  // one day too old

        Assert.Equal(113, SessionDailyRepo.RollingTokens(db.Conn, 7));
        Assert.Equal(11, SessionDailyRepo.RollingTokens(db.Conn, 1));   // today only
    }

    [Fact]
    public void RollingTokens_counts_a_session_that_began_before_the_window()
    {
        // The bug this table exists to fix: attributing the whole session to its start date meant a
        // session begun outside the window contributed nothing, however much it spent inside it.
        using var db = new TestDb();
        Store(db, "long-runner",
            (DaysAgo(30), 500, 0),
            (DaysAgo(1), 40, 2));

        Assert.Equal(42, SessionDailyRepo.RollingTokens(db.Conn, 7));
    }

    [Fact]
    public void Buckets_cascade_delete_with_their_session()
    {
        using var db = new TestDb();
        Store(db, "s1", (DaysAgo(0), 10, 0));

        SessionRepo.DeleteSessionsNotIn(db.Conn, File1, []);

        Assert.Equal(0L, db.Scalar<long>("SELECT COUNT(*) FROM SessionDailyTokens"));
    }
}
