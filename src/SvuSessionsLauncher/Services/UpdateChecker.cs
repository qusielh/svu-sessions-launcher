using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SvuSessionsLauncher.Services;

/// <summary>
/// Checks the public GitHub release feed for a newer build. The check is
/// deliberately small and unauthenticated: one request per app start, no
/// token, and no account data. It runs after the studio is visible and a
/// failure is silent, so a missing network never delays or blocks the app.
/// The checker never downloads or installs anything; when it finds a newer
/// release, <see cref="UpdateDownloader"/> and <see cref="UpdateInstaller"/>
/// handle the verified, user-started update.
/// </summary>
public static class UpdateChecker
{
    private static readonly Uri ReleasesEndpoint = new(
        "https://api.github.com/repos/qusielh/svu-sessions-launcher/releases?per_page=20");

    private static readonly HttpClient Client = CreateClient();

    /// <summary>The running build's informational version, without build metadata.</summary>
    public static string CurrentVersion
    {
        get
        {
            var informational = typeof(UpdateChecker).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                var plus = informational.IndexOf('+');
                return plus >= 0 ? informational[..plus] : informational;
            }

            var version = typeof(UpdateChecker).Assembly.GetName().Version;
            return version is null
                ? "0.0.0"
                : $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
        }
    }

    /// <summary>
    /// Fetches the release feed and returns the highest release newer than
    /// <paramref name="currentVersion"/>, or <c>null</c> when the feed is
    /// unreachable, rate-limited, malformed, or has nothing newer.
    /// </summary>
    /// <param name="currentVersion">The running semantic version, for example <c>3.0.0-beta.1</c>.</param>
    /// <param name="endpoint">Test seam; defaults to the public GitHub releases endpoint.</param>
    /// <param name="ct">Cancels the request.</param>
    public static async Task<UpdateRelease?> CheckAsync(
        string currentVersion,
        Uri? endpoint = null,
        CancellationToken ct = default)
    {
        try
        {
            using var response = await Client.GetAsync(
                endpoint ?? ReleasesEndpoint,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseReleases(json, currentVersion);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Selects the highest non-draft release whose tag is newer than the
    /// current version. Prereleases are included because this is a beta
    /// channel; drafts are never shown. A release without a usable
    /// <c>html_url</c> falls back to a URL built from a safe tag.
    /// </summary>
    /// <param name="json">The GitHub releases JSON array.</param>
    /// <param name="currentVersion">The running semantic version.</param>
    /// <returns>The newest release, or <c>null</c>.</returns>
    public static UpdateRelease? ParseReleases(string? json, string currentVersion)
    {
        if (string.IsNullOrWhiteSpace(json)
            || !SemVersion.TryParse(currentVersion, out var current))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            UpdateRelease? best = null;
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (element.TryGetProperty("draft", out var draft)
                    && draft.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                if (!element.TryGetProperty("tag_name", out var tagElement)
                    || tagElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var tag = tagElement.GetString();
                if (!SemVersion.TryParse(tag, out var version)
                    || version.CompareTo(current) <= 0)
                {
                    continue;
                }

                var url = ReleaseUrl(element, tag!);
                if (url is null)
                {
                    continue;
                }

                var name = element.TryGetProperty("name", out var nameElement)
                    && nameElement.ValueKind == JsonValueKind.String
                        ? nameElement.GetString()
                        : null;

                var assets = ParseAssets(element);
                var release = new UpdateRelease(
                    tag!,
                    string.IsNullOrWhiteSpace(name) ? tag! : name!,
                    url,
                    version,
                    assets.Setup,
                    assets.Checksums);

                if (best is null || release.Version.CompareTo(best.Version) > 0)
                {
                    best = release;
                }
            }

            return best;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Accepts only the project's own HTTPS release pages. The page passes the
    /// release URL back when the user clicks "View release"; this check keeps a
    /// compromised or malformed feed from opening an arbitrary target.
    /// </summary>
    public static bool IsAllowedReleaseUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort
            && string.IsNullOrEmpty(uri.UserInfo)
            && uri.Query.Length == 0
            && uri.Fragment.Length == 0
            && uri.AbsolutePath.StartsWith(
                "/qusielh/svu-sessions-launcher/releases/",
                StringComparison.Ordinal);
    }

    /// <summary>
    /// Finds the two assets the updater can install: the x64 setup and the
    /// release's <c>SHA256SUMS.txt</c>. Both must be present and valid; a
    /// release without them stays a "View release" link instead of an
    /// unverifiable install.
    /// </summary>
    private static (UpdateAsset? Setup, UpdateAsset? Checksums) ParseAssets(JsonElement element)
    {
        if (!element.TryGetProperty("assets", out var assets)
            || assets.ValueKind != JsonValueKind.Array)
        {
            return (null, null);
        }

        UpdateAsset? setup = null;
        UpdateAsset? checksums = null;
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object
                || !asset.TryGetProperty("name", out var nameElement)
                || nameElement.ValueKind != JsonValueKind.String
                || !asset.TryGetProperty("browser_download_url", out var urlElement)
                || urlElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var name = nameElement.GetString();
            var url = urlElement.GetString();
            if (name is null
                || url is null
                || !IsSafeAssetName(name)
                || !IsAllowedAssetUrl(url, name)
                || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                continue;
            }

            var size = 0L;
            if (asset.TryGetProperty("size", out var sizeElement)
                && sizeElement.ValueKind == JsonValueKind.Number)
            {
                sizeElement.TryGetInt64(out size);
            }

            // A setup above the cap is not a plausible release asset and must
            // never be streamed to disk.
            if (size > UpdateDownloader.MaxSetupBytes)
            {
                continue;
            }

            if (setup is null
                && name.StartsWith("SVU-Sessions-Launcher-", StringComparison.Ordinal)
                && name.EndsWith("-setup.exe", StringComparison.OrdinalIgnoreCase))
            {
                setup = new UpdateAsset(name, uri, size);
            }
            else if (checksums is null
                && string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
            {
                checksums = new UpdateAsset(name, uri, size);
            }
        }

        return (setup, checksums);
    }

    /// <summary>
    /// Accepts only this repository's release-download URLs, and only when the
    /// URL's final segment is the asset name the feed declared. GitHub serves
    /// assets from <c>github.com</c> and redirects to a storage host; the
    /// redirect is followed by <see cref="HttpClient"/>.
    /// </summary>
    public static bool IsAllowedAssetUrl(string? url, string? assetName)
    {
        if (string.IsNullOrWhiteSpace(assetName)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.Query.Length != 0
            || uri.Fragment.Length != 0
            || !uri.AbsolutePath.StartsWith(
                "/qusielh/svu-sessions-launcher/releases/download/",
                StringComparison.Ordinal))
        {
            return false;
        }

        var last = uri.Segments.Length == 0
            ? string.Empty
            : Uri.UnescapeDataString(uri.Segments[^1]);
        return string.Equals(last, assetName, StringComparison.Ordinal);
    }

    private static bool IsSafeAssetName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200)
        {
            return false;
        }

        if (name is "." or ".."
            || name.Contains('/')
            || name.Contains('\\')
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Reads the expected SHA256 for <paramref name="fileName"/> from a
    /// <c>SHA256SUMS.txt</c> body. Accepts the project's
    /// <c>SHA256  &lt;hash&gt;  &lt;name&gt;</c> form and the common
    /// <c>&lt;hash&gt;  &lt;name&gt;</c> / <c>&lt;hash&gt; *&lt;name&gt;</c>
    /// forms. Returns <c>null</c> when the file is missing or malformed, so an
    /// update is never installed without a published digest.
    /// </summary>
    public static string? ParseChecksums(string? text, string fileName)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("SHA256", StringComparison.OrdinalIgnoreCase))
            {
                line = line[6..].TrimStart();
            }

            var match = Regex.Match(line, @"^([0-9A-Fa-f]{64})\s+\*?(.+)$");
            if (!match.Success)
            {
                continue;
            }

            if (string.Equals(match.Groups[2].Value.Trim(), fileName, StringComparison.OrdinalIgnoreCase))
            {
                return match.Groups[1].Value.ToUpperInvariant();
            }
        }

        return null;
    }

    private static string? ReleaseUrl(JsonElement element, string tag)
    {
        if (element.TryGetProperty("html_url", out var urlElement)
            && urlElement.ValueKind == JsonValueKind.String)
        {
            var url = urlElement.GetString();
            if (IsAllowedReleaseUrl(url))
            {
                return url;
            }
        }

        if (!IsSafeTag(tag))
        {
            return null;
        }

        return "https://github.com/qusielh/svu-sessions-launcher/releases/tag/"
            + Uri.EscapeDataString(tag);
    }

    private static bool IsSafeTag(string tag)
    {
        if (tag.Length is 0 or > 128)
        {
            return false;
        }

        foreach (var c in tag)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SvuSessionsLauncher/" + CurrentVersion);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }
}

/// <summary>A downloadable asset attached to a release.</summary>
/// <param name="Name">The asset filename as published.</param>
/// <param name="Url">A validated <c>https://github.com/qusielh/...</c> download URL.</param>
/// <param name="Size">The declared size in bytes, or zero when GitHub omitted it.</param>
public sealed record UpdateAsset(string Name, Uri Url, long Size);

/// <summary>A release newer than the running build, ready for the studio banner.</summary>
/// <param name="Tag">The Git tag, for example <c>v3.0.1</c>.</param>
/// <param name="Name">The release title, or the tag when the title is empty.</param>
/// <param name="Url">A validated <c>https://github.com/qusielh/...</c> release page.</param>
/// <param name="Version">The parsed semantic version.</param>
/// <param name="Setup">The x64 setup asset, or <c>null</c> when the release has none.</param>
/// <param name="Checksums">The <c>SHA256SUMS.txt</c> asset, or <c>null</c>.</param>
public sealed record UpdateRelease(
    string Tag,
    string Name,
    string Url,
    SemVersion Version,
    UpdateAsset? Setup = null,
    UpdateAsset? Checksums = null)
{
    /// <summary>The normalized version without a leading <c>v</c>.</summary>
    public string DisplayVersion => Version.ToString();

    /// <summary>True when the release can be downloaded and verified in place.</summary>
    public bool CanInstall => Setup is not null && Checksums is not null;
}

/// <summary>
/// A small semantic-version parser and comparer. It handles the forms the
/// project and GitHub use: an optional leading <c>v</c>, three numeric parts,
/// dot-separated prerelease identifiers, and ignored build metadata. Numeric
/// identifiers compare numerically and rank below alphabetic ones, and a
/// release without a prerelease ranks above any prerelease of the same core.
/// </summary>
public sealed class SemVersion : IComparable<SemVersion>
{
    private readonly string[] _preRelease;

    private SemVersion(int major, int minor, int patch, string[] preRelease)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        _preRelease = preRelease;
    }

    public int Major { get; }

    public int Minor { get; }

    public int Patch { get; }

    public IReadOnlyList<string> PreRelease => _preRelease;

    /// <summary>Parses <c>3.0.0-beta.1</c>, <c>v3.0.1</c>, and similar tags.</summary>
    public static bool TryParse(string? text, out SemVersion version)
    {
        version = null!;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        if (value.Length > 0 && value[0] is 'v' or 'V')
        {
            value = value[1..];
        }

        var plus = value.IndexOf('+');
        if (plus >= 0)
        {
            if (!IsValidIdentifierList(value[(plus + 1)..]))
            {
                return false;
            }

            value = value[..plus];
        }

        var dash = value.IndexOf('-');
        var core = dash >= 0 ? value[..dash] : value;
        var pre = dash >= 0 ? value[(dash + 1)..] : string.Empty;

        var parts = core.Split('.');
        if (parts.Length != 3
            || !TryNumber(parts[0], out var major)
            || !TryNumber(parts[1], out var minor)
            || !TryNumber(parts[2], out var patch))
        {
            return false;
        }

        if (dash >= 0 && pre.Length == 0)
        {
            return false;
        }

        string[] identifiers;
        if (pre.Length == 0)
        {
            identifiers = Array.Empty<string>();
        }
        else
        {
            if (!IsValidIdentifierList(pre))
            {
                return false;
            }

            identifiers = pre.Split('.');
        }

        version = new SemVersion(major, minor, patch, identifiers);
        return true;
    }

    public int CompareTo(SemVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var result = Major.CompareTo(other.Major);
        if (result != 0)
        {
            return result;
        }

        result = Minor.CompareTo(other.Minor);
        if (result != 0)
        {
            return result;
        }

        result = Patch.CompareTo(other.Patch);
        if (result != 0)
        {
            return result;
        }

        var left = _preRelease;
        var right = other._preRelease;
        if (left.Length == 0 && right.Length == 0)
        {
            return 0;
        }

        if (left.Length == 0)
        {
            return 1;
        }

        if (right.Length == 0)
        {
            return -1;
        }

        for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            result = CompareIdentifier(left[i], right[i]);
            if (result != 0)
            {
                return result;
            }
        }

        return left.Length.CompareTo(right.Length);
    }

    public override string ToString()
    {
        var core = $"{Major}.{Minor}.{Patch}";
        return _preRelease.Length == 0
            ? core
            : core + "-" + string.Join(".", _preRelease);
    }

    private static int CompareIdentifier(string left, string right)
    {
        var leftNumeric = IsNumeric(left);
        var rightNumeric = IsNumeric(right);
        if (leftNumeric && rightNumeric)
        {
            if (long.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out var leftValue)
                && long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var rightValue))
            {
                return leftValue.CompareTo(rightValue);
            }

            var length = left.Length.CompareTo(right.Length);
            return length != 0 ? length : string.CompareOrdinal(left, right);
        }

        if (leftNumeric)
        {
            return -1;
        }

        return rightNumeric ? 1 : string.CompareOrdinal(left, right);
    }

    private static bool IsNumeric(string value)
    {
        foreach (var c in value)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return value.Length > 0;
    }

    private static bool IsValidIdentifierList(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        foreach (var identifier in text.Split('.'))
        {
            if (identifier.Length == 0)
            {
                return false;
            }

            foreach (var c in identifier)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c == '-'))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool TryNumber(string text, out int value)
    {
        value = 0;
        if (text.Length == 0)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
