using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ROTA.Application.Models;

/// <summary>
/// One error from a player's browser, cleaned for storage. Everything here came from an anonymous
/// request, so it is untrusted text: cut to length, control characters dropped, and anything that
/// looks like an email address, a token or an id blanked out. No player id or IP is kept.
/// </summary>
public sealed partial record ClientErrorReport(string Kind, string Message, string? Stack, string Version, string Browser)
{
    public const int MaxMessage = 500;
    public const int MaxStack = 4000;

    private static readonly string[] Kinds = { "console", "error", "promise" };

    /// <summary>Null when there is nothing worth keeping.</summary>
    public static ClientErrorReport? Create(string? kind, string? message, string? stack, string? version, string? browser)
    {
        var msg = Clean(message, MaxMessage);
        if (msg.Length == 0) return null;
        var st = Clean(stack, MaxStack);
        return new ClientErrorReport(
            Kinds.Contains(kind) ? kind! : "error",
            msg,
            st.Length == 0 ? null : st,
            VersionPattern().IsMatch(version ?? "") ? version! : "unknown",
            Clean(browser, 160));
    }

    /// <summary>Groups repeats. Numbers are ignored, so one fault reported with different sizes or
    /// line numbers is still one entry; the version counts, so a fault that returns shows as new.</summary>
    public string Fingerprint
    {
        get
        {
            var key = Version + "|" + Digits().Replace(Message, "#");
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
        }
    }

    private static string Clean(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        // Bound the work before the patterns run; the final cut comes after, so blanking can't grow it.
        if (text.Length > max * 2) text = text[..(max * 2)];
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
            if (c == '\n' || !char.IsControl(c)) sb.Append(c);
        var s = sb.ToString();
        s = Token().Replace(s, "[token]");
        s = Email().Replace(s, "[email]");
        s = Id().Replace(s, "[id]");
        s = s.Trim();
        return s.Length > max ? s[..max] : s;
    }

    [GeneratedRegex(@"\d+", RegexOptions.NonBacktracking)] private static partial Regex Digits();
    [GeneratedRegex(@"[A-Za-z0-9_\-]{16,}\.[A-Za-z0-9_\-]{16,}(\.[A-Za-z0-9_\-]*)?|[Bb]earer\s+\S+", RegexOptions.NonBacktracking)] private static partial Regex Token();
    [GeneratedRegex(@"[^\s@<>""']+@[^\s@<>""']+\.[^\s@<>""']+", RegexOptions.NonBacktracking)] private static partial Regex Email();
    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.NonBacktracking)] private static partial Regex Id();
    [GeneratedRegex(@"^\d{1,4}(\.\d{1,4}){1,3}$")] private static partial Regex VersionPattern();
}

/// <summary>One grouped fault as the owner sees it.</summary>
public sealed record ClientErrorEntry(
    string Fingerprint, long Count, DateTimeOffset FirstSeen, DateTimeOffset LastSeen,
    string Kind, string Message, string? Stack, string Version, string Browser);
