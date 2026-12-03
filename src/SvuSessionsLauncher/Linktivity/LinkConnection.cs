using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using SvuSessionsLauncher.Services;

namespace SvuSessionsLauncher.Linktivity;

/// <summary>
/// The vendor's message transport: a TCP socket that negotiates a route with
/// the vendor's fixed preamble, then reads and writes 16-byte-header
/// <see cref="Message"/> frames. The class owns its receive thread and raises
/// <see cref="MessageReceived"/> and <see cref="Failed"/>.
/// </summary>
public sealed class LinkConnection : IDisposable
{
    /// <summary>The server asks the client to reconnect to another address.</summary>
    private const int RouteChange = 65532;

    /// <summary>
    /// Bounds a blocking socket read or write during the handshake and route
    /// negotiation. A server can accept the TCP connection and then stay
    /// silent; without this the join waits for the OS-level timeout while it
    /// looks alive. Once the route is negotiated the receive timeout is lifted:
    /// silence in a live class is normal, and a peer that actually vanished is
    /// detected by TCP keepalive instead.
    /// </summary>
    private const int IoTimeoutMs = 10000;

    // A live session can be quiet for minutes. TCP keepalive is the steady-state
    // liveness check: after 30s of silence the OS probes the peer, and a peer
    // that stops answering is reported as a dead link in about 45s.
    private const int KeepAliveIdleSeconds = 30;
    private const int KeepAliveIntervalSeconds = 5;
    private const int KeepAliveRetryCount = 3;

    public delegate void MessageHandler(LinkConnection connection, Message message);

    public event MessageHandler? MessageReceived;
    public event Action<LinkConnection, string>? Failed;

    private Thread? _thread;
    private volatile bool _running;

    private Socket? _sock;
    private Stream? _input;
    private Stream? _output;

    private string _host = "";
    private int _port;
    private int _bufferSize;
    private int _route;
    private string? _session;

    // Measurement-only socket tap. When a tap target is supplied, the socket is
    // already pointed at the local tap and this is the real host:port the tap
    // must connect to. The preamble is sent only when the current connection is
    // the tap endpoint; after a route change that the tap could not rewrite, the
    // client must not inject it into a real server's handshake.
    private readonly string? _tapTarget;
    private readonly string _tapHost = "";
    private readonly int _tapPort;

    private readonly ManualResetEventSlim _routeEvent = new(false);
    private readonly object _sendLock = new();

    public LinkConnection(
        string host, int port, int bufferSize, string? session = null, string? tapTarget = null)
    {
        _session = session;
        _bufferSize = bufferSize;
        _host = host;
        _port = port;
        _tapTarget = string.IsNullOrWhiteSpace(tapTarget) ? null : tapTarget;
        if (_tapTarget != null)
        {
            _tapHost = host;
            _tapPort = port;
        }
        EstablishConnection(_host, _port);
        _running = true;
        _thread = new Thread(Run) { IsBackground = true, Name = "LinktivityConnection" };
        _thread.Start();
    }

    public int Route => _route;

    public int WaitForRoute(int timeoutMs)
    {
        _routeEvent.Wait(timeoutMs);
        return _route;
    }

    private void EstablishConnection(string host, int port)
    {
        Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.NoDelay = true;
        socket.Connect(host, port);
        if (_tapTarget != null && host == _tapHost && port == _tapPort)
        {
            // One ASCII line before the vendor handshake. The tap consumes it and
            // never forwards it; the session bytes after it stay byte-identical.
            // The wire form is three space-separated tokens ("SVU-TAP host port");
            // _tapTarget stores the real endpoint as host:port for reuse, so split
            // it rather than sending the colon form the tap would reject.
            int split = _tapTarget.LastIndexOf(':');
            string targetHost = split > 0 ? _tapTarget[..split] : _tapTarget;
            string targetPort = split > 0 ? _tapTarget[(split + 1)..] : "";
            byte[] preamble = Encoding.ASCII.GetBytes($"SVU-TAP {targetHost} {targetPort}\n");
            socket.Send(preamble);
            Log.Write($"tap preamble sent target={_tapTarget}");
        }
        else if (_tapTarget != null)
        {
            Log.Write(
                $"tap preamble skipped host={host} port={port} " +
                $"tapHost={_tapHost} tapPort={_tapPort}");
        }
        // A connected socket is not a live server. Bound every synchronous read
        // and write so a silent peer fails the attempt instead of holding the
        // receive thread until the OS gives up.
        socket.ReceiveTimeout = IoTimeoutMs;
        socket.SendTimeout = IoTimeoutMs;
        EnableKeepAlive(socket);
        Stream stream = new NetworkStream(socket, false);
        _sock = socket;
        _output = stream;
        _input = new BufferedStream(stream, _bufferSize);
    }

    /// <summary>
    /// Turns on TCP keepalive and, where the OS supports it, shortens the idle
    /// and probe intervals. The per-socket tuning is best-effort: the plain
    /// keepalive flag still applies on older Windows versions.
    /// </summary>
    private static void EnableKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(
                SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, KeepAliveIdleSeconds);
            socket.SetSocketOption(
                SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, KeepAliveIntervalSeconds);
            socket.SetSocketOption(
                SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, KeepAliveRetryCount);
        }
        catch (Exception)
        {
            // A provider without per-socket keepalive tuning keeps the default
            // OS intervals; liveness is still probed.
        }
    }

    private void Run()
    {
        try
        {
            while (_route == 0 && _running)
            {
                _routeEvent.Reset();
                if (!InitiateHandShake())
                {
                    break;
                }
                Message? message = RecvMessage();
                if (message == null || message.GetRequest() != Message.Route)
                {
                    break;
                }
                _route = message.GetRoute();
                Log.Write($"link route negotiated route={_route}");
                if (_route == RouteChange)
                {
                    if (ChangeRoute(message))
                    {
                        continue;
                    }
                    break;
                }
                MessageReceived?.Invoke(this, message);
            }
            RunReceive();
        }
        catch (Exception exception)
        {
            DispatchError(exception);
        }
        _running = false;
        AbortConnection(true);
        _routeEvent.Set();
    }

    private void RunReceive()
    {
        // Only a negotiated route reaches the steady state. An idle class can
        // legitimately send nothing for minutes; treating that silence as a
        // dead link made the client drop and rejoin every 10s. TCP keepalive
        // (enabled above) now owns peer liveness.
        //
        // A failed or partial handshake keeps the bounded timeout: the socket
        // may still be open and silent, and without the bound the receive
        // thread would wait forever instead of reporting the failed attempt.
        if (_route != 0)
        {
            bool infinite = false;
            try
            {
                _sock?.ReceiveTimeout = Timeout.Infinite;
                infinite = true;
            }
            catch (Exception)
            {
                // The link can be killed between the route and this point; the
                // receive loop below sees the closed stream and unwinds.
            }

            // This line is the proof that the running build has the steady-state
            // infinite timeout. A 10060 after it cannot be the old 10 s window.
            Log.Write($"link receive ready route={_route} timeout={(infinite ? "infinite" : "unchanged")}");
        }

        _routeEvent.Set();
        while (_running)
        {
            Message? message = RecvMessage();
            if (message == null || MessageReceived == null)
            {
                break;
            }
            DispatchMessage(message);
        }
    }

    private void DispatchMessage(Message message)
    {
        if (message.GetControl() == Message.Pending)
        {
            return;
        }
        MessageReceived?.Invoke(this, message);
    }

    private bool InitiateHandShake()
    {
        Message message = new Message(Message.ConnectionPoint, Message.Route, null);
        if (_session != null)
        {
            message.SetInflatedSize(int.Parse(_session));
        }
        return VendorHandshake.SslHello(_output!, _input!, message);
    }

    private bool ChangeRoute(Message message)
    {
        string[] parts = BufferConversion.GetStrings(message.Buffer!, 2, message.GetInt(0, 2));
        _host = parts[0];
        _port = int.Parse(parts[1]);
        Log.Write($"link route changing to {_host}:{_port}");
        try
        {
            // The route-change message ends the old link. Close it before
            // replacing the fields, or every redirect leaks the previous socket
            // and its buffers.
            AbortConnection(false);
            EstablishConnection(_host, _port);
        }
        catch (Exception exception)
        {
            DispatchError(exception);
            return false;
        }
        _route = 0;
        _session = null;
        return true;
    }

    public void Send(Message message) => SendMessage(message, message.GetRequest() != 0);

    private void SendMessage(Message message, bool encrypt)
    {
        lock (_sendLock)
        {
            int attempts = 0;
            while (message.GetRequest() != Message.ControlInternal)
            {
                if (message.GetRoute() == 0)
                {
                    message.SetRoute(_route);
                }
                try
                {
                    message.Write(_output!, encrypt);
                    break;
                }
                catch (Exception exception)
                {
                    if (attempts > 1)
                    {
                        DispatchError(exception);
                        break;
                    }
                    attempts++;
                }
            }
        }
    }

    private Message? RecvMessage()
    {
        try
        {
            Message message = new Message(0, 0, null);
            message.ReadFrom(_input!);
            return message;
        }
        catch (Exception exception)
        {
            DispatchError(exception);
            return null;
        }
    }

    private void AbortConnection(bool linger)
    {
        try
        {
            if (_output != null)
            {
                _output.Flush();
            }
        }
        catch (Exception)
        {
        }
        if (_sock != null)
        {
            if (linger)
            {
                try
                {
                    _sock.LingerState = new LingerOption(true, 0);
                }
                catch (Exception)
                {
                }
            }
            try
            {
                _sock.Close();
            }
            catch (Exception)
            {
            }
        }
        _sock = null;
        _output = null;
        _input = null;
    }

    public void Kill()
    {
        _running = false;
        AbortConnection(false);

        // Unblock a join that is still waiting for route negotiation. A close
        // can land while SessionEngine.Join sits in WaitForRoute; without this
        // it would wait out the full timeout after the link is already gone.
        _routeEvent.Set();
    }

    private void DispatchError(Exception exception)
    {
        Failed?.Invoke(this, "caught:" + exception);
    }

    /// <summary>
    /// Stops the link. The route event is intentionally not disposed: the
    /// receive thread can still call <see cref="ManualResetEventSlim.Set"/> while
    /// it unwinds, and disposing the event there throws on a background thread,
    /// which terminates the process. It allocates no OS handle until it is
    /// waited on, so leaving it to the GC is safe.
    /// </summary>
    public void Dispose() => Kill();
}
