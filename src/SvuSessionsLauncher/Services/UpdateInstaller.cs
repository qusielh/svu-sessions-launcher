using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace SvuSessionsLauncher.Services;

/// <summary>
/// Decides whether the running copy is the per-user install the updater may
/// replace, and starts the verified setup in silent mode. The installer is
/// per-user (<c>PrivilegesRequired=lowest</c>), so this never asks for
/// elevation; it closes the app through Inno's Restart Manager support and
/// relaunches it only when the updater passes <c>/RELAUNCH=1</c>.
/// </summary>
public static class UpdateInstaller
{
    /// <summary>The uninstall key Inno creates for the project's fixed AppId.</summary>
    private const string UninstallKey =
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{139FD741-0EB5-468B-BD78-641B5891DD0E}_is1";

    /// <summary>
    /// The silent install command. <c>/CLOSEAPPLICATIONS</c> lets Inno close a
    /// still-shutting-down launcher, and <c>/RELAUNCH=1</c> makes the installer
    /// start the new build when it finishes. The user's settings live under
    /// app data, so they survive the replacement.
    /// </summary>
    public const string SilentArguments =
        "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RELAUNCH=1";

    /// <summary>
    /// True when the running executable sits in the folder recorded by the
    /// installer's uninstall entry. A portable copy is not silently replaced:
    /// its banner keeps the "View release" action instead.
    /// </summary>
    public static bool IsInstalledCopy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            if (key is null)
            {
                return false;
            }

            var location = key.GetValue("InstallLocation") as string
                ?? key.GetValue("Inno Setup: App Path") as string;
            return MatchesInstallLocation(
                location,
                Path.GetDirectoryName(Environment.ProcessPath));
        }
        catch (Exception)
        {
            // A missing or unreadable key means "not the installed copy"; the
            // release page is still available.
            return false;
        }
    }

    /// <summary>
    /// Compares the installer's recorded folder with the running folder after
    /// normalizing separators, trailing separators, and case. Exposed for the
    /// harness so the comparison does not need a real registry entry.
    /// </summary>
    public static bool MatchesInstallLocation(string? installLocation, string? runningDirectory)
    {
        if (string.IsNullOrWhiteSpace(installLocation)
            || string.IsNullOrWhiteSpace(runningDirectory))
        {
            return false;
        }

        try
        {
            var installed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installLocation));
            var running = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runningDirectory));
            return string.Equals(installed, running, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Starts the setup after re-checking that it is the file the downloader
    /// verified and that it still lives under the updates root. Returns false
    /// instead of throwing so the banner can offer the release page.
    /// </summary>
    /// <param name="setupPath">The verified setup file.</param>
    /// <param name="expectedSha256">The digest from the release's SHA256SUMS.txt.</param>
    /// <param name="updatesRoot">The root the updater owns.</param>
    public static bool Launch(string? setupPath, string? expectedSha256, string? updatesRoot)
    {
        if (string.IsNullOrWhiteSpace(setupPath)
            || string.IsNullOrWhiteSpace(expectedSha256)
            || string.IsNullOrWhiteSpace(updatesRoot)
            || !File.Exists(setupPath))
        {
            return false;
        }

        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(updatesRoot));
            var file = Path.GetFullPath(setupPath);
            var prefix = root + Path.DirectorySeparatorChar;
            if (!file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            using (var stream = new FileStream(
                file,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81_920,
                useAsync: false))
            {
                var actual = Convert.ToHexString(SHA256.HashData(stream));
                if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = file,
                Arguments = SilentArguments,
                WorkingDirectory = Path.GetDirectoryName(file)!,
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
