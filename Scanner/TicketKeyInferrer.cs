using System.Text.RegularExpressions;

namespace AIUsage.Scanner;

public sealed partial class TicketKeyInferrer(HashSet<string> projectKeyAllowlist, bool clickUpNative = false)
{
    [GeneratedRegex(@"\b[A-Z][A-Z0-9]{1,9}-\d{1,6}\b")]
    private static partial Regex KeyRegex();

    // A bare ClickUp task id (no invented prefix — see TicketKey), bounded by non-alphanumeric
    // characters so it isn't picked out of the middle of an unrelated word or token.
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?=[0-9a-z]*[0-9])(?=[0-9a-z]*[a-z])[0-9a-z]{6,12}(?![0-9a-z])",
        RegexOptions.IgnoreCase)]
    private static partial Regex ClickUpNativeRegex();

    // A ClickUp id opening a session title ("86b1abcde Fix the login page"). Stricter than the id grammar
    // because titles are prose: two digits or more, one of them before a letter, and a space or the
    // end after it, so "phase2 plan", "base64 bug" and "log4net upgrade" don't count.
    [GeneratedRegex(@"^\s*(?=[a-z]*[0-9][0-9a-z]*[a-z])(?=[a-z]*[0-9][a-z]*[0-9])([0-9a-z]{6,12})(?=\s|\z)")]
    private static partial Regex TitleIdRegex();

    // Names of standards and the like that have the shape of a JIRA key: UTF-8, SHA-256, ISO-8601,
    // CVE-2024 (from CVE-2024-12345), and line ranges (L106-118).
    [GeneratedRegex(@"^(?:UTF|SHA|ISO|CVE|CWE|RFC|AES|RSA|L\d+)-")]
    private static partial Regex NonTicketRegex();

    /// <summary>True for text that only looks like a ticket key. A project really called one of these
    /// can still be used by naming it in the allowlist.</summary>
    public static bool IsKnownNonTicket(string key) => NonTicketRegex().IsMatch(key);

    /// <summary>The ClickUp task id a session title starts with, or null. Works whether or not ClickUp
    /// is enabled: putting the id first is a deliberate way of naming the session.</summary>
    public static string? KeyFromTitle(string? title) =>
        title is not null && TitleIdRegex().Match(title) is { Success: true } m ? m.Groups[1].Value : null;

    private static readonly HashSet<string> NonBranches = ["", "HEAD", "main", "master"];

    public bool IsRealBranch(string? branch) =>
        branch is not null && !NonBranches.Contains(branch.Trim());

    /// <summary>Extract ticket keys from arbitrary text, filtered by the project-key allowlist.</summary>
    public IEnumerable<string> Extract(string? text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        foreach (Match m in KeyRegex().Matches(text))
        {
            var key = m.Value;
            var project = key[..key.IndexOf('-')];
            if (projectKeyAllowlist.Count == 0 ? !IsKnownNonTicket(key) : projectKeyAllowlist.Contains(project))
                yield return key;
        }
        if (!clickUpNative) yield break;
        // Native ids are unambiguous ClickUp references, so the project allowlist doesn't apply.
        foreach (Match m in ClickUpNativeRegex().Matches(text))
        {
            var key = Data.TicketKey.Normalize(m.Value);
            if (Data.TicketKey.IsClickUpNative(key)) yield return key;
        }
    }
}
