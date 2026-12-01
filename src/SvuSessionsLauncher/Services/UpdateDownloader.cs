using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace SvuSessionsLauncher.Services;

/// <summary>A setup file that was downloaded and matched its published SHA256.</summary>
/// <param name="Path">The verified setup file on disk.</param>
/// <param name="Sha256">The uppercase hex digest the file matched.</param>
/// <param name="Version">The release version, for the log and the banner.</param>
public sealed record DownloadedUpdate(string Path, string Sha256, string Version);

/// <summary>
/// Downloads the setup asset and verifies it against the release's
/// <c>SHA256SUMS.txt</c> before anything is allowed to run. The download is
/// deliberately boring: HTTPS to the GitHub asset URL, a bounded size, a
/// streamed hash, and a rename only after every check passes.
/// </summary>
public static class UpdateDownloader
{
    /// <summary>The folder name under local app data that holds update payloads.</summary>
    public const string FolderName = "updates";

    /// <summary>
    /// A hard ceiling for the setup asset. The current installer is about 3 MB;
    /// a feed that advertises a larger file is malformed or hostile, and the
    /// updater must not stream it to disk.
    /// </summary>
    public const long MaxSetupBytes = 100L * 1024 * 1024;

    private const long MaxChecksumsBytes = 64 * 1024;
    private const int BufferSize = 81_920;

    private static readonly HttpClient Client = CreateClient();

    /// <summary>
    /// Downloads <paramref name="release"/> into
    /// <c>&lt;targetRoot&gt;\&lt;tag&gt;\&lt;setup name&gt;</c> and returns the
    /// verified path. An already downloaded file with the right digest is
    /// reused, so a retry or a restart does not transfer it again.
    /// </summary>
    /// <param name="release">A release with both a setup and a checksums asset.</param>
    /// <param name="targetRoot">The updates root, normally <see cref="AppPaths.UpdatesDirectory"/>.</param>
    /// <param name="progress">Receives 0..1 as the setup streams.</param>
    /// <param name="ct">Cancels the transfer.</param>
    /// <exception cref="InvalidOperationException">The release lacks an installable asset.</exception>
    /// <exception cref="InvalidDataException">A digest, size, or checksum file check failed.</exception>
    /// <exception cref="HttpRequestException">The asset host refused or dropped the transfer.</exception>
    public static async Task<DownloadedUpdate> DownloadAsync(
        UpdateRelease release,
        string targetRoot,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetRoot);

        if (release.Setup is null || release.Checksums is null)
        {
            throw new InvalidOperationException(
                "The release does not publish both a setup and SHA256SUMS.txt.");
        }

        var setupName = release.Setup.Name;
        if (string.IsNullOrWhiteSpace(setupName)
            || setupName != Path.GetFileName(setupName)
            || setupName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new InvalidDataException("The release setup asset has an unsafe filename.");
        }

        var expected = await FetchChecksumAsync(release, ct).ConfigureAwait(false);
        var directory = Path.Combine(targetRoot, SafeFolderName(release.Tag));
        Directory.CreateDirectory(directory);

        var destination = Path.Combine(directory, setupName);
        if (File.Exists(destination)
            && await MatchesAsync(destination, expected, ct).ConfigureAwait(false))
        {
            progress?.Report(1);
            return new DownloadedUpdate(destination, expected, release.DisplayVersion);
        }

        var part = destination + ".part";
        TryDelete(part);

        try
        {
            using var response = await Client.GetAsync(
                release.Setup.Url,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength ?? release.Setup.Size;
            if (total > MaxSetupBytes)
            {
                throw new InvalidDataException(
                    $"The setup asset is {total} bytes, above the {MaxSetupBytes} byte limit.");
            }

            if (release.Setup.Size > 0 && total > 0 && total != release.Setup.Size)
            {
                throw new InvalidDataException(
                    $"The setup asset size changed: feed {release.Setup.Size}, response {total}.");
            }

            using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var output = new FileStream(
                part,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                BufferSize,
                useAsync: true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            var buffer = new byte[BufferSize];
            long received = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
                received += read;
                if (received > MaxSetupBytes)
                {
                    throw new InvalidDataException("The setup asset exceeded the size limit.");
                }

                if (total > 0)
                {
                    progress?.Report(Math.Min(1d, (double)received / total));
                }
            }

            await output.FlushAsync(ct).ConfigureAwait(false);
            output.Close();

            if (total > 0 && received != total)
            {
                throw new InvalidDataException(
                    $"The setup asset was truncated: expected {total} bytes, received {received}.");
            }

            var actual = Convert.ToHexString(hash.GetHashAndReset());
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    "The downloaded setup did not match its published SHA256.");
            }

            File.Move(part, destination, overwrite: true);
            progress?.Report(1);
            return new DownloadedUpdate(destination, expected, release.DisplayVersion);
        }
        catch
        {
            TryDelete(part);
            throw;
        }
    }

    private static async Task<string> FetchChecksumAsync(UpdateRelease release, CancellationToken ct)
    {
        using var response = await Client.GetAsync(
            release.Checksums!.Url,
            HttpCompletionOption.ResponseHeadersRead,
            ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength > MaxChecksumsBytes)
        {
            throw new InvalidDataException("SHA256SUMS.txt is larger than the allowed size.");
        }

        using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[8_192];
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + read > MaxChecksumsBytes)
            {
                throw new InvalidDataException("SHA256SUMS.txt is larger than the allowed size.");
            }

            memory.Write(buffer, 0, read);
        }

        var text = Encoding.UTF8.GetString(memory.ToArray());
        return UpdateChecker.ParseChecksums(text, release.Setup!.Name)
            ?? throw new InvalidDataException(
                "SHA256SUMS.txt does not list the setup asset.");
    }

    private static async Task<bool> MatchesAsync(string path, string expected, CancellationToken ct)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                BufferSize,
                useAsync: true);
            var actual = Convert.ToHexString(
                await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            return actual.Equals(expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string SafeFolderName(string tag)
    {
        var safe = new StringBuilder(tag.Length);
        foreach (var c in tag)
        {
            safe.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_');
        }

        return safe.Length == 0 ? "release" : safe.ToString();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // A leftover part file is harmless; the next attempt overwrites it.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as above: the transfer itself already failed.
        }
    }

    private static HttpClient CreateClient()
    {
        // The setup is small, but a slow connection still needs room. The
        // timeout bounds a hung socket without pretending every download is
        // instantaneous.
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SvuSessionsLauncher/" + UpdateChecker.CurrentVersion);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/octet-stream");
        return client;
    }
}
