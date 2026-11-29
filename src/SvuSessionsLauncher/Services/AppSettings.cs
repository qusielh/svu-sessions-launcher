using System.IO;
using System.Text.Json;

namespace SvuSessionsLauncher.Services;

/// <summary>
/// Persisted, non-secret application settings (language, remembered username,
/// endpoints). Secrets such as passwords are kept separately in
/// <see cref="ICredentialStore"/>.
/// </summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string Language { get; set; } = "ar";
    public string? LastUserName { get; set; }
    public bool RememberPassword { get; set; }

    /// <summary>When true the launcher signs in automatically at startup using saved credentials.</summary>
    public bool AutoSignIn { get; set; }

    /// <summary>"light" or "dark".</summary>
    public string Theme { get; set; } = "light";

    /// <summary>Accent palette key (see <c>Theming\ThemeManager</c>), or "custom".</summary>
    public string Accent { get; set; } = "teal";

    /// <summary>User-picked global colour ("#RRGGBB") used when <see cref="Accent"/> is "custom".</summary>
    public string AccentHex { get; set; } = string.Empty;

    /// <summary>
    /// Header "radiant" key: "auto" follows the accent, otherwise a
    /// <c>Theming\ThemeManager.HeaderChoices</c> key.
    /// </summary>
    public string Header { get; set; } = "auto";

    /// <summary>Text/icon ink on accent surfaces: "auto", "black", or "white".</summary>
    public string Ink { get; set; } = "auto";

    /// <summary>When true times are shown on the 24-hour clock, otherwise 12-hour (AM/PM).</summary>
    public bool Use24HourClock { get; set; } = true;

    /// <summary>Base URL of the WebDemo service. Overridable in config.</summary>
    public string ServiceUrl { get; set; } = "https://svuis.svuonline.org/SVUIS/WebDemo_wservice/NewSessions2.php?wsdl";

    /// <summary>Folder recordings are saved to from the downloads window. Empty uses the user's Downloads folder.</summary>
    public string DownloadDirectory { get; set; } = string.Empty;

    /// <summary>When true selected recordings are fetched concurrently instead of one by one.</summary>
    public bool DownloadParallel { get; set; }

    /// <summary>Last downloads-window filter picks, restored on reopen.</summary>
    public string DownloadTerm { get; set; } = string.Empty;
    public string DownloadProgram { get; set; } = string.Empty;
    public string DownloadCourse { get; set; } = string.Empty;
    public string DownloadTutor { get; set; } = string.Empty;
    public string DownloadClass { get; set; } = string.Empty;

    /// <summary>Last main-window filter picks, restored on the next sign-in.</summary>
    public int MainModeOption { get; set; } = 1;
    public int MainProgramId { get; set; }
    public int MainCourseId { get; set; }

    public static AppSettings Load() => Load(AppPaths.SettingsFile);

    /// <summary>
    /// Loads settings from an explicit file. Kept separate from
    /// <see cref="Load()"/> so the settings harness can use a temporary file
    /// instead of the live profile.
    /// </summary>
    internal static AppSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();

                // Presets now always derive the header from the accent. Clear
                // any legacy header override so an old preset pick (for example
                // Midnight's ink header) cannot keep a second hue.
                if (!string.Equals(settings.Header, "auto", StringComparison.OrdinalIgnoreCase))
                {
                    settings.Header = "auto";
                    settings.Save(path);
                }

                return settings;
            }
        }
        catch
        {
            // Corrupt or unreadable settings should never block startup.
        }

        return new AppSettings();
    }

    public void Save() => Save(AppPaths.SettingsFile);

    /// <summary>Writes settings to an explicit file; see <see cref="Load(string)"/>.</summary>
    internal void Save(string path)
    {
        try
        {
            AtomicFile.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch
        {
            // Best-effort persistence.
        }
    }
}
