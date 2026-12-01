using System.Reflection;
using System.Runtime.InteropServices;

namespace SvuSessionsLauncher.Services;

/// <summary>
/// One startup line that names the exact binary serving the session. The S-01
/// and S-03 reports both covered a live failure without recording whether the
/// installed beta or an older bin build produced it. The line carries the
/// informational version (including the source revision when the SDK stamps
/// it), file version, process id, architecture, install flavour, runtime, OS,
/// and executable path.
///
/// <para>The path is redacted before it reaches the support log. A log can then
/// be attached to a report without exposing the Windows profile name.</para>
/// </summary>
public static class BuildIdentity
{
    /// <summary>Formats the running build for the support log.</summary>
    /// <returns>One single-line description with no account or credential data.</returns>
    public static string Describe()
    {
        Assembly assembly = typeof(BuildIdentity).Assembly;
        string informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? "unknown";
        string fileVersion = assembly.GetName().Version?.ToString() ?? "unknown";
        string architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        string install = UpdateInstaller.IsInstalledCopy() ? "installed" : "portable";
        string path = SanitizePath(Environment.ProcessPath ?? AppContext.BaseDirectory);

        return "build:"
            + $" version={informational}"
            + $" fileVersion={fileVersion}"
            + $" pid={Environment.ProcessId}"
            + $" arch={architecture}"
            + $" install={install}"
            + $" runtime=\"{RuntimeInformation.FrameworkDescription}\""
            + $" os=\"{RuntimeInformation.OSDescription}\""
            + $" path=\"{path}\"";
    }

    /// <summary>
    /// Replaces the current Windows profile directory and user name in a path
    /// with <c>%USERPROFILE%</c> and <c>%USERNAME%</c>.
    /// </summary>
    /// <param name="path">A path that may contain the current profile or user name.</param>
    /// <returns>The redacted path, or <c>unknown</c> when the input is empty.</returns>
    public static string SanitizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "unknown";
        }

        string result = path;

        // The profile prefix replaces the common case in one step. The user
        // name replacement still covers a path on another drive or a relocated
        // profile that the prefix match misses.
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile))
        {
            result = ReplaceIgnoreCase(result, profile, "%USERPROFILE%");
        }

        string user = Environment.UserName;
        if (!string.IsNullOrEmpty(user) && user.Length >= 3)
        {
            result = ReplaceIgnoreCase(result, user, "%USERNAME%");
        }

        return result;
    }

    private static string ReplaceIgnoreCase(string text, string value, string replacement) =>
        text.Replace(value, replacement, StringComparison.OrdinalIgnoreCase);
}
