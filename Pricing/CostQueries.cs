using AIUsage.Data;
using Microsoft.Data.Sqlite;

namespace AIUsage.Pricing;

/// <summary>One bar of the dashboard's Top tickets "$" view.</summary>
/// <param name="LegacySessions">Linked sessions priced from old stored totals because their
/// transcript is gone. Those totals counted replies several times, so their cost is likely too high.</param>
public sealed record TicketCost(string Key, double Cost, double MainCost, double AgentCost, long Sessions, long LegacySessions);

/// <summary>What one model used within a session's own transcript (sub-agents excluded).</summary>
public sealed record ModelTokens(string Model, long Input, long Output, long CacheCreation, long CacheRead);

/// <summary>A session's estimated cost: its own replies by token kind, and its sub-agents'.</summary>
public sealed record SessionCost(CostParts Main, CostParts Agents, long AgentInOut, long AgentCacheCreation,
    long AgentCacheRead, IReadOnlyList<ModelTokens> Models);

/// <summary>Estimated API list-price cost, worked out from <c>ReplyUsage</c> when asked for, so a
/// price change needs no rescan.</summary>
public static class CostQueries
{
    // Token sums, split by everything that affects the price. Prefixed with a grouping key by callers.
    private static readonly string PricedColumns = $"""
        r.model AS model, r.is_subagent AS sub,
        (r.input_tokens + r.cache_write_5m + r.cache_write_1h + r.cache_read > {ModelRates.LongPromptTokens}) AS long,
        SUM(r.input_tokens) AS i, SUM(r.output_tokens) AS o,
        SUM(r.cache_write_5m) AS w5, SUM(r.cache_write_1h) AS w1, SUM(r.cache_read) AS cr
        """;

    /// <summary>The tickets whose linked sessions cost the most, sub-agents included. As in the other
    /// Top tickets views, a session linked to several tickets counts in full against each.</summary>
    public static List<TicketCost> TopTickets(SqliteConnection conn, int limit = 10)
    {
        var main = new Dictionary<string, double>();
        var agents = new Dictionary<string, double>();
        var legacy = new Dictionary<string, long>();
        static void Add(Dictionary<string, double> to, string key, double cost) =>
            to[key] = to.GetValueOrDefault(key) + cost;

        foreach (var row in Rows.Query(conn, $"""
            SELECT l.ticket_key AS key, {PricedColumns}
            FROM SessionTicketLinks l JOIN ReplyUsage r ON r.session_id = l.session_id
            GROUP BY l.ticket_key, r.model, sub, long
            """))
            Add(L(row, "sub") == 1 ? agents : main, (string)row["key"]!, Price(row).Total);

        // Tokens on the session but no replies stored: its transcript was gone before v9.
        foreach (var row in Rows.Query(conn, """
            SELECT l.ticket_key AS key, s.model AS model, COUNT(*) AS n,
                   SUM(s.input_tokens) AS i, SUM(s.output_tokens) AS o,
                   SUM(s.cache_creation_tokens) AS cw, SUM(s.cache_read_tokens) AS cr
            FROM SessionTicketLinks l JOIN Sessions s ON s.id = l.session_id
            WHERE s.input_tokens + s.output_tokens + s.cache_creation_tokens + s.cache_read_tokens > 0
              AND NOT EXISTS (SELECT 1 FROM ReplyUsage r WHERE r.session_id = s.id AND r.is_subagent = 0)
            GROUP BY l.ticket_key, s.model
            """))
        {
            var key = (string)row["key"]!;
            Add(main, key, ModelRates.Cost(row["model"] as string, false,
                L(row, "i"), L(row, "o"), L(row, "cw"), 0, L(row, "cr")).Total);
            legacy[key] = legacy.GetValueOrDefault(key) + L(row, "n");
        }

        var sessions = Rows.Query(conn, "SELECT ticket_key AS key, COUNT(*) AS n FROM SessionTicketLinks GROUP BY ticket_key")
            .ToDictionary(r => (string)r["key"]!, r => L(r, "n"));

        return main.Keys.Union(agents.Keys)
            .Select(key =>
            {
                var (m, a) = (main.GetValueOrDefault(key), agents.GetValueOrDefault(key));
                return new TicketCost(key, m + a, m, a, sessions.GetValueOrDefault(key), legacy.GetValueOrDefault(key));
            })
            .Where(t => t.Cost > 0)
            .OrderByDescending(t => t.Cost).ThenBy(t => t.Key, StringComparer.Ordinal)
            .Take(limit)
            .ToList();
    }

    /// <summary>One session's cost from its stored replies. <c>Models</c> is empty when it has none
    /// of its own, and the caller must price it some other way.</summary>
    public static SessionCost ForSession(SqliteConnection conn, string sessionId)
    {
        CostParts main = default, agents = default;
        long agentInOut = 0, agentWrite = 0, agentRead = 0;
        var models = new Dictionary<string, ModelTokens>();

        foreach (var row in Rows.Query(conn, $"""
            SELECT {PricedColumns} FROM ReplyUsage r WHERE r.session_id = $sid GROUP BY r.model, sub, long
            """, ("$sid", sessionId)))
        {
            var write = L(row, "w5") + L(row, "w1");
            if (L(row, "sub") == 1)
            {
                agents += Price(row);
                agentInOut += L(row, "i") + L(row, "o");
                agentWrite += write;
                agentRead += L(row, "cr");
                continue;
            }
            main += Price(row);
            var name = row["model"] as string ?? "unknown";
            var m = models.GetValueOrDefault(name) ?? new ModelTokens(name, 0, 0, 0, 0);
            models[name] = new ModelTokens(name, m.Input + L(row, "i"), m.Output + L(row, "o"),
                m.CacheCreation + write, m.CacheRead + L(row, "cr"));
        }

        return new SessionCost(main, agents, agentInOut, agentWrite, agentRead,
            [.. models.Values.OrderByDescending(m => m.Output).ThenByDescending(m => m.Input)]);
    }

    private static CostParts Price(Dictionary<string, object?> row) =>
        ModelRates.Cost(row["model"] as string, L(row, "long") == 1,
            L(row, "i"), L(row, "o"), L(row, "w5"), L(row, "w1"), L(row, "cr"));

    private static long L(Dictionary<string, object?> row, string name) => Convert.ToInt64(row[name] ?? 0L);
}
