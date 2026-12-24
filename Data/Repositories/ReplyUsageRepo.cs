using AIUsage.Scanner;
using Microsoft.Data.Sqlite;

namespace AIUsage.Data.Repositories;

/// <summary>
/// The <c>ReplyUsage</c> table — one row per billed assistant reply, sub-agent replies included.
/// Keyed by message id, so storing the same reply again (repeated transcript lines, a reply split
/// across two incremental scans, a full re-read) changes nothing. The token columns on Sessions and
/// all of SessionDailyTokens are derived from it by <see cref="RecomputeSession"/>.
/// </summary>
public static class ReplyUsageRepo
{
    /// <summary>
    /// Store a session's replies. A reply already owned by another session is left alone: forking a
    /// session copies its earlier replies into the new transcript, and they were only billed once.
    /// The session row must already exist.
    /// </summary>
    public static void Upsert(SqliteConnection conn, string sessionId, string filePath, bool isSubagent,
        IEnumerable<Reply> replies)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ReplyUsage(message_id, session_id, file_path, is_subagent, model, day,
                input_tokens, output_tokens, cache_write_5m, cache_write_1h, cache_read)
            VALUES ($id, $sid, $fp, $sub, $model, $day, $in, $out, $w5, $w1, $cr)
            ON CONFLICT(message_id) DO UPDATE SET
                model = COALESCE(model, excluded.model),
                day = COALESCE(day, excluded.day),
                input_tokens = MAX(input_tokens, excluded.input_tokens),
                output_tokens = MAX(output_tokens, excluded.output_tokens),
                cache_write_5m = MAX(cache_write_5m, excluded.cache_write_5m),
                cache_write_1h = MAX(cache_write_1h, excluded.cache_write_1h),
                cache_read = MAX(cache_read, excluded.cache_read)
            WHERE session_id = excluded.session_id
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$fp", filePath);
        cmd.Parameters.AddWithValue("$sub", isSubagent ? 1 : 0);
        var id = cmd.Parameters.Add("$id", SqliteType.Text);
        var model = cmd.Parameters.Add("$model", SqliteType.Text);
        var day = cmd.Parameters.Add("$day", SqliteType.Text);
        var input = cmd.Parameters.Add("$in", SqliteType.Integer);
        var output = cmd.Parameters.Add("$out", SqliteType.Integer);
        var write5m = cmd.Parameters.Add("$w5", SqliteType.Integer);
        var write1h = cmd.Parameters.Add("$w1", SqliteType.Integer);
        var read = cmd.Parameters.Add("$cr", SqliteType.Integer);

        foreach (var r in replies)
        {
            id.Value = r.Id;
            model.Value = (object?)r.Model ?? DBNull.Value;
            day.Value = (object?)r.Day ?? DBNull.Value;
            input.Value = r.Input;
            output.Value = r.Output;
            write5m.Value = r.CacheWrite5m;
            write1h.Value = r.CacheWrite1h;
            read.Value = r.CacheRead;
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Drop a file's replies before a full reparse of a rewritten transcript.</summary>
    public static void DeleteForFile(SqliteConnection conn, string filePath)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM ReplyUsage WHERE file_path = $fp";
        cmd.Parameters.AddWithValue("$fp", filePath);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Set a session's token totals and per-day buckets from its stored replies. Sub-agent replies
    /// are left out of both, as they always have been. Call only for a session whose whole transcript
    /// has been stored: anything missing from ReplyUsage is dropped from the totals.
    /// </summary>
    public static void RecomputeSession(SqliteConnection conn, string sessionId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE Sessions SET
                (input_tokens, output_tokens, cache_creation_tokens, cache_read_tokens) = (
                    SELECT COALESCE(SUM(input_tokens), 0), COALESCE(SUM(output_tokens), 0),
                           COALESCE(SUM(cache_write_5m + cache_write_1h), 0), COALESCE(SUM(cache_read), 0)
                    FROM ReplyUsage WHERE session_id = $sid AND is_subagent = 0)
            WHERE id = $sid;

            DELETE FROM SessionDailyTokens WHERE session_id = $sid;
            INSERT INTO SessionDailyTokens(session_id, file_path, day, input_tokens, output_tokens)
                SELECT session_id, MIN(file_path), day, SUM(input_tokens), SUM(output_tokens)
                FROM ReplyUsage
                WHERE session_id = $sid AND is_subagent = 0 AND day IS NOT NULL
                GROUP BY day
                HAVING SUM(input_tokens + output_tokens) > 0;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.ExecuteNonQuery();
    }
}
