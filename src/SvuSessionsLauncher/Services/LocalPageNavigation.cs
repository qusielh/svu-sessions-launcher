using System.Diagnostics;

namespace SvuSessionsLauncher.Services;

/// <summary>
/// Navigation policy for the packaged WebView2 surfaces. A surface may load
/// only its own page from disk; a web link is handed to the default browser
/// instead of the embedded view. Centralising the rule keeps a new surface from
/// shipping with a weaker check than the others.
/// </summary>
internal static class LocalPageNavigation
{
    /// <summary>
    /// True when <paramref name="uri"/> is the packaged page at
    /// <paramref name="pagePath"/>. The query string is ignored, so a page that
    /// reloads with a new theme or language query still counts as the same page.
    /// </summary>
    public static bool IsPage(string? uri, string pagePath)
    {
        return Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
            && parsed.IsFile
            && string.Equals(parsed.LocalPath, pagePath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True for an absolute http or https link.</summary>
    public static bool IsWebLink(string? uri)
    {
        return Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps);
    }

    /// <summary>Opens a validated web link in the user's default browser.</summary>
    public static void OpenInBrowser(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Write($"open link failed: {ex.Message}");
        }
    }
}
