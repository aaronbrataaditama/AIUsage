using Microsoft.Data.Sqlite;

namespace AIUsage.Data.Repositories;

/// <summary>
/// The <c>SessionDailyTokens</c> table — per-session token spend split by local calendar day.
/// Written only by <see cref="ReplyUsageRepo.RecomputeSession"/>, which rebuilds a session's buckets
/// from its stored replies.
/// </summary>
public static class SessionDailyRepo
{
    /// <summary>
    /// Tokens (input + output, cache excluded as everywhere else) spent over a rolling window ending
    /// today — <paramref name="days"/> = 7 means today plus the six days before it. Because the
    /// buckets are per-day, a session that began before the window still contributes exactly the part
    /// of its spend that falls inside it.
    /// </summary>
    public static long RollingTokens(SqliteConnection conn, int days)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(SUM(input_tokens + output_tokens), 0)
            FROM SessionDailyTokens
            WHERE day >= date('now', 'localtime', $from)
            """;
        cmd.Parameters.AddWithValue("$from", $"-{Math.Max(days - 1, 0)} days");
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
