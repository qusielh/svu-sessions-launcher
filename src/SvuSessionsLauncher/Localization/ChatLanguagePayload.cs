using System.Text.Json;

namespace SvuSessionsLauncher.Localization;

/// <summary>
/// Builds the single JSON message that carries the chat page's language and
/// full string table. Kept out of the window so the payload can be verified
/// without a WebView2 instance.
/// </summary>
public static class ChatLanguagePayload
{
    /// <summary>
    /// Serializes the active language, its direction, and every "chat.*" label
    /// as one message. A single table makes a language switch atomic on the
    /// page and keeps the shipped English as its fallback.
    /// </summary>
    public static string Build(Loc loc) =>
        JsonSerializer.Serialize(new
        {
            t = "language",
            code = loc.Language,
            dir = loc.IsRightToLeft ? "rtl" : "ltr",
            strings = loc.Subset("chat.")
        });
}
