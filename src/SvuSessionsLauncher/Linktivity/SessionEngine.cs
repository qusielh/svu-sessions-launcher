using System.Globalization;
using System.IO;
using System.Text;
using SvuSessionsLauncher.Services;

namespace SvuSessionsLauncher.Linktivity;

/// <summary>
/// A member's voice state, matching the vendor peer icons: no voice capability,
/// voice available but idle, or the member actively speaking. There is no wire
/// flag for "microphone is currently open"; see <see cref="SessionPeer"/>.
/// </summary>
public enum MicStatus
{
    Off = 0,
    Available = 1,
    Talking = 2
}

public sealed class SessionPeer
{
    public string Connection { get; set; } = "";
    public string Session { get; set; } = "";
    public string User { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string RoomKey { get; set; } = "";
    public string Company { get; set; } = "";
    public string Status { get; set; } = "";
    public string Role { get; set; } = "";
    public string Color { get; set; } = "";
    public string Icon { get; set; } = "";
    public string JoinTime { get; set; } = "";
    public string ScreenWidth { get; set; } = "";
    public string ScreenHeight { get; set; } = "";
    public string OsName { get; set; } = "";
    public string OsVersion { get; set; } = "";
    public string OsArch { get; set; } = "";
    public string[] Fields { get; set; } = Array.Empty<string>();

    // The vendor peer voice icon has exactly three states
    // (PeersApplet.stateChanged case 2/30:
    //   m_image[2][talk ? 2 : (controls[2] ? 1 : 0)]).
    //
    // controls[2] is seeded at roster load from "the local client has the voice
    // applet" AND roster field 49 position 2 != '0'
    // (PeerData.init: controls[i] = ctrlEnabled[i] && field49[i] != '0').
    // Field 49 is a capability bitmap, not a live microphone flag: every peer in
    // the 2026-10-18 capture advertises '11111111111111111'. The server's
    // 2001/2002/3009/3010 control frames never write controls[2] for a remote
    // peer, so the idle icon means "voice available", never "microphone open".
    //
    // Talking is the only live state. It is derived locally from inbound voice
    // frames and lasts 2222 ms after the last frame (PeersApplet.VOICE_ICON +
    // 2222, the same window ControlApplet uses).
    public bool VoiceCapable { get; set; }

    // Server voice-control lifecycle for this peer's route: 2001 index 2 starts
    // the voice applet, 2002 index 2 stops it. Recorded because it is the only
    // server-side signal about a peer's voice channel; it deliberately does NOT
    // repaint the idle icon, because the vendor never maps it to controls[2].
    public bool VoiceOpen { get; set; }

    public bool VoiceTalking { get; set; }

    public MicStatus Mic => VoiceTalking ? MicStatus.Talking : (VoiceCapable ? MicStatus.Available : MicStatus.Off);

    public static SessionPeer FromFields(string[] fields)
    {
        string At(int index) => index < fields.Length ? fields[index] : "";

        // The roster's human-readable display name is field 25 (the vendor's
        // PeersApplet does "listItem.name = stringArray[25]"); field 2 is not
        // the name. Fall back to field 2 only if the name slot is empty.
        string name = At(25);
        if (string.IsNullOrEmpty(name))
        {
            name = At(2);
        }

        // Field 49 is the capability bitmap (PeerData.init). Character 2 is the
        // voice capability the vendor maps to controls[2]; it is static, so it
        // seeds the idle "audio available" icon, not a live mic state.
        string capabilities = At(49);
        bool voiceCapable = capabilities.Length > 2 && capabilities[2] != '0';

        return new SessionPeer
        {
            Connection = At(0),
            Session = At(1),
            User = name,
            ClientId = ClientIdOf(At(0)),
            RoomKey = At(5),
            Company = At(21),
            Status = At(24),
            Role = At(33),
            Color = At(34),
            Icon = At(35),
            JoinTime = At(37),
            ScreenWidth = At(40),
            ScreenHeight = At(41),
            OsName = At(45),
            OsVersion = At(46),
            OsArch = At(47),
            VoiceCapable = voiceCapable,
            Fields = fields
        };
    }

    public static string ClientIdOf(string connection)
    {
        int first = connection.IndexOf(':');
        int second = first >= 0 ? connection.IndexOf(':', first + 1) : -1;
        return first >= 0 && second > first ? connection.Substring(first + 1, second - first - 1) : "";
    }
}

public sealed class SessionChat
{
    public string Timestamp { get; set; } = "";
    public string User { get; set; } = "";
    public string Connection { get; set; } = "";
    public string Text { get; set; } = "";

    // True when this line came from the join-time history push rather than the
    // live relay. Used to decide whether our own line is a fresh server echo of
    // something we already showed locally (drop) or genuine history (show).
    public bool FromArchive { get; set; }

}

public sealed class SessionEngine : IDisposable
{
    public const string ClientType = "WebDemo";

    public event Action<SessionPeer>? SelfJoined;
    public event Action<SessionPeer>? PeerAdded;
    public event Action<SessionPeer>? PeerUpdated;
    public event Action<SessionPeer>? PeerRemoved;
    public event Action<SessionChat>? ChatReceived;

    /// <summary>
    /// Raised once after the join-time chat archive has been parsed. The
    /// adapter uses it to post the buffered history as batched web messages
    /// instead of one dispatcher round-trip per line.
    /// </summary>
    public event Action? ChatArchiveCompleted;

    public event Action<byte[]>? ViewportReceived;

    /// <summary>
    /// Raised when the host stops a selected-peer share with a <c>0/3011</c>
    /// command. The share stream's own stop frame remains the normal path; this
    /// covers a host that stops the control before the stream sends one.
    /// </summary>
    public event Action? ViewerStopRequested;
    /// <summary>
    /// Raised for a validated voice frame. The second argument is the sender's roster
    /// connection id; the priority policy uses it to tell the host's stream from other peers.
    /// </summary>
    public event Action<byte[], string>? VoiceFrameReceived;
    public event Action<string>? VoiceEndpointReceived;
    public event Action<string>? Failed;

    /// <summary>
    /// Raised when the transport link itself fails. Unlike <see cref="Failed"/>,
    /// which also carries recoverable operation errors (a bad dispatch frame, a
    /// failed viewport request), this means the session cannot continue on the
    /// current socket and the adapter must surface an exit so the retry wrapper
    /// can rejoin.
    /// </summary>
    public event Action<string>? ConnectionLost;

    private readonly object _gate = new();
    private readonly Dictionary<string, SessionPeer> _byConnection = new();
    private readonly Dictionary<string, SessionPeer> _byUser = new(StringComparer.OrdinalIgnoreCase);
    private LinkConnection? _connection;

    // Silent voice channel. The server treats the media session as live once the
    // voice applet has an open channel. We send only the announce frame (tag
    // 0x03), which opens the channel without microphone audio. Never send audio
    // frames (tag 0x01): ControlApplet treats buffer[0] < 2 as speech and makes
    // the vendor peers flash our mic icon for 2222 ms.
    private bool _voiceChannelOpened;
    private string _voiceNode = "";
    private bool _voicePending;
    private bool _viewerStarted;

    // Who is speaking. The vendor derives this locally from the inbound voice
    // channel rather than from a server push: each voice frame carries the
    // sender's node id, and PeersApplet lights the "mic active" icon for that
    // node for 2222 ms (PeersApplet.java, VOICE_ICON + 2222). We keep the same
    // window: the timestamp map drives a 500 ms sweeper that clears the flag.
    private const long TalkWindowMs = 2222;
    private readonly Dictionary<string, long> _voiceLastAt = new(StringComparer.OrdinalIgnoreCase);
    private System.Threading.Timer? _talkSweeper;

    // The server closes a socket that sends no application traffic after about
    // 98 seconds: the live log shows EndOfStreamException at 98 s of idle, then
    // again after every rejoin. The vendor client sends HEART_BEAT (6/4002) at
    // join and keeps sending it; one frame at join does not refresh the idle
    // timer. 30 s leaves three heartbeats inside the observed window and matches
    // the TCP keepalive idle, so a quiet class stays connected without chatter.
    // The interval is a Join parameter so a socket harness can compress it.
    private const int DefaultHeartbeatMs = 30_000;
    private System.Threading.Timer? _heartbeat;

    public SessionPeer? Self { get; private set; }
    public string SessionId { get; private set; } = "";
    public string User { get; private set; } = "";
    public bool IsConnected => _connection != null;
    public int Route => _connection?.Route ?? 0;

    public IReadOnlyList<SessionPeer> Peers
    {
        get { lock (_gate) { return _byConnection.Values.ToList(); } }
    }

    /// <summary>
    /// Resolves the voice-priority role of a frame sender from the current roster.
    /// <paramref name="hostKnown"/> is true when at least one peer carries the vendor host role;
    /// it lets the audio policy fall back to accepting every stream until the roster names a
    /// host. The lookup is a dictionary walk rather than <see cref="Peers"/> so the per-frame
    /// path does not allocate a list copy.
    /// </summary>
    public (bool IsHost, bool HostKnown) ResolveVoiceRole(string connection)
    {
        bool isHost = false;
        bool hostKnown = false;
        lock (_gate)
        {
            foreach (SessionPeer peer in _byConnection.Values)
            {
                bool peerIsHost = string.Equals(peer.Role?.Trim(), "Host", StringComparison.OrdinalIgnoreCase);
                if (peerIsHost)
                {
                    hostKnown = true;
                }

                if (string.Equals(peer.Connection, connection, StringComparison.OrdinalIgnoreCase))
                {
                    isHost = peerIsHost;
                }
            }
        }

        return (isHost, hostKnown);
    }

    public bool Join(string host, int port, string sessionId, string user,
        int width, int height, bool asHost, int timeoutMs = 20000, int heartbeatMs = DefaultHeartbeatMs,
        string? tapTarget = null)
    {
        SessionId = sessionId;
        User = user;

        LinkConnection connection;
        try
        {
            connection = new LinkConnection(host, port, 8192, sessionId, tapTarget);
        }
        catch (Exception exception)
        {
            Failed?.Invoke("connect failed: " + exception.Message);
            return false;
        }

        connection.MessageReceived += OnMessage;
        connection.Failed += OnConnectionFailed;
        _connection = connection;
        _viewerStarted = false;
        _voiceChannelOpened = false;
        _voiceNode = "";
        _voicePending = false;

        if (connection.WaitForRoute(timeoutMs) == 0)
        {
            Failed?.Invoke("route negotiation timed out");
            return false;
        }

        // The vendor client sends a heart beat (control=6, request=4002, empty
        // body) immediately after route negotiation and before GROUP_JOIN. The
        // old engine capture (session_20261020_163653) shows it as the first
        // client message; sending it keeps the connection "live" so the server
        // routes applet activation (the control=8 CHAIN) to us.
        try
        {
            connection.Send(Messages.MarshallHeartBeatRequest());
        }
        catch
        {
            // Best-effort: the join below fails cleanly if the link is down.
        }

        // digitalCertificate=true: the vendor's PrivilegeManager.digitalCertificate()
        // reports true for any normal client (it only checks that the JVM can read
        // "user.name"), so real clients advertise certificate=Enable and the full
        // capability set (CAPS_CERT). Advertising the reduced CAPS_NO_CERT told the
        // server we could not receive viewport/screen-share or control frames, so it
        // withheld them (no viewer) -- match the vendor and send the full set.
        Message join = Messages.MarshallJoinGroupRequest(sessionId, ClientType, user, asHost, width, height, false, true);
        try
        {
            connection.Send(join);
        }
        catch (Exception exception)
        {
            Failed?.Invoke("join send failed: " + exception.Message);
            return false;
        }

        // Port of what the vendor client does immediately after a successful
        // join: ChatApplet issues INIT_CONTROL (ConnectionApplet 108 ->
        // marshallInitControlRequest -> control=6, request=4011, [index][0])
        // for index 1 (Statics.CONTROLS[1] == "ChatApplet",
        // ChatApplet.java:951). This is the ONLY applet that sends
        // INIT_CONTROL at join; it is what makes the server start the chat
        // control and push the history/archive frame (control=1, request=1).
        // The Viewer/Viewport applets never send INIT_CONTROL -- they only
        // register control 3/4 listeners, so we must NOT init 3/4 here.
        SendControlInit(connection, Messages.ControlIndexChat);

        // The vendor client tells the server its applets finished preloading by
        // sending marshallNodeUpdate(null, false) -- Message(6, 3001, [u16 0]) --
        // from PeersStubApplet.runPreload() ("preload done!" ->
        // ClassRegistry.doCommand("ConnectionManager", 138) ->
        // ConnectionApplet case 138). The server withholds the control=8 CHAIN
        // (applet activation for Voice/Viewer) until it sees this frame, so
        // without it no viewer is ever started (compare our session 2179961,
        // which got no CHAIN, with the old-engine capture of the same session).
        SendNodeUpdate(connection);

        // Register the loaded ConnectionPoint applet (Statics.CONTROLS[6]) the
        // way the vendor does: Message(6, 4022, [u16 6][u32 0][u16 1]"ConnectionPoint").
        SendFileSystemRegister(connection, 6, "ConnectionPoint");

        // Keep the room alive. The server drops a client that goes quiet for
        // about 98 s even when TCP keepalive is healthy, because the idle timer
        // is application-level. The timer starts after the join burst so it
        // cannot interleave with route negotiation, and Dispose stops it.
        _heartbeat?.Dispose();
        _heartbeat = new System.Threading.Timer(
            SendHeartbeat,
            null,
            heartbeatMs,
            heartbeatMs);

        // The viewer and voice applets are NOT started by the client at join.
        // The server decides which applets to run and tells the client with a
        // CHAIN of control=8 (Supervisor) request=2001 (CONTROL_START) frames,
        // each carrying [u16 index][u16 0]. Capture session_20261018_223722.cap
        // shows the server sending "start 2 (VoiceApplet)" and "start 3
        // (ViewerApplet)" immediately after the chat archive; the client then
        // replies with its own control=6 request=2001 [index]. Dispatch() handles
        // that StartControl command below. Starting anything here (as the code
        // previously did) activates applets the server never asked for.
        return true;
    }

    /// <summary>
    /// Sends the vendor's HEART_BEAT frame (control 6, request 4002) on the
    /// steady-state interval. The receive thread owns failure reporting; a
    /// heartbeat that cannot be written is simply skipped so it can never take
    /// down the process or mask the real <see cref="ConnectionLost"/> signal.
    /// </summary>
    private void SendHeartbeat(object? state)
    {
        LinkConnection? connection = _connection;
        if (connection == null)
        {
            return;
        }

        try
        {
            connection.Send(Messages.MarshallHeartBeatRequest());
        }
        catch
        {
            // The socket is already gone; OnConnectionFailed will surface it.
        }
    }

    // Applet activation requested by the server (control=8 request=2001). The
    // index selects Statics.CONTROLS: 2 = VoiceApplet, 3 = ViewerApplet. The
    // client answers with its own CONTROL_START (control=6 request=2001) and
    // enables the matching local behaviour. Voice is opened WITHOUT touching the
    // microphone; the mic is never muted or unmuted by the engine.
    private void StartServerControl(LinkConnection connection, int index)
    {
        if (index == Messages.ControlIndexViewer)
        {
            StartViewer();
        }
        else if (index == Messages.ControlIndexVoice)
        {
            // VoiceApplet: the vendor DOES answer index 2 with its own
            // control=6 request=2001 (body [02 00 00 00]) and then opens the media
            // channel. We never produce microphone audio; the announce alone
            // opens the channel (the vendor trace session_20261018_223722 starts
            // with one announce, followed by audio frames that we omit).
            Log.Write($"voice control start index=2 channelOpen={_voiceChannelOpened} pending={_voicePending}");
            SendControlStart(connection, index);
            OpenVoiceChannel(connection);
        }
        else
        {
            // Any other index: mirror the vendor's generic CONTROL_START ack.
            SendControlStart(connection, index);
        }
    }

    // ViewerApplet reply is ONLY the bare control=3 request=0 [03]
    // (UPDATE_REQUEST). Verified against a working vendor trace: after the
    // server's 8/2001 index=3 the vendor's ViewerApplet.doCommand sends
    // just "ctrl=3 req=0 body=03" and the server then streams the viewport
    // CHAIN + pixel frames. The vendor never answers index 3 with its own
    // control=6 request=2001 -- sending that (as we used to) suppresses the
    // stream. De-duplicate: only the first ask pulls the channel. The 0/3011
    // "ViewportApplet"/"Start" command takes the same path.
    private void StartViewer()
    {
        if (_viewerStarted) return;
        _viewerStarted = true;
        RequestViewportFrame();
    }

    // Opens the listen-only voice channel with the vendor's announce frame only.
    // Tag 0x03 is not treated as speech by ControlApplet, so peers keep showing
    // the mic as closed. Audio frames (tag 0x01) would make them flash "mic
    // active" for 2222 ms, so we never send them.
    private void OpenVoiceChannel(LinkConnection connection)
    {
        if (_voiceChannelOpened) return;
        _voiceNode = Self?.Connection ?? "";
        if (string.IsNullOrEmpty(_voiceNode))
        {
            // Self may not be known yet; open once the roster arrives.
            _voicePending = true;
            Log.Write("voice channel pending: self is not in the roster yet");
            return;
        }

        try
        {
            connection.Send(Messages.MarshallVoiceAnnounce(_voiceNode));
            _voiceChannelOpened = true;
            Log.Write("voice channel announce sent");
        }
        catch (Exception exception)
        {
            // Voice is optional; a failed announce must not fail the session.
            Log.Write($"voice channel announce failed: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private void OpenVoiceChannelIfPending()
    {
        if (!_voicePending || _connection == null) return;
        _voicePending = false;
        Log.Write("voice channel pending cleared: self joined, announcing");
        OpenVoiceChannel(_connection);
    }

    private void SendControlStart(LinkConnection connection, int index)
    {
        try
        {
            connection.Send(Messages.MarshallControlStartRequest(index));
        }
        catch
        {
            // A failed control frame must not tear down the session.
        }
    }

    private void SendControlInit(LinkConnection connection, int index)
    {
        try
        {
            connection.Send(Messages.MarshallInitControlRequest(index));
        }
        catch
        {
            // A failed control frame must not tear down the session.
        }
    }

    // "preload done" notification (ConnectionApplet command 138). See Join.
    private void SendNodeUpdate(LinkConnection connection)
    {
        try
        {
            connection.Send(Messages.MarshallNodeUpdateRequest(null));
        }
        catch
        {
            // A failed control frame must not tear down the session.
        }
    }

    // Applet-register frame (control=6, request=4022). See Join.
    private void SendFileSystemRegister(LinkConnection connection, int controlIndex, string appletName)
    {
        try
        {
            connection.Send(Messages.MarshallFileSystemRegisterRequest(controlIndex, appletName));
        }
        catch
        {
            // A failed control frame must not tear down the session.
        }
    }

    // Sends the receiver's one-byte UPDATE_REQUEST (viewport protocol type 3)
    // that pulls the next screen-share frame from the host
    // (ViewportProtocol.bufferUpdateComplete).
    public void RequestViewportFrame()
    {
        LinkConnection? connection = _connection;
        if (connection == null) return;
        try
        {
            connection.Send(new Message(Message.Viewport, Message.Data, new byte[] { ViewportProtocol.UpdateRequest }));
        }
        catch (Exception exception)
        {
            Failed?.Invoke("viewport request failed: " + exception.Message);
        }
    }

    public void SendChat(string text)
    {
        LinkConnection? connection = _connection;
        if (connection == null || string.IsNullOrEmpty(text)) return;

        string stamp = DateTime.Now.ToString("ddd MMM dd HH:mm:ss zzz yyyy", CultureInfo.InvariantCulture);
        string own = Self?.Connection ?? "";
        byte[] body = Messages.MarshallStrings(new[] { stamp, User, own, text });
        Message message = new Message(Message.Chat, Message.Text, body, body.Length, Message.FlagArchive);
        try
        {
            connection.Send(message);
        }
        catch (Exception exception)
        {
            Failed?.Invoke("chat send failed: " + exception.Message);
        }
    }

    private void OnConnectionFailed(LinkConnection connection, string reason)
    {
        // Keep the diagnostic stream and the fatal-link signal separate: a chat
        // or viewport request can fail without ending the room, but a transport
        // failure means this socket is finished.
        Failed?.Invoke(reason);
        ConnectionLost?.Invoke(reason);
    }
    private void OnMessage(LinkConnection connection, Message message)
    {
        try
        {
            Dispatch(message);
        }
        catch (Exception exception)
        {
            Failed?.Invoke("dispatch failed: " + exception.Message);
        }
    }

    private void Dispatch(Message message)
    {
        int control = message.GetControl();
        int request = message.GetRequest();

        if (control == Message.Chain)
        {
            byte[] nested = message.ReadAll();
            if (nested.Length == 0) return;
            using MemoryStream stream = new MemoryStream(nested, 0, nested.Length, false);
            while (stream.Position + Message.Headersize <= stream.Length)
            {
                Message child = new Message(0, 0, null);
                try { child.ReadFrom(stream); }
                catch { break; }
                Dispatch(child);
            }
            return;
        }

        // Control-response and control-command frames share control 0 with the
        // roster block below. They must be handled first, or the roster block's
        // unconditional return swallows them; the parser fixtures cover both.
        // 0/3010 ACCEPT_CONTROL is [u16 index][u16 accepted]. The vendor loads
        // the control at that index when accepted (ExtensionApplet case 3010 ->
        // AppletManager 109). Index 2 is the voice applet, so record the same
        // lifecycle as 2001/2002/3009; the icon still never follows this frame.
        // Other indices are ignored until a capture shows the viewer form.
        if (control == Messages.ControlManager && request == Messages.RequestAcceptControl)
        {
            int index = message.BufferLength >= 2 ? BufferConversion.BytesToInt(message.Buffer!, 0, 2) : -1;
            int value = message.BufferLength >= 4 ? BufferConversion.BytesToInt(message.Buffer!, 2, 2) : 0;
            NoteVoiceControl(message.GetRoute(), index, value != 0);
            return;
        }

        if (control == Messages.ControlManager && request == Messages.RequestControlCommand)
        {
            // The vendor sends {applet, action, filter, "."} when a host starts
            // or stops a share for selected peers. Without this branch the
            // share starts only if a separate 8/2001 index 3 also arrives.
            string[] fields = SafeStrings(message);
            if (fields.Length >= 2 && string.Equals(fields[0], "ViewportApplet", StringComparison.Ordinal))
            {
                if (string.Equals(fields[1], "Start", StringComparison.OrdinalIgnoreCase))
                {
                    StartViewer();
                }
                else if (string.Equals(fields[1], "Stop", StringComparison.OrdinalIgnoreCase))
                {
                    // The stream's own stop frame remains the normal path; this
                    // covers a host that stops before sending one.
                    _viewerStarted = false;
                    ViewerStopRequested?.Invoke();
                }
                else
                {
                    Log.Write($"viewer command ignored action={fields[1]}");
                }
            }
            return;
        }

        if (control == Message.Manager)
        {
            if (request == 3000 || request == 3001 || request == 3004 || request == 4004)
            {
                string[] fields = SafeStrings(message);
                if (fields.Length < 3) return;

                SessionPeer peer = SessionPeer.FromFields(fields);
                if (request == 4004 || string.Equals(peer.User, User, StringComparison.OrdinalIgnoreCase))
                {
                    Self = peer;
                    SelfJoined?.Invoke(peer);
                    // If the voice applet was acked before we knew our node string,
                    // open the silent channel now.
                    if (!_voiceChannelOpened && _connection != null)
                    {
                        OpenVoiceChannelIfPending();
                    }
                    return;
                }

                if (request == 3004)
                {
                    RemovePeer(peer);
                    return;
                }

                AddOrUpdate(peer, request == 3000);
            }
            return;
        }

        if (control == Message.Chat)
        {
            // request == Init (1) is the chat archive: the server pushes the
            // session's prior chat history on join as a prologue followed by a
            // stream of nested Chat messages (vendor MessageArchive.unmarshallChatArchive).
            if (request == Message.Init)
            {
                DispatchArchive(message);
                return;
            }

            string[] fields = SafeStrings(message);
            if (request == Message.Text || request == Message.Data)
            {
                NoteChatText(fields, false, message.GetRoute());
                EmitChat(fields, false);
            }
            return;
        }

        if (control == Message.Viewport)
        {
            // control=3 carries the screen-share sub-protocol. The decompressed
            // body is a typed command stream consumed by ViewportProtocol; the
            // adapter (LinktivitySessionConnection) owns the decoder and state,
            // so forward the raw decompressed frame.
            byte[] body = message.ReadAll();
            if (body.Length > 0) ViewportReceived?.Invoke(body);
            return;
        }

        if (control == Message.Voice)
        {
            string endpoint = ExtractEndpoint(message);
            if (endpoint.Length > 0)
            {
                // The endpoint can name the relay the server chose. Only its
                // length is recorded: a relay URL may carry a session token.
                Log.Write($"voice endpoint received chars={endpoint.Length}");
                VoiceEndpointReceived?.Invoke(endpoint);
            }
            // Incoming tutor voice: hand the raw frame to the audio layer, which extracts
            // the 256-byte TrueSpeech payload and plays it through the 32-bit helper.
            try
            {
                byte[] frame = message.ReadAll();
                if (frame.Length > 0 && TryReadVoiceSender(frame, out string sender))
                {
                    VoiceFrameReceived?.Invoke(frame, sender);
                    // The frame also names its sender, which is how the vendor lights
                    // the speaker's mic icon (no server push for "talking").
                    MarkTalking(sender);
                }
                else
                {
                    // Malformed frames must never reach the decoder: the helper's
                    // bare-payload fallback would otherwise hand the bytes to the
                    // codec. Record only the length; frame content is never logged.
                    Log.Write($"voice frame dropped len={frame.Length}");
                }
            }
            catch (Exception exception)
            {
                // The frame payload is never logged; only the failure shape.
                Log.Write($"voice frame dispatch failed: {exception.GetType().Name}: {exception.Message}");
            }
            return;
        }

        // Applet start requested by the server: control=8 (Supervisor)
        // request=2001 (CONTROL_START), payload [u16 index][u16 0]. This is how
        // the server tells the client to activate a control (PeersStubApplet
        // applyControlMessage case 2001 -> load the control at that index).
        // Capture 223722 shows "start 2 (voice)" and "start 3 (viewer)".
        if (control == Messages.ControlGroup
            && (request == Messages.RequestControlStart || request == Messages.RequestControlStop))
        {
            int index = message.BufferLength >= 2 ? BufferConversion.BytesToInt(message.Buffer!, 0, 2) : -1;
            NoteVoiceControl(message.GetRoute(), index, request == Messages.RequestControlStart);

            if (request == Messages.RequestControlStart)
            {
                StartServerControl(_connection!, index);
            }
            return;
        }

        // Control-channel handshake. ENABLE_CONTROL (control=8/req=3009) carries
        // [u16 index][u16 on]. ACCEPT_CONTROL (0/3010) and CONTROL_COMMAND
        // (0/3011) share control 0 with the roster block and are handled above.
        if (control == Messages.ControlGroup && request == Messages.RequestEnableControl)
        {
            int index = message.BufferLength >= 2 ? BufferConversion.BytesToInt(message.Buffer!, 0, 2) : -1;
            int value = message.BufferLength >= 4 ? BufferConversion.BytesToInt(message.Buffer!, 2, 2) : 0;
            NoteVoiceControl(message.GetRoute(), index, value != 0);
            // Voice index 2 is the tutor's enable/disable-mic request. This client
            // is listen-only and sends no periodic voice frames, so there is no
            // outbound mic to re-enable; deliberately do not restart voice traffic.
            return;
        }
    }

    private void EmitChat(string[] fields, bool fromArchive)
    {
        string timestamp = At(fields, 0);
#if SVU_TAP
        // Measurement-only timestamp evidence. Field 0 is the sender's Java
        // Date.toString() value. Logging it without the user or text separates
        // a server/archive timestamp from a local conversion defect; a normal
        // Release build has no SVU_TAP and never writes this line.
        string stamp = timestamp.Length > 80 ? timestamp[..80] : timestamp;
        Log.Write($"chat stamp raw=\"{stamp}\" archive={fromArchive}");
#endif
        ChatReceived?.Invoke(new SessionChat
        {
            Timestamp = timestamp,
            User = At(fields, 1),
            Connection = At(fields, 2),
            Text = At(fields, 3),
            FromArchive = fromArchive
        });
    }

    /// <summary>
    /// Writes a counts-only diagnostic when an inbound chat line looks like the
    /// S-01 failure. The message text is never logged: the report distinguishes
    /// literal question marks on the wire from U+FFFD inserted by the UTF-8
    /// decoder, which is the only fact needed to locate the lossy side.
    /// </summary>
    private static void NoteChatText(string[] fields, bool archive, int route)
    {
        if (fields.Length <= 3) return;

        ChatTextDiagnostics.ChatTextReport report = ChatTextDiagnostics.Inspect(fields[3]);
        if (report.Kind == ChatTextDiagnostics.ChatTextKind.Plain) return;

        Log.Write(
            $"chat text {ChatTextDiagnostics.Describe(report)} source={(archive ? "archive" : "live")} route={route}");
    }

    // MessageArchive.unmarshallChatArchive (ChatApplet.java:501). The archive
    // body is a sequence of "[8-byte gap][complete nested Message]" records: the
    // leading 8 bytes are a prologue, and every nested frame (the archive summary
    // control=8/req=5000, then one control=1 record per past chat line) is
    // preceded by another 8-byte gap. The vendor loop reads those 8 bytes, then
    // constructs a Message from the stream; only control==Chat(1) records carry a
    // chat entry, unmarshalled as [timestamp, user, node, text]. Walking the body
    // as directly-concatenated 16-byte frames (no gaps) stops at the first record.
    private void DispatchArchive(Message message)
    {
        byte[] body = message.Buffer ?? Array.Empty<byte>();
        int length = message.BufferLength;
        if (length <= 8) return;

        using MemoryStream stream = new MemoryStream(body, 0, length, false);
        try
        {
            while (stream.Position + 8 + Message.Headersize <= stream.Length)
            {
                stream.Seek(8, SeekOrigin.Current);

                Message child = new Message(0, 0, null);
                try { child.ReadFrom(stream); }
                catch { break; }

                if (child.GetControl() != Message.Chat) continue;
                string[] fields = SafeStrings(child);
                NoteChatText(fields, true, child.GetRoute());
                EmitChat(fields, true);
            }
        }
        finally
        {
            // Always close the archive, even when a malformed child breaks the
            // walk, so the adapter cannot keep a partial history buffered.
            ChatArchiveCompleted?.Invoke();
        }
    }

    private void AddOrUpdate(SessionPeer peer, bool added)
    {
        if (string.IsNullOrEmpty(peer.Connection)) return;

        SessionPeer? existing;
        lock (_gate)
        {
            _byConnection.TryGetValue(peer.Connection, out existing);

            // A roster update replaces the whole peer object, so carry the live
            // states over -- otherwise an unrelated 3001 update would blank the
            // speaker icon mid-sentence or forget the server's voice lifecycle.
            if (existing is { VoiceTalking: true })
            {
                peer.VoiceTalking = true;
            }
            if (existing is { VoiceOpen: true })
            {
                peer.VoiceOpen = true;
            }

            _byConnection[peer.Connection] = peer;
            if (!string.IsNullOrEmpty(peer.User)) _byUser[peer.User] = peer;
        }

        if (added && existing == null) PeerAdded?.Invoke(peer);
        else PeerUpdated?.Invoke(peer);
    }

    /// <summary>
    /// Validates a signed voice frame and reads the sender node id. Layout
    /// (verified against live frames): <c>[u16 count=1][u16 strLen][node][NUL][em]</c>,
    /// where <c>em</c> starts with the <c>10 04</c> magic and carries the fixed
    /// 261-byte body the TrueSpeech decoder expects. The node string is exactly
    /// the peer's roster <c>Connection</c> value. A frame that fails these checks
    /// is not a voice frame, so the caller drops it instead of handing bare bytes
    /// to the decoder (R-07).
    /// </summary>
    private static bool TryReadVoiceSender(byte[] frame, out string sender)
    {
        sender = "";
        if (frame.Length < 8) return false;

        ushort count = (ushort)(frame[0] | (frame[1] << 8));
        int strLen = frame[2] | (frame[3] << 8);
        if (count != 1 || strLen < 6 || strLen + 21 > frame.Length) return false;

        // strLen covers the 4-byte prefix, the node bytes, and the terminating NUL.
        int nodeLength = strLen - 5;
        if (nodeLength <= 0 || frame[strLen - 1] != 0) return false;

        int emAt = strLen;
        if (frame[emAt] != 0x10 || frame[emAt + 1] != 0x04) return false;
        int esize = frame[emAt + 2] | (frame[emAt + 3] << 8) | (frame[emAt + 4] << 16);
        // The player requires the em body to be exactly 261 bytes (esize - 11 == 261).
        if (esize - 11 != 261) return false;
        if (emAt + 16 + 261 > frame.Length) return false;

        sender = Encoding.ASCII.GetString(frame, 4, nodeLength);
        return sender.Length > 0;
    }

    /// <summary>
    /// Records the server's voice-control lifecycle for the node named by a
    /// frame's route (2001 start, 2002 stop, 3009 enable/disable index 2). The
    /// route is the vendor node id (<see cref="SessionPeer.ClientId"/>), not a
    /// display name. This never touches <see cref="SessionPeer.Mic"/>: the
    /// vendor repaints a remote peer only from field 49 capability and its own
    /// 2222 ms talk timer, so treating this as live mic state is what produced
    /// the false "microphone on" rows.
    /// </summary>
    private void NoteVoiceControl(int route, int index, bool open)
    {
        if (index != Messages.ControlIndexVoice || route <= 0) return;

        Log.Write($"voice control route={route} index=2 open={open}");

        string clientId = route.ToString(CultureInfo.InvariantCulture);
        SessionPeer? changed = null;
        lock (_gate)
        {
            SessionPeer? self = Self;
            if (self != null && string.Equals(self.ClientId, clientId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            foreach (SessionPeer peer in _byConnection.Values)
            {
                if (!string.Equals(peer.ClientId, clientId, StringComparison.OrdinalIgnoreCase)) continue;
                if (peer.VoiceOpen == open) return;
                peer.VoiceOpen = open;
                changed = peer;
                break;
            }
        }

        if (changed != null) PeerUpdated?.Invoke(changed);
    }

    /// <summary>
    /// Marks the peer that owns <paramref name="node"/> as speaking and starts the
    /// sweeper that clears the flag once the peer has been silent for
    /// <see cref="TalkWindowMs"/> (the vendor's mic-active icon window).
    /// </summary>
    private void MarkTalking(string node)
    {
        if (string.IsNullOrEmpty(node)) return;

        long now = Environment.TickCount64;
        SessionPeer? peer = null;
        bool flipped;
        lock (_gate)
        {
            _voiceLastAt[node] = now;
            _talkSweeper ??= new System.Threading.Timer(ClearStaleTalk, null, 500, 500);

            if (!_byConnection.TryGetValue(node, out peer)) return;

            // Hearing a member only proves they are speaking right now. It does
            // not turn the idle icon into "microphone on": the vendor clears the
            // green mic after 2222 ms and falls back to the capability icon.
            flipped = !peer.VoiceTalking;
            peer.VoiceTalking = true;
            if (!flipped) return;
        }

        if (flipped) PeerUpdated?.Invoke(peer!);
    }

    private void ClearStaleTalk(object? state)
    {
        long now = Environment.TickCount64;
        List<SessionPeer> done = new List<SessionPeer>();
        lock (_gate)
        {
            foreach (SessionPeer peer in _byConnection.Values)
            {
                if (!peer.VoiceTalking) continue;
                if (!_voiceLastAt.TryGetValue(peer.Connection, out long last) || now - last > TalkWindowMs)
                {
                    peer.VoiceTalking = false;
                    done.Add(peer);
                }
            }

            // Keep the timestamp map from growing across a long session.
            if (_voiceLastAt.Count > 64)
            {
                foreach (string key in _voiceLastAt.Where(pair => now - pair.Value > 60000).Select(pair => pair.Key).ToList())
                {
                    _voiceLastAt.Remove(key);
                }
            }
        }

        foreach (SessionPeer peer in done) PeerUpdated?.Invoke(peer);
    }

    private void RemovePeer(SessionPeer peer)
    {
        SessionPeer? removed = null;
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(peer.Connection) && _byConnection.Remove(peer.Connection, out SessionPeer? byConnection))
            {
                removed = byConnection;
            }
            else if (!string.IsNullOrEmpty(peer.User) && _byUser.Remove(peer.User, out SessionPeer? byUser))
            {
                removed = byUser;
                if (!string.IsNullOrEmpty(removed.Connection)) _byConnection.Remove(removed.Connection);
            }
        }

        if (removed != null) PeerRemoved?.Invoke(removed);
    }

    private static string[] SafeStrings(Message message)
    {
        try { return Messages.UnmarshallStrings(message); }
        catch { return Array.Empty<string>(); }
    }

    private static string At(string[] fields, int index) => index < fields.Length ? fields[index] : "";

    private static string ExtractEndpoint(Message message)
    {
        byte[] body = message.Buffer ?? Array.Empty<byte>();
        int limit = Math.Min(body.Length, 256);
        for (int i = 0; i < limit; i++)
        {
            if (body[i] != (byte)'T') continue;
            if (i + 3 < body.Length && body[i + 1] == (byte)'C' && body[i + 2] == (byte)'P' && body[i + 3] == (byte)':')
            {
                int end = i;
                while (end < body.Length && body[end] != 0) end++;
                return Encoding.ASCII.GetString(body, i, end - i);
            }
        }
        return "";
    }

    public void Dispose()
    {
        System.Threading.Timer? heartbeat = _heartbeat;
        _heartbeat = null;
        heartbeat?.Dispose();

        System.Threading.Timer? talk = _talkSweeper;
        _talkSweeper = null;
        talk?.Dispose();

        LinkConnection? connection = _connection;
        _connection = null;
        if (connection == null) return;

        connection.MessageReceived -= OnMessage;
        connection.Failed -= OnConnectionFailed;
        try { connection.Dispose(); }
        catch { }
    }
}
