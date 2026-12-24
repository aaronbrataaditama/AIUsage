using System.Globalization;
using System.Text.RegularExpressions;

namespace AIUsage.Pricing;

/// <summary>$ per million tokens for one model.</summary>
public sealed record ModelRate(double Input, double Output, double CacheWrite5m, double CacheWrite1h, double CacheRead);

/// <summary>An estimated cost in dollars, split by what the tokens were.</summary>
public readonly record struct CostParts(double Input, double Output, double CacheWrite, double CacheRead)
{
    public double Total => Input + Output + CacheWrite + CacheRead;

    public static CostParts operator +(CostParts a, CostParts b) =>
        new(a.Input + b.Input, a.Output + b.Output, a.CacheWrite + b.CacheWrite, a.CacheRead + b.CacheRead);
}

/// <summary>
/// Anthropic's public API list prices, checked 2026-12-24 against
/// https://platform.claude.com/docs/en/about-claude/pricing. The only price table in the app.
/// Keyed by family, then by the lowest model version a price applies to (descending), because
/// Anthropic re-prices within a family — a family-only lookup mis-costs older transcripts.
/// Fast mode, batch and data-residency pricing are not modelled.
/// </summary>
public static partial class ModelRates
{
    /// <summary>Haiku 5.5 charges more for a request whose whole prompt (input + cache writes +
    /// cache reads) exceeds this many tokens. No other current model has a prompt-size tier.</summary>
    public const long LongPromptTokens = 100_000;

    private static readonly ModelRate Free = new(0, 0, 0, 0, 0);
    private static readonly ModelRate Haiku55Long = new(0.5, 2.5, 0.625, 1, 0.05);

    // Version is major * 100 + minor, so 5.5 → 505 and a future 4.10 sorts above 4.9.
    private static readonly (int MinVersion, ModelRate Rate)[] Fable =
    [
        (502, new(8, 40, 10, 16, 0.2)),
        (501, new(10, 50, 12.5, 20, 0.25)),
        (0, new(10, 50, 12.5, 20, 1)),
    ];
    private static readonly (int MinVersion, ModelRate Rate)[] Opus =
    [
        (505, new(4, 20, 5, 8, 0.2)),
        (405, new(5, 25, 6.25, 10, 0.5)),
        (0, new(15, 75, 18.75, 30, 1.5)),
    ];
    private static readonly (int MinVersion, ModelRate Rate)[] Sonnet =
    [
        (505, new(2, 10, 2.5, 4, 0.1)),
        (500, new(2, 10, 2.5, 4, 0.2)),
        (0, new(3, 15, 3.75, 6, 0.3)),
    ];
    private static readonly (int MinVersion, ModelRate Rate)[] Haiku =
    [
        (505, new(0.1, 0.5, 0.125, 0.2, 0.01)),
        (405, new(1, 5, 1.25, 2, 0.1)),
        (305, new(0.8, 4, 1, 1.6, 0.08)),
        (0, new(0.25, 1.25, 0.3, 0.5, 0.03)),
    ];

    /// <summary>
    /// The rate for a transcript model id. Handles both id shapes (<c>claude-opus-4-8</c> and the
    /// older <c>claude-3-5-haiku-20241022</c>): the version is the first two numbers once the date
    /// stamp is dropped. An id with no number (a bare alias) prices as the newest in its family, an
    /// unrecognised id as current Opus, and Claude Code's <c>&lt;synthetic&gt;</c> turns are free.
    /// </summary>
    public static ModelRate For(string? model, bool longPrompt = false)
    {
        var id = (model ?? "").ToLowerInvariant();
        if (id.Contains("synthetic")) return Free;

        var table = id.Contains("haiku") ? Haiku
            : id.Contains("sonnet") ? Sonnet
            : id.Contains("fable") || id.Contains("mythos") ? Fable
            : Opus;

        var version = VersionOf(id);
        if (table == Haiku && longPrompt && version >= 505) return Haiku55Long;
        return table.First(t => version >= t.MinVersion).Rate;
    }

    public static CostParts Cost(string? model, bool longPrompt,
        long input, long output, long cacheWrite5m, long cacheWrite1h, long cacheRead)
    {
        var r = For(model, longPrompt);
        return new CostParts(
            input * r.Input / 1e6,
            output * r.Output / 1e6,
            (cacheWrite5m * r.CacheWrite5m + cacheWrite1h * r.CacheWrite1h) / 1e6,
            cacheRead * r.CacheRead / 1e6);
    }

    private static int VersionOf(string id)
    {
        // Drop a date stamp and anything after it, and a "[1m]" context suffix, so neither is read
        // as part of the version.
        var numbers = Number().Matches(Suffix().Replace(id, ""));
        if (numbers.Count == 0) return int.MaxValue;
        var major = int.Parse(numbers[0].Value, CultureInfo.InvariantCulture);
        var minor = numbers.Count > 1 ? int.Parse(numbers[1].Value, CultureInfo.InvariantCulture) : 0;
        return major * 100 + minor;
    }

    [GeneratedRegex(@"-\d{8}.*$|\[.*$")]
    private static partial Regex Suffix();

    [GeneratedRegex(@"\d{1,3}")]
    private static partial Regex Number();
}
