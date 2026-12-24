using AIUsage.Data.Repositories;
using AIUsage.Pricing;
using AIUsage.Scanner;
using AIUsage.Tests.Helpers;

namespace AIUsage.Tests;

/// <summary>The dashboard's Top tickets "$" view and the session page's cost card.</summary>
public class CostQueriesTests
{
    private const long M = 1_000_000;

    private static void Session(TestDb db, string id, params string[] tickets)
    {
        SessionRepo.Upsert(db.Conn, new SessionAggregate { SessionId = id, FilePath = "/f/" + id });
        foreach (var t in tickets) SessionRepo.AddAutoLink(db.Conn, id, t, "branch");
    }

    private static void Replies(TestDb db, string session, bool sub, params Reply[] replies)
    {
        ReplyUsageRepo.Upsert(db.Conn, session, "/f/" + session, sub, replies);
        ReplyUsageRepo.RecomputeSession(db.Conn, session);
    }

    private static Reply Out(string id, string model, long output) => new(id, model, "2026-07-01", 0, output, 0, 0, 0);

    [Fact]
    public void A_mixed_model_session_is_priced_per_model_with_subagents_split_out()
    {
        using var db = new TestDb();
        Session(db, "s1", "ABC-1");
        Replies(db, "s1", false, Out("m1", "claude-opus-5-6", M), Out("m2", "claude-sonnet-5-5", M));
        Replies(db, "s1", true, Out("a1", "claude-sonnet-5-5", 2 * M));

        var t = Assert.Single(CostQueries.TopTickets(db.Conn));

        Assert.Equal("ABC-1", t.Key);
        Assert.Equal(30, t.MainCost, 6);    // 20 + 10
        Assert.Equal(20, t.AgentCost, 6);
        Assert.Equal(50, t.Cost, 6);
        Assert.Equal((1, 0), (t.Sessions, t.LegacySessions));
    }

    [Fact]
    public void Tickets_are_ranked_by_cost_not_tokens_and_capped()
    {
        using var db = new TestDb();
        Session(db, "cheap", "ABC-1");
        Session(db, "dear", "ABC-2");
        Replies(db, "cheap", false, Out("m1", "claude-haiku-5-5", 5 * M));   // $2.50
        Replies(db, "dear", false, Out("m2", "claude-opus-5-6", M));         // $20

        Assert.Equal(["ABC-2", "ABC-1"], CostQueries.TopTickets(db.Conn).Select(t => t.Key));
        Assert.Equal("ABC-2", Assert.Single(CostQueries.TopTickets(db.Conn, limit: 1)).Key);
    }

    [Fact]
    public void The_haiku_long_prompt_price_is_decided_per_reply()
    {
        using var db = new TestDb();
        Session(db, "s1", "ABC-1");
        Replies(db, "s1", false,
            new Reply("m1", "claude-haiku-5-5", null, 0, 0, 0, 0, 100_000),    // at the limit: 0.01/M
            new Reply("m2", "claude-haiku-5-5", null, 1, 0, 0, 0, 100_000));   // one over: 0.05/M

        Assert.Equal(0.001 + 0.005 + 0.0000005, CostQueries.TopTickets(db.Conn)[0].Cost, 9);
    }

    [Fact]
    public void A_session_linked_to_two_tickets_counts_in_full_against_each()
    {
        using var db = new TestDb();
        Session(db, "s1", "ABC-1", "ABC-2");
        Replies(db, "s1", false, Out("m1", "claude-opus-5-6", M));

        Assert.Equal([20, 20], CostQueries.TopTickets(db.Conn).Select(t => t.Cost));
    }

    [Fact]
    public void A_session_with_no_stored_replies_is_priced_from_its_old_totals_and_flagged()
    {
        using var db = new TestDb();
        SessionRepo.Upsert(db.Conn, new SessionAggregate
            { SessionId = "old", FilePath = "/gone", Model = "claude-opus-4-8", OutputTokens = M });
        SessionRepo.AddAutoLink(db.Conn, "old", "ABC-1", "branch");

        var t = Assert.Single(CostQueries.TopTickets(db.Conn));

        Assert.Equal(25, t.Cost, 6);
        Assert.Equal(1, t.LegacySessions);
    }

    [Fact]
    public void A_tickets_cost_is_the_sum_of_its_sessions_costs()
    {
        using var db = new TestDb();
        Session(db, "s1", "ABC-1");
        Session(db, "s2", "ABC-1");
        Replies(db, "s1", false, Out("m1", "claude-opus-5-6", 123_456));
        Replies(db, "s1", true, Out("a1", "claude-sonnet-5-5", 654_321));
        Replies(db, "s2", false, Out("m2", "claude-fable-5-1", 777));

        var sessions = new[] { "s1", "s2" }.Select(id => CostQueries.ForSession(db.Conn, id)).ToList();

        Assert.Equal(sessions.Sum(c => c.Main.Total + c.Agents.Total), CostQueries.TopTickets(db.Conn)[0].Cost, 9);
        Assert.Equal("claude-opus-5-6", Assert.Single(sessions[0].Models).Model);
        Assert.Equal(654_321, sessions[0].AgentInOut);
    }
}
