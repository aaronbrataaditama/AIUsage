using System.Text;
using AIUsage.Data;
using AIUsage.Data.Repositories;
using AIUsage.Settings;
using Microsoft.Data.Sqlite;

namespace AIUsage.Scanner;

public sealed record ScanResult(int Sessions, int NewFiles, int UpdatedFiles, int SkippedFiles);

/// <summary>
/// Incremental scanner over Claude Code transcript stores. Transcript files are
/// append-only JSONL; ScanState remembers the last parsed byte offset per file so
/// re-scans only read what's new. Session-named subdirectories hold the session's
/// sub-agent transcripts, which are read for their token usage only.
/// </summary>
public sealed class TranscriptScanner
{
    private static readonly object ScanLock = new();

    public ScanResult Run()
    {
        lock (ScanLock)
        {
            return RunCore();
        }
    }

    private static ScanResult RunCore()
    {
        var inferrer = new TicketKeyInferrer(SettingsStore.EffectiveKeyAllowlist(), SettingsStore.ClickUpEnabled());
        var aggregator = new SessionAggregator(inferrer);
        var backfillFrom = SettingsStore.BackfillFrom();
        // Set once by the v6 migration: existing sessions predate ToolUsage, so do a one-time
        // full-file ToolUsage parse over every transcript at the end of this scan.
        var toolUsageBackfill = SettingsStore.Get("toolusage_backfill_pending") == "1";
        // Set once by the v9 migration: sessions scanned before ReplyUsage existed have no replies
        // stored, and their token totals counted each reply several times.
        var replyBackfill = SettingsStore.Get("replyusage_backfill_pending") == "1";

        int newFiles = 0, updatedFiles = 0, skippedFiles = 0;

        using var conn = Db.Open();

        // Before the incremental pass, which recomputes a session's totals from its stored replies
        // and so needs the earlier ones in place.
        if (replyBackfill && BackfillReplies(conn, aggregator))
            SettingsStore.Set("replyusage_backfill_pending", null); // done — clear the flag

        var projectDirs = SettingsStore.ScanRoots()
            .Where(Directory.Exists)
            .SelectMany(Directory.EnumerateDirectories)
            .ToList();

        // Oldest first: a forked session's transcript repeats the original's replies, and whichever
        // is stored first owns them.
        var transcripts = projectDirs
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*.jsonl", SearchOption.TopDirectoryOnly))
            .OrderBy(File.GetCreationTimeUtc);

        foreach (var file in transcripts)
        {
            if (backfillFrom is not null && File.GetLastWriteTimeUtc(file) < backfillFrom)
            {
                skippedFiles++;
                continue;
            }
            switch (ScanTranscript(conn, aggregator, file))
            {
                case FileScan.New: newFiles++; break;
                case FileScan.Updated: updatedFiles++; break;
            }
        }

        // After the sessions, so a sub-agent's parent row exists.
        ScanSubagents(conn, projectDirs);

        if (toolUsageBackfill)
        {
            BackfillToolUsage(conn, backfillFrom);
            SettingsStore.Set("toolusage_backfill_pending", null); // done — clear the flag
        }

        return new ScanResult(CountSessions(conn), newFiles, updatedFiles, skippedFiles);
    }

    internal enum FileScan { Unchanged, New, Updated }

    /// <summary>Read whatever a session transcript has gained since the last scan.</summary>
    internal static FileScan ScanTranscript(SqliteConnection conn, SessionAggregator aggregator, string file) =>
        ScanFile(conn, file, (lines, fullReparse) =>
        {
            if (fullReparse) SessionRepo.ResetCountersForFile(conn, file);

            var sessions = aggregator.Aggregate(lines, file);
            foreach (var agg in sessions.Values)
            {
                SessionRepo.Upsert(conn, agg);
                StoreReplies(conn, agg);   // after Upsert — the FK parent must exist
                foreach (var (key, source) in agg.TicketKeys)
                    SessionRepo.AddAutoLink(conn, agg.SessionId, key, source);
            }

            if (fullReparse)
                SessionRepo.DeleteSessionsNotIn(conn, file, sessions.Keys);

            // Refresh this file's sub-agent/skill/MCP/hook counts (set semantics, full-file
            // parse — decoupled from the incremental token counters above).
            ToolUsageRepo.ReplaceForFile(conn, SessionAggregator.ReadToolUsage(file));
        });

    /// <summary>Read whatever a sub-agent transcript has gained. Its replies belong to the session it
    /// was launched from; they count towards cost, not towards the session's token totals.</summary>
    internal static FileScan ScanSubagent(SqliteConnection conn, string sessionId, string file) =>
        ScanFile(conn, file, (lines, _) => ReplyUsageRepo.Upsert(
            conn, sessionId, file, isSubagent: true, SessionAggregator.ReadReplies(lines).Values));

    private static void StoreReplies(SqliteConnection conn, SessionAggregate agg)
    {
        ReplyUsageRepo.Upsert(conn, agg.SessionId, agg.FilePath, isSubagent: false, agg.Replies.Values);
        ReplyUsageRepo.RecomputeSession(conn, agg.SessionId);
    }

    /// <summary>Hand the unread lines of a file to <paramref name="store"/> and remember the new
    /// offset, in one transaction. <c>store</c> is told when the file was rewritten and is being read
    /// from the top again; its stored replies are already gone by then.</summary>
    private static FileScan ScanFile(SqliteConnection conn, string file, Action<List<string>, bool> store)
    {
        // `file` is stored exactly as enumerated: ScanState is keyed by it, so normalising the path
        // here would make already-scanned files look new and double their additive counters.
        var fi = new FileInfo(file);
        var mtime = fi.LastWriteTimeUtc.ToString("o");

        // cheap pre-check outside the transaction so unchanged files
        // don't take the DB write lock at all
        var quick = GetScanState(conn, file);
        if (quick is not null && quick.Value.Size == fi.Length && quick.Value.Mtime == mtime)
            return FileScan.Unchanged;

        // BEGIN IMMEDIATE (Microsoft.Data.Sqlite default): the read of
        // ScanState, the upserts, and the offset save commit
        // atomically. A concurrent scanner — even in another process —
        // blocks here, then re-reads the updated offset and skips the
        // range this scan already counted.
        using var tx = conn.BeginTransaction();

        var state = GetScanState(conn, file);
        if (state is not null && state.Value.Size == fi.Length && state.Value.Mtime == mtime)
            return FileScan.Unchanged; // another scanner got here first; tx disposes as rollback

        long startOffset = 0;
        var fullReparse = false;
        if (state is not null && fi.Length >= state.Value.Size && state.Value.Offset <= fi.Length)
        {
            startOffset = state.Value.Offset;
        }
        else if (state is not null)
        {
            // file shrank or was rewritten — reparse fully, dropping what it contributed before
            fullReparse = true;
            ReplyUsageRepo.DeleteForFile(conn, file);
        }

        var (lines, newOffset) = ReadCompleteLines(file, startOffset);
        store(lines, fullReparse);

        SaveScanState(conn, file, newOffset, mtime, fi.Length);
        tx.Commit();
        return state is null ? FileScan.New : FileScan.Updated;
    }

    /// <summary>Scan the sub-agent transcripts of every known session: Claude Code writes them to
    /// <c>agent-*.jsonl</c> anywhere under a folder named after the session, beside its transcript.
    /// One whose session isn't stored is left for a later scan. <c>backfill_from</c> decides which
    /// sessions are stored, so it isn't applied again to their sub-agents.</summary>
    private static void ScanSubagents(SqliteConnection conn, IEnumerable<string> projectDirs)
    {
        var known = Rows.Query(conn, "SELECT id FROM Sessions").Select(r => (string)r["id"]!).ToHashSet();
        foreach (var sessionDir in projectDirs.SelectMany(Directory.EnumerateDirectories))
        {
            var sessionId = Path.GetFileName(sessionDir);
            if (!known.Contains(sessionId)) continue;
            foreach (var file in Directory
                         .EnumerateFiles(sessionDir, "agent-*.jsonl", SearchOption.AllDirectories)
                         .OrderBy(File.GetCreationTimeUtc))
                ScanSubagent(conn, sessionId, file);
        }
    }

    /// <summary>
    /// One-time pass (v9 upgrade): re-read the transcript of every stored session to fill ReplyUsage
    /// and correct its token totals. Goes by the stored sessions rather than the scan folders, so it
    /// includes those older than <c>backfill_from</c>. A session whose transcript is gone keeps its old
    /// numbers. Safe to repeat. Returns false if a file couldn't be read and the pass should run again.
    /// </summary>
    internal static bool BackfillReplies(SqliteConnection conn, SessionAggregator aggregator)
    {
        var complete = true;
        var files = Rows.Query(conn, "SELECT DISTINCT file_path AS f FROM Sessions")
            .Select(r => (string)r["f"]!)
            .Where(File.Exists)
            .OrderBy(File.GetCreationTimeUtc);
        foreach (var file in files)
        {
            List<string> lines;
            try { (lines, _) = ReadCompleteLines(file, 0); }
            catch (IOException) { complete = false; continue; }

            using var tx = conn.BeginTransaction();
            foreach (var agg in aggregator.Aggregate(lines, file).Values)
                if (SessionRepo.Get(conn, agg.SessionId) is not null)
                    StoreReplies(conn, agg);
            tx.Commit();
        }
        return complete;
    }

    /// <summary>One-time pass (v6 upgrade): re-parse every transcript purely for ToolUsage and replace
    /// each session's rows. Independent of the incremental offset/token state — set semantics make it
    /// safe to run over files the incremental loop already handled this scan.</summary>
    private static void BackfillToolUsage(SqliteConnection conn, DateTime? backfillFrom)
    {
        foreach (var root in SettingsStore.ScanRoots())
        {
            if (!Directory.Exists(root)) continue;
            foreach (var projectDir in Directory.EnumerateDirectories(root))
            {
                foreach (var file in Directory.EnumerateFiles(projectDir, "*.jsonl", SearchOption.TopDirectoryOnly))
                {
                    if (backfillFrom is not null && new FileInfo(file).LastWriteTimeUtc < backfillFrom) continue;
                    var usage = SessionAggregator.ReadToolUsage(file);
                    if (usage.Count == 0) continue;
                    using var tx = conn.BeginTransaction();
                    ToolUsageRepo.ReplaceForFile(conn, usage);
                    tx.Commit();
                }
            }
        }
    }

    /// <summary>
    /// Read whole lines from a byte offset. A writer may be mid-append, so anything
    /// after the last newline is left for the next scan (offset stops before it).
    /// </summary>
    private static (List<string> Lines, long NewOffset) ReadCompleteLines(string path, long offset)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (offset > fs.Length) offset = 0;
        fs.Seek(offset, SeekOrigin.Begin);

        var buffer = new byte[fs.Length - offset];
        fs.ReadExactly(buffer);

        var lastNewline = Array.LastIndexOf(buffer, (byte)'\n');
        if (lastNewline < 0) return ([], offset);

        var text = Encoding.UTF8.GetString(buffer, 0, lastNewline + 1);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        return (lines, offset + lastNewline + 1);
    }

    private static (long Offset, string Mtime, long Size)? GetScanState(SqliteConnection conn, string file)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT last_offset, last_mtime, last_size FROM ScanState WHERE file_path = $fp";
        cmd.Parameters.AddWithValue("$fp", file);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return (reader.GetInt64(0), reader.IsDBNull(1) ? "" : reader.GetString(1), reader.GetInt64(2));
    }

    private static void SaveScanState(SqliteConnection conn, string file, long offset, string mtime, long size)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ScanState(file_path, last_offset, last_mtime, last_size)
            VALUES ($fp, $off, $mt, $size)
            ON CONFLICT(file_path) DO UPDATE SET
                last_offset = excluded.last_offset,
                last_mtime = excluded.last_mtime,
                last_size = excluded.last_size
            """;
        cmd.Parameters.AddWithValue("$fp", file);
        cmd.Parameters.AddWithValue("$off", offset);
        cmd.Parameters.AddWithValue("$mt", mtime);
        cmd.Parameters.AddWithValue("$size", size);
        cmd.ExecuteNonQuery();
    }

    private static int CountSessions(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Sessions";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
}
