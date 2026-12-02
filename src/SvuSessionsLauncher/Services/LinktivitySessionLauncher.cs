using System.Globalization;
using SvuSessionsLauncher.Models;

namespace SvuSessionsLauncher.Services;

/// <summary>
/// Opens a student session with the in-process Linktivity client. There is no
/// bundled Java engine or vendor UI: the connection is created directly and the
/// retry wrapper keeps the join resilient without relaunching a child process.
/// </summary>
public sealed class LinktivitySessionLauncher : ISessionLauncher
{
    private const int MeetingPort = 443;
    private const int MaxJoinAttempts = 3;

    public Task<ISessionConnection?> LaunchAsync(SessionLaunchRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var host = MeetingHost(request.Session);
        var port = MeetingPort;
        string? tapTarget = null;
#if SVU_TAP
        if (TryGetTapEndpoint(out var tapHost, out var tapPort))
        {
            tapTarget = $"{host}:{port}";
            Log.Write($"Linktivity tap endpoint={tapHost}:{tapPort}");
            host = tapHost;
            port = tapPort;
        }
#endif

        var width = (int)System.Windows.SystemParameters.PrimaryScreenWidth;
        var height = (int)System.Windows.SystemParameters.PrimaryScreenHeight;

        Log.Write($"Linktivity student session: {host}:{port} session={request.LinkId} {width}x{height}");

        var connection = new RetryingSessionConnection(
            () => new LinktivitySessionConnection(
                host,
                port,
                request.LinkId,
                request.Username,
                width,
                height,
                tapTarget),
            MaxJoinAttempts);

        return Task.FromResult<ISessionConnection?>(connection);
    }

#if SVU_TAP
    /// <summary>
    /// Reads the measurement endpoint from <c>SVU_TAP</c>. This method exists
    /// only in a build compiled with <c>-p:SvuTap=true</c>; a shipped Release
    /// build never reads the variable. The host must be the IPv4 loopback
    /// address the tap rewrites route changes to, so the preamble guard in
    /// <see cref="SvuSessionsLauncher.Linktivity.LinkConnection"/> stays exact.
    /// </summary>
    private static bool TryGetTapEndpoint(out string host, out int port)
    {
        host = "";
        port = 0;
        string? value = Environment.GetEnvironmentVariable("SVU_TAP")?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        int split = value.LastIndexOf(':');
        if (split <= 0
            || split == value.Length - 1
            || !int.TryParse(
                value[(split + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port)
            || port is < 1 or > 65535)
        {
            Log.Write($"tap disabled: SVU_TAP is not host:port chars={value.Length}");
            return false;
        }

        host = value[..split];
        if (host != "127.0.0.1")
        {
            Log.Write($"tap disabled: SVU_TAP host must be 127.0.0.1 chars={value.Length}");
            host = "";
            port = 0;
            return false;
        }
        return true;
    }
#endif

    /// <summary>
    /// The meeting server for a session. Prefer the host advertised in the
    /// student URL (for example <c>class8.svuonline.org</c>); otherwise derive
    /// it from the zero-based <see cref="SessionInfo.ServerNumber"/>.
    /// </summary>
    private static string MeetingHost(SessionInfo session)
    {
        if (!string.IsNullOrWhiteSpace(session.StudentUrl) &&
            Uri.TryCreate(session.StudentUrl, UriKind.Absolute, out var uri) &&
            uri.Host.StartsWith("class", StringComparison.OrdinalIgnoreCase))
        {
            return uri.Host;
        }

        return $"class{session.ServerNumber + 1}.svuonline.org";
    }
}
