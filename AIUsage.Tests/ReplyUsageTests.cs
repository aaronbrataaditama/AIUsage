using AIUsage.Data.Repositories;
using AIUsage.Scanner;
using AIUsage.Tests.Helpers;

namespace AIUsage.Tests;

/// <summary>
/// ReplyUsage end to end: real transcript files through the scanner's per-file steps into the DB.
/// Each billed reply must count exactly once whatever way the scanner comes across it.
/// </summary>
public sealed class ReplyUsageTests : IDisposable
{
    private readonly TestDb _db = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("aiusage-test").FullName;
    private readonly SessionAggregator _aggregator = new(new TicketKeyInferrer([]));

    public void Dispose()
    {
        _db.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private static string Line(string session, string messageId, long output, string day = "2026-07-01", bool sidechain = false) =>
        $$$"""{"sessionId":"{{{session}}}","type":"assistant","isSidechain":{{{(sidechain ? "true" : "false")}}},"timestamp":"{{{day}}}T12:00:00Z","message":{"id":"{{{messageId}}}","model":"claude-opus-5-6","usage":{"input_tokens":0,"output_tokens":{{{output}}} } } }""";

    private string Write(string name, params string[] lines)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, string.Concat(lines.Select(l => l + "\n")));
        return path;
    }

    private static void Append(string path, params string[] lines) =>
        File.AppendAllText(path, string.Concat(lines.Select(l => l + "\n")));

    private void Scan(string path) => TranscriptScanner.ScanTranscript(_db.Conn, _aggregator, path);

    private long Output(string session) =>
        _db.Scalar<long>($"SELECT output_tokens FROM Sessions WHERE id='{session}'");

    private long DailyOutput(string session) =>
        _db.Scalar<long>($"SELECT SUM(output_tokens) FROM SessionDailyTokens WHERE session_id='{session}'");

    [Fact]
    public void A_reply_split_across_two_scans_counts_once()
    {
        var file = Write("s1.jsonl", Line("s1", "m1", 50));
        Scan(file);
        Append(file, Line("s1", "m1", 50), Line("s1", "m2", 7, day: "2026-07-05"));
        Scan(file);

        Assert.Equal(57, Output("s1"));
        Assert.Equal(57, DailyOutput("s1"));
        Assert.Equal(2, _db.Scalar<long>("SELECT COUNT(*) FROM SessionDailyTokens"));
    }

    [Fact]
    public void A_reply_copied_into_a_forked_session_stays_with_the_original()
    {
        Scan(Write("s1.jsonl", Line("s1", "m1", 50)));
        Scan(Write("s2.jsonl", Line("s2", "m1", 50), Line("s2", "m2", 7)));

        Assert.Equal(50, Output("s1"));
        Assert.Equal(7, Output("s2"));
    }

    [Fact]
    public void A_rewritten_transcript_replaces_what_it_contributed_before()
    {
        var file = Write("s1.jsonl", Line("s1", "m1", 50), Line("s1", "m2", 7));
        Scan(file);
        Write("s1.jsonl", Line("s1", "m2", 7));   // shorter than before
        Scan(file);

        Assert.Equal(7, Output("s1"));
        Assert.Equal(7, DailyOutput("s1"));
    }

    [Fact]
    public void Subagent_replies_are_stored_but_stay_out_of_the_sessions_token_totals()
    {
        var main = Write("s1.jsonl", Line("s1", "m1", 50));
        Scan(main);
        Directory.CreateDirectory(Path.Combine(_dir, "s1", "subagents"));
        Write("s1/subagents/agent-1.jsonl", Line("other", "a1", 900, sidechain: true));
        TranscriptScanner.ScanSubagents(_db.Conn);
        Append(main, Line("s1", "m2", 7));   // forces a recompute after the sub-agent is stored
        Scan(main);

        Assert.Equal(900, _db.Scalar<long>(
            "SELECT output_tokens FROM ReplyUsage WHERE session_id='s1' AND is_subagent=1"));
        Assert.Equal(57, Output("s1"));
        Assert.Equal(57, DailyOutput("s1"));
    }

    [Fact]
    public void Backfill_corrects_inflated_totals_and_can_be_repeated()
    {
        var file = Write("s1.jsonl", Line("s1", "m1", 50), Line("s1", "m1", 50));
        SessionRepo.Upsert(_db.Conn, new SessionAggregate { SessionId = "s1", FilePath = file, OutputTokens = 100, EditCount = 4 });

        Assert.True(TranscriptScanner.BackfillReplies(_db.Conn, _aggregator));
        Assert.True(TranscriptScanner.BackfillReplies(_db.Conn, _aggregator));

        Assert.Equal(50, Output("s1"));
        Assert.Equal(4, _db.Scalar<long>("SELECT edit_count FROM Sessions WHERE id='s1'"));
    }

    [Fact]
    public void Backfill_leaves_a_session_whose_transcript_is_gone_as_it_was()
    {
        SessionRepo.Upsert(_db.Conn, new SessionAggregate
            { SessionId = "gone", FilePath = Path.Combine(_dir, "gone.jsonl"), OutputTokens = 100 });
        _db.Exec("INSERT INTO SessionDailyTokens VALUES ('gone', 'f', '2026-07-01', 0, 100)");

        TranscriptScanner.BackfillReplies(_db.Conn, _aggregator);

        Assert.Equal(100, Output("gone"));
        Assert.Equal(100, DailyOutput("gone"));
    }
}
