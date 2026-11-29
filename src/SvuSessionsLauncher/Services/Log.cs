using System.IO;
using System.Text.RegularExpressions;

namespace SvuSessionsLauncher.Services;

/// <summary>
/// Minimal file logger used for diagnosing live-service problems. Every line
/// is sanitized before it reaches disk: URL query strings and fragments,
/// password-shaped values, XML password elements and explicitly registered
/// account identifiers are removed, so a log can be shared for support without
/// handing over credentials. The file is rotated once it reaches a small size
/// cap instead of growing forever.
/// </summary>
public static class Log
{
    private const int MaxMessageLength = 8_000;
    private const long MaxLogBytes = 1_000_000;
    private const int MaxSensitiveValues = 32;

    private static readonly object Gate = new();
    private static readonly object SecretGate = new();

    // Values that must never reach disk, such as the account and password the
    // user just submitted. Exact, case-insensitive replacement is deliberate:
    // a prose heuristic cannot tell an account from an ordinary word, and the
    // F-025/F-027 attempts to guess mangled real diagnostics ("SvuVoiceHelper
    // not found next to the launcher") while still missing account shapes.
    // Sign-in registers both values before the first service call, so a vendor
    // reply that echoes either one is covered without guessing.
    private static readonly HashSet<string> SensitiveValues = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> SensitiveOrder = new();
    private static Regex? _sensitivePattern;

    private static readonly Regex UrlPattern = new(
        @"https?://[^\s""'<>]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // A fragment can carry an access token just like a query string, so both
    // are cut at the first delimiter instead of only the '?'.
    private static readonly char[] UrlCutChars = { '?', '#' };

    // Covers "password=...", "password: ...", "password":"..." and the same
    // shapes for pwd/secret/token/api-key. The value may be quoted or bare.
    private static readonly Regex SecretAssignmentPattern = new(
        @"(?i)[""']?\b(pass(?:word)?|pwd|secret|token|api[_-]?key)\b[""']?(\s*[=:]\s*)(""[^""]*""|'[^']*'|[^\s,;)]+)",
        RegexOptions.Compiled);

    private static readonly Regex SecretElementPattern = new(
        @"(?is)(<pass(?:word)?\b[^>]*>)(.*?)(</pass(?:word)?>)",
        RegexOptions.Compiled);

    // The WebDemo service uses "Not Found <user>" as its unknown-account
    // pseudo-row. The account is registered as a sensitive value before the
    // service call, so this row is redacted exactly without a prose heuristic.
    // See RegisterSensitive.

    /// <summary>
    /// Registers a value that must never be written to the log. Sign-in calls
    /// this with the account and password before the first service call, so a
    /// vendor reply that echoes either one is redacted even when it appears in
    /// a shape no pattern anticipated. Matching is exact, case-insensitive and
    /// longest-first; very short values intentionally over-redact rather than
    /// risk a leak. Values live for the process lifetime, like the credentials
    /// they protect.
    /// </summary>
    /// <param name="value">The account, password or other identifier to mask.</param>
    public static void RegisterSensitive(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        lock (SecretGate)
        {
            if (!SensitiveValues.Add(value))
            {
                return;
            }

            SensitiveOrder.Add(value);
            if (SensitiveOrder.Count > MaxSensitiveValues)
            {
                var oldest = SensitiveOrder[0];
                SensitiveOrder.RemoveAt(0);
                SensitiveValues.Remove(oldest);
            }

            // A single alternation replaces every value in one pass, so a
            // secret that happens to equal the replacement text cannot be
            // rewritten twice. Longest-first prevents a shorter value from
            // hiding the tail of a longer one.
            _sensitivePattern = new Regex(
                string.Join("|", SensitiveOrder
                    .OrderByDescending(item => item.Length)
                    .Select(Regex.Escape)),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        }
    }

    /// <summary>
    /// Removes diagnostic files written by the retired Java engine. That engine
    /// wrote the account into every connection frame; the current client never
    /// writes or reads the frame dump. The app log is removed only when it
    /// carries the legacy <c>engine: 4:</c> marker, so a current-build log is
    /// never discarded. Called once at startup before the first new log line.
    /// </summary>
    public static void CleanupLegacyDiagnostics()
    {
        try
        {
            var frameDump = new FileInfo(AppPaths.LegacySessionDebugFile);
            if (frameDump.Exists)
            {
                frameDump.Delete();
            }

            DeleteIfLegacyEngineLog(AppPaths.PreviousLogFile);
            DeleteIfLegacyEngineLog(AppPaths.LogFile);
        }
        catch
        {
            // A locked or read-only file must not stop startup. The next run
            // retries; the current log is still sanitized by Write.
        }
    }

    private static void DeleteIfLegacyEngineLog(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > 8_000_000)
        {
            return;
        }

        // The retired engine wrote "engine: 4: <account>". The C# client never
        // emits this marker. The cap keeps a hand-edited giant log from making
        // startup read it; such a file is left for the user to inspect.
        if (File.ReadAllText(path).Contains("engine: 4:", StringComparison.Ordinal))
        {
            file.Delete();
        }
    }

    public static void Write(string message)
    {
        try
        {
            var safe = Sanitize(message);
            lock (Gate)
            {
                RotateIfNeeded();
                File.AppendAllText(
                    AppPaths.LogFile,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {safe}\r\n");
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }

    /// <summary>
    /// Removes the parts of a message that should never be persisted. Public
    /// for tests and for reviewers who want to check the exact transformation.
    /// Registered values are masked in every shape; unregistered prose is left
    /// alone.
    /// </summary>
    public static string Sanitize(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return string.Empty;
        }

        var text = SecretElementPattern.Replace(message, "$1***$3");
        text = SecretAssignmentPattern.Replace(text, "$1$2***");

        // Strip URLs before masking values: a password in a query string must
        // disappear with the query, not leave a truncated URL behind.
        text = UrlPattern.Replace(text, match => StripQueryAndFragment(match.Value));

        Regex? sensitive;
        lock (SecretGate)
        {
            sensitive = _sensitivePattern;
        }

        if (sensitive is not null)
        {
            text = sensitive.Replace(text, "<redacted>");

            // The exact-value pass leaves the wrapper characters in place.
            // Collapse the common wrappers so an angle-bracketed or quoted
            // pseudo-row reads as one marker instead of <<redacted>>. This is
            // cosmetic; the account itself is already gone.
            text = text
                .Replace("<<redacted>>", "<redacted>", StringComparison.Ordinal)
                .Replace("'<redacted>'", "<redacted>", StringComparison.Ordinal)
                .Replace("\"<redacted>\"", "<redacted>", StringComparison.Ordinal);
        }

        if (text.Length > MaxMessageLength)
        {
            text = text[..MaxMessageLength] + "\u2026";
        }

        return text;
    }

    private static string StripQueryAndFragment(string url)
    {
        int cut = url.IndexOfAny(UrlCutChars);
        string trimmed = cut < 0 ? url : url[..cut];

        // A URL can carry credentials before the host. The app never builds one,
        // but a server-supplied error string can, so remove it as well.
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0)
        {
            int scheme = trimmed.IndexOf("://", StringComparison.Ordinal);
            int at = scheme < 0 ? -1 : trimmed.IndexOf('@', scheme + 3);
            if (at > scheme + 3)
            {
                return trimmed[..(scheme + 3)] + trimmed[(at + 1)..];
            }
        }

        return trimmed;
    }

    private static void RotateIfNeeded()
    {
        var file = new FileInfo(AppPaths.LogFile);
        if (!file.Exists || file.Length < MaxLogBytes)
        {
            return;
        }

        File.Delete(AppPaths.PreviousLogFile);
        File.Move(AppPaths.LogFile, AppPaths.PreviousLogFile);
    }
}
