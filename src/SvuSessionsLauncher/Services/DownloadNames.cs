using System.IO;

namespace SvuSessionsLauncher.Services;

/// <summary>
/// Turns server-provided session and file names into names that are safe to
/// create under the user's download folder. The rules are deliberately
/// conservative: separators and rooted paths cannot survive, and Windows device
/// names are prefixed so a recording can never be written to NUL.
/// </summary>
internal static class DownloadNames
{
    // Windows reserves these names in every directory and with any extension:
    // "NUL.lrec" is the NUL device, not a file. The superscript digits are
    // reserved for the COM and LPT names as well.
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "COM\u00B9", "COM\u00B2", "COM\u00B3",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "LPT\u00B9", "LPT\u00B2", "LPT\u00B3"
    };

    /// <summary>
    /// A course or class folder component. Invalid characters become '_', the
    /// result cannot be rooted or contain a separator, and a reserved device
    /// name is prefixed.
    /// </summary>
    public static string FolderPart(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (char c in value.Trim())
        {
            builder.Append(invalid.Contains(c) ? '_' : c);
        }

        string result = builder.ToString().Trim().TrimEnd('.', ' ').TrimEnd();
        return IsReserved(result) ? "_" + result : result;
    }

    /// <summary>
    /// The readable name for a single-file session. Only letters, digits, '_'
    /// and '-' survive, so the result cannot contain a path separator. A
    /// reserved device name is prefixed before the extension is added.
    /// </summary>
    public static string FriendlyFileName(
        string order, string course, string klass, string term, string url, ISet<string> usedNames)
    {
        string stem = string.Join("_", new[]
        {
            Sanitize(order), Sanitize(course), Sanitize(klass), Sanitize(term)
        }.Where(part => part.Length > 0));

        if (stem.Length == 0)
        {
            stem = Sanitize(Path.GetFileNameWithoutExtension(url));
        }

        if (stem.Length == 0)
        {
            stem = "session";
        }

        string baseName = IsReserved(stem) ? "_" + stem : stem;
        string candidate = baseName + ".lrec";
        int suffix = 2;
        while (!usedNames.Add(candidate))
        {
            candidate = $"{baseName} ({suffix++}).lrec";
        }

        return candidate;
    }

    /// <summary>
    /// The archive's own file name, kept for bundles so every recording stays
    /// traceable to the page it came from. Only path-invalid characters are
    /// replaced; the name itself is not reshaped.
    /// </summary>
    public static string ServerFileName(string url)
    {
        string name = "";
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            name = Path.GetFileName(uri.LocalPath);
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            name = Path.GetFileName(url);
        }

        name = SanitizeFileName(name);
        if (name.Length == 0)
        {
            return "recording.lrec";
        }

        return name.EndsWith(".lrec", StringComparison.OrdinalIgnoreCase) ? name : name + ".lrec";
    }

    /// <summary>
    /// Replaces characters Windows cannot store, trims the trailing dots and
    /// spaces Windows would discard, and prefixes a reserved device name.
    /// </summary>
    public static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (char c in value.Trim())
        {
            builder.Append(invalid.Contains(c) ? '_' : c);
        }

        string result = builder.ToString().Trim().TrimEnd('.', ' ');
        return IsReserved(result) ? "_" + result : result;
    }

    private static string Sanitize(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var builder = new System.Text.StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (char.IsLetterOrDigit(c) || c is '_' or '-')
            {
                builder.Append(c);
            }
        }

        return builder.ToString().Trim();
    }

    private static bool IsReserved(string name)
    {
        int dot = name.IndexOf('.');
        string stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ');
        return stem.Length > 0 && ReservedNames.Contains(stem);
    }
}
