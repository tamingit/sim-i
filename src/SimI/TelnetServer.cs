// Sim i, a development and test emulator for IBM i code (TN5250E host). It negotiates, answers with a Startup Response Record,
// signs on automatically with the user and password the client sends (RFC 4777: plain, DES or SHA-1),
// shows a sign-on screen (checking the system's Users), a Change Password screen for an expired
// password, and a main menu, and records what the client sends. Placeholder text only. It never
// logs or exposes a nondisplay field's contents.

using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using static SimI.Stream5250;

namespace SimI;

/// <summary>One field the client sent with a read reply. Nondisplay fields come back as asterisks.</summary>
public sealed record ReceivedField(int Row, int Column, string Text)
{
    /// <summary>The bytes as sent: a selection field's are a choice number or a byte per choice, not text. Empty for a nondisplay field.</summary>
    public byte[] Bytes { get; init; } = [];
}

/// <summary>One 5250 data record from the client: AID, cursor (1-based) and the modified fields.</summary>
public sealed record ReceivedInput(int Aid, int CursorRow, int CursorColumn, IReadOnlyList<ReceivedField> Fields)
{
    /// <summary>The text of the field at this position, or null when it was not sent.</summary>
    public string? FieldAt(int row, int column) => Fields.FirstOrDefault(f => f.Row == row && f.Column == column)?.Text;

    /// <summary>The bytes of the field at this position, or null when it was not sent.</summary>
    public byte[]? BytesAt(int row, int column) => Fields.FirstOrDefault(f => f.Row == row && f.Column == column)?.Bytes;
}

public sealed class TelnetServer : IAsyncDisposable
{
    private enum Screen
    {
        SignOn,

        /// <summary>After a sign-on with an expired password: current, new and verify password.</summary>
        ChangePassword,

        Main,

        /// <summary>A 27 x 132 screen (CLEAR UNIT ALTERNATE), from option 132 on the main menu.</summary>
        Wide,

        /// <summary>A list of placeholder items, three pages of five, from option 4 on the main menu.</summary>
        List1,
        List2,
        List3,

        /// <summary>A source screen: the member list, the editor or a member's diagnostics (see Panels.cs).</summary>
        Panel,

        /// <summary>A program is running: its screens are the display file's, or DSPLY's messages.</summary>
        Program,
    }

    private readonly TcpListener _listener;
    private readonly TcpListener? _tlsListener;
    private readonly TlsOptions? _tls;
    private readonly Users _users;
    private readonly Machine _machine;
    private readonly Action<string>? _log;
    private readonly bool _trace;
    private readonly object _gate = new();
    private readonly HashSet<string> _devices = [];
    private readonly List<ReceivedInput> _inputs = [];
    private readonly List<Task> _tasks = [];
    private readonly HashSet<TcpClient> _clients = [];
    private readonly HashSet<Terminal> _terminals = [];
    private readonly CancellationTokenSource _stop = new();
    private Task[] _acceptLoops = [];
    private int _connections;
    private int _open;
    private int _nextId;

    private TelnetServer(TcpListener listener, TcpListener? tlsListener, TlsOptions? tls, Users users, Action<string>? log, bool trace, Machine machine)
    {
        _users = users;
        _machine = machine;
        _listener = listener;
        _tlsListener = tlsListener;
        _tls = tls;
        _log = log;
        _trace = trace;
    }

    /// <summary>
    /// Listens on the loopback interface, or on <paramref name="address"/> (the demo container
    /// listens on every interface). Port 0 picks a free port (see <see cref="Port"/>). With
    /// <paramref name="trace"/>, each Telnet negotiation step is logged, and each record's length
    /// (never its contents, which may hold a password). With <paramref name="tls"/>, it also
    /// listens for Telnet over TLS (an IBM i uses port 992), with the same sessions and devices.
    /// The sign-on screen checks <paramref name="users"/>; pass the host servers' to share them
    /// (the default is <see cref="Users.Defaults"/>). Source members, programs and tables are in
    /// <paramref name="machine"/>; the default is one of its own, in memory.
    /// </summary>
    public static Task<TelnetServer> StartAsync(
        int port = 0, Action<string>? log = null, IPAddress? address = null, bool trace = false, TlsOptions? tls = null,
        Users? users = null, Machine? machine = null)
    {
        var listener = new TcpListener(address ?? IPAddress.Loopback, port);
        var tlsListener = tls is null ? null : new TcpListener(address ?? IPAddress.Loopback, tls.Port);
        listener.Start();
        try
        {
            tlsListener?.Start();
        }
        catch
        {
            listener.Stop();
            throw;
        }
        var host = new TelnetServer(listener, tlsListener, tls, users ?? Users.Defaults(), log, trace, machine ?? Machine.Open());
        host._acceptLoops = tlsListener is null
            ? [host.AcceptLoopAsync(listener, tls: false)]
            : [host.AcceptLoopAsync(listener, tls: false), host.AcceptLoopAsync(tlsListener, tls: true)];
        return Task.FromResult(host);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>The TLS port, when it listens for TLS.</summary>
    public int? TlsPort => (_tlsListener?.LocalEndpoint as IPEndPoint)?.Port;

    /// <summary>The user profiles the sign-on screen checks.</summary>
    public Users Users => _users;

    /// <summary>
    /// Makes each connection's server seed for automatic sign-on (IBMRSEED). Random unless a test fixes it.
    /// It goes unescaped in the name the server asks for, so no byte is VAR, VALUE, ESC or USERVAR (0 to 3).
    /// </summary>
    internal Func<byte[]> ServerSeeds { get; set; } = NewServerSeed;

    private static byte[] NewServerSeed()
    {
        var seed = System.Security.Cryptography.RandomNumberGenerator.GetBytes(8);
        for (var i = 0; i < seed.Length; i++)
        {
            while (seed[i] <= 3) seed[i] = System.Security.Cryptography.RandomNumberGenerator.GetBytes(1)[0];
        }
        return seed;
    }

    /// <summary>The source members, programs and tables its sessions work on.</summary>
    public Machine Machine => _machine;

    /// <summary>Connections accepted so far.</summary>
    public int Connections => Volatile.Read(ref _connections);

    /// <summary>Connections open now.</summary>
    public int Open => Volatile.Read(ref _open);

    /// <summary>Every client data record received so far (a copy).</summary>
    public IReadOnlyList<ReceivedInput> Inputs
    {
        get
        {
            lock (_gate) return _inputs.ToList();
        }
    }

    /// <summary>Waits until at least <paramref name="n"/> connections have been accepted.</summary>
    public async Task WaitForConnectionsAsync(int n, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (Connections < n)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"only {Connections} of {n} connections");
            await Task.Delay(10);
        }
    }

    /// <summary>Drops every connection from the host side, as if the host closed.</summary>
    public async Task CloseAllAsync()
    {
        TcpClient[] clients;
        lock (_gate) clients = [.. _clients];
        foreach (var client in clients) Close(client);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (Open > 0 && DateTime.UtcNow < deadline) await Task.Delay(10);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        _tlsListener?.Stop();
        await CloseAllAsync();
        try
        {
            await Task.WhenAll(_acceptLoops);
        }
        catch (Exception e) when (e is ObjectDisposedException or SocketException or OperationCanceledException)
        {
        }
        Task[] tasks;
        lock (_gate) tasks = [.. _tasks];
        await Task.WhenAll(tasks);
        _stop.Dispose();
    }

    private static void Close(TcpClient client)
    {
        try
        {
            client.Close();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void Log(string line) => _log?.Invoke(line);

    // ---- programs run in a user's session for the debugger ----

    /// <summary>A session as others see it: whose it is while it waits at the main menu's command line (null otherwise), and what they ask of it.</summary>
    private sealed class Terminal
    {
        public volatile string? IdleUser;
        public long IdleSince;
        public readonly Channel<SessionRequest> Requests = Channel.CreateUnbounded<SessionRequest>();
    }

    /// <summary>A command for a session to run. The session claims it, or the one who asked gives up on it: whichever comes first.</summary>
    private sealed class SessionRequest(string command, Action<JobState> claimed)
    {
        private int _state;

        public string Command => command;

        public TaskCompletionSource<SessionRun> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The session takes it: the one who asked learns the session's job before the command starts.</summary>
        public bool Claim(JobState job)
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return false;
            claimed(job);
            return true;
        }

        public bool Abandon() => Interlocked.CompareExchange(ref _state, 2, 0) == 0;
    }

    /// <summary>A program run in a user's 5250 session: the session's device, how the program ended, and a way to end it.</summary>
    internal sealed class SessionRun(string device)
    {
        private readonly TaskCompletionSource<(bool Ok, string? Message)> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Device => device;

        public Task<(bool Ok, string? Message)> Ended => _ended.Task;

        internal InteractiveJob? Job { get; set; }

        public void Cancel() => Job?.Cancel();

        internal void Finish(bool ok, string? message) => _ended.TrySetResult((ok, message));
    }

    /// <summary>
    /// Runs <paramref name="command"/> in a 5250 session of <paramref name="user"/>'s that waits at the main menu's command line (the
    /// one that came back to it last), as though it were typed there: the program's screens show in that session. Waits up to
    /// <paramref name="wait"/> for such a session; null when none took it. <paramref name="claimed"/> is given the session's job
    /// before the command starts, so the debugger knows the job when the program's first statement runs.
    /// </summary>
    internal async Task<SessionRun?> RunInSessionAsync(string user, string command, Action<JobState> claimed, TimeSpan wait, CancellationToken cancel)
    {
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            Terminal? terminal;
            lock (_gate)
            {
                terminal = _terminals.Where(t => string.Equals(t.IdleUser, user, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(t => Volatile.Read(ref t.IdleSince)).FirstOrDefault();
            }
            if (terminal is not null)
            {
                var request = new SessionRequest(command, claimed);
                terminal.Requests.Writer.TryWrite(request);
                try
                {
                    return await request.Started.Task.WaitAsync(TimeSpan.FromSeconds(2), cancel);
                }
                catch (Exception e) when (e is TimeoutException or OperationCanceledException)
                {
                    // Claimed as the wait ran out: it's starting.
                    if (!request.Abandon()) return await request.Started.Task;
                    cancel.ThrowIfCancellationRequested();
                }
            }
            if (DateTime.UtcNow >= deadline) return null;
            await Task.Delay(250, cancel);
        }
    }

    private void Trace(int id, string line)
    {
        if (_trace) Log($"#{id} {line}");
    }

    private async Task AcceptLoopAsync(TcpListener listener, bool tls)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception e) when (e is ObjectDisposedException or SocketException or OperationCanceledException)
            {
                return;
            }
            var id = Interlocked.Increment(ref _nextId);
            Interlocked.Increment(ref _connections);
            Interlocked.Increment(ref _open);
            lock (_gate)
            {
                _clients.Add(client);
                _tasks.Add(Task.Run(() => RunConnectionAsync(client, id, tls)));
            }
        }
    }

    // ---- one connection ----

    private async Task RunConnectionAsync(TcpClient client, int id, bool tls)
    {
        // The device name it holds, released however the session ends, a dropped connection included.
        var device = new StrongBox<string?>();
        try
        {
            Log($"#{id} connected{(tls ? " (TLS)" : "")}");
            if (!tls)
            {
                await ServeAsync(client.GetStream(), id, device);
                return;
            }
            await using var secure = await Tls.AcceptAsync(client.GetStream(), _tls!.Certificate, $"#{id}", Log, _stop.Token);
            if (secure is not null) await ServeAsync(secure, id, device);
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
        finally
        {
            if (device.Value is { } held)
            {
                lock (_gate) _devices.Remove(held);
            }
            lock (_gate) _clients.Remove(client);
            Close(client);
            Interlocked.Decrement(ref _open);
            Log($"#{id} closed");
        }
    }

    /// <summary>
    /// Runs one session, keeping the device name it takes in <paramref name="held"/>. Returns that name, if any.
    /// It negotiates as an IBM i does: one option at a time, asking for an option's value only once
    /// the client has agreed to the option (RFC 1091, 1572). NEW-ENVIRON first, then the terminal
    /// type, then end of record and binary both ways. A client that refuses NEW-ENVIRON still gets
    /// a session, on a device name made up for it.
    /// </summary>
    private async Task<string?> ServeAsync(Stream stream, int id, StrongBox<string?> held)
    {
        var decoder = new TelnetDecoder();
        string? requested = null;
        // The client's NEW-ENVIRON variables, for automatic sign-on once the device is started.
        List<(string Kind, string Name, byte[]? Value)> variables = [];
        var serverSeed = ServerSeeds();
        // A user signed on automatically, waiting for the reply to the 5250 QUERY before the menu or program is shown.
        string? pendingSignOn = null;
        var environment = false;
        var terminalType = false;
        var environmentRequested = false;
        var terminalTypeRequested = false;
        // DO and WILL sent by this side, and the client's WILL and DO.
        var asked = new HashSet<int>();
        var offered = new HashSet<int>();
        var clientWill = new HashSet<int>();
        var clientDo = new HashSet<int>();
        var started = false;
        string? device = null;
        var screen = Screen.SignOn;
        var session = new SignOnSession();
        var buffer = new byte[4096];
        string? terminal = null;
        // The client's next record, and (while a program runs) its next screen: whichever comes first is handled.
        Task<int>? reading = null;
        Task<RunEvent>? programEvent = null;
        // What others ask this session to run (the debugger, F5 in VS Code), taken while it waits at the command line.
        var listed = new Terminal();
        Task<SessionRequest>? asking = null;
        lock (_gate) _terminals.Add(listed);

        async Task SendAsync(byte[] bytes, string what)
        {
            Trace(id, $"-> {what}");
            await stream.WriteAsync(bytes, _stop.Token);
        }
        Task NegotiateAsync(NegotiationCommand command, int option) =>
            SendAsync(Telnet.EncodeNegotiation(command, option), $"{CommandText(command)} {Telnet.OptionName(option)}");
        async Task AskAsync(int option)
        {
            if (asked.Add(option)) await NegotiateAsync(NegotiationCommand.Do, option);
        }
        async Task OfferAsync(int option)
        {
            if (offered.Add(option)) await NegotiateAsync(NegotiationCommand.Will, option);
        }
        // The terminal type comes after NEW-ENVIRON: asked for, then its value once the client agrees.
        async Task TerminalTypeAsync()
        {
            await AskAsync(TelnetOption.TerminalType);
            if (!clientWill.Contains(TelnetOption.TerminalType) || terminalTypeRequested) return;
            terminalTypeRequested = true;
            await SendAsync(Telnet.EncodeSubnegotiation(TelnetOption.TerminalType, [1]), "SB TERMINAL-TYPE SEND");
        }

        // Set when the initial program of a profile with INLMNU(*SIGNOFF) has ended: the session closes, as SIGNOFF closes it.
        var signedOff = false;

        // What follows an automatic sign-on: the initial program or the main menu. False when the session ends.
        async Task<bool> AfterAutomaticSignOnAsync(string user)
        {
            session.User = user;
            var (next, message) = SignedOn(session, null);
            if (next is null) return false;
            screen = next.Value;
            if (session.Job is not null)
            {
                await PumpAsync();
                return !signedOff;
            }
            await SendAsync(Show(screen, message, session), $"screen {screen}");
            return true;
        }

        // Shows what a running program sends until it waits for the user (true) or has ended (false).
        async Task<bool> PumpAsync()
        {
            while (session.Job is { } job)
            {
                var next = programEvent is not null ? await programEvent : await job.NextAsync(_stop.Token);
                programEvent = null;
                if (next.Screen is null)
                {
                    session.Job = null;
                    // Why it failed, as the session shows it: the log is where it's looked for afterwards.
                    Log($"#{id} program ended{(next.Failed ? $" in error{(next.Message is { Length: > 0 } why ? $": {why}" : "")}" : "")}");
                    session.Run?.Finish(!next.Failed, next.Message);
                    session.Run = null;
                    if (session.SignOffAfter)
                    {
                        session.SignOffAfter = false;
                        if (!next.Failed)
                        {
                            Log($"#{id} sign-off: {session.User}'s initial program ended (INLMNU(*SIGNOFF))");
                            signedOff = true;
                            return false;
                        }
                        // One that failed leaves the sign-on screen, saying why, rather than closing without a word.
                        Log($"#{id} {session.User}'s initial program ended in error: back to the sign-on screen");
                        session.User = "";
                        screen = Screen.SignOn;
                        await SendAsync(Show(screen, next.Message, session), $"screen {screen}");
                        return false;
                    }
                    screen = session.Panel is null ? Screen.Main : Screen.Panel;
                    await SendAsync(Show(screen, next.Message, session), $"screen {screen}");
                    return false;
                }
                await SendAsync(next.Screen, "program screen");
                if (next.Wait) return true;
            }
            return false;
        }

        await AskAsync(TelnetOption.NewEnviron);
        try
        {
        while (true)
        {
            reading ??= stream.ReadAsync(buffer, _stop.Token).AsTask();
            var idle = started && screen == Screen.Main && session.Job is null && session.User.Length > 0;
            if (idle != (listed.IdleUser is not null))
            {
                if (idle) Volatile.Write(ref listed.IdleSince, Environment.TickCount64);
                listed.IdleUser = idle ? session.User : null;
            }
            if (idle)
            {
                asking ??= listed.Requests.Reader.ReadAsync(_stop.Token).AsTask();
                if (await Task.WhenAny(reading, asking) == asking)
                {
                    var request = await asking;
                    asking = null;
                    // One its asker has given up on is dropped.
                    if (!request.Claim(session.State)) continue;
                    Log($"#{id} {session.User}'s debugger runs a program in this session");
                    var run = new SessionRun(device!);
                    session.Run = run;
                    var (next, message) = Command(request.Command, session);
                    screen = next ?? Screen.Main;
                    run.Job = session.Job;
                    request.Started.TrySetResult(run);
                    if (session.Job is not null)
                    {
                        await PumpAsync();
                        if (signedOff) return device;
                    }
                    else
                    {
                        session.Run = null;
                        run.Finish(false, message);
                        await SendAsync(Show(screen, message, session), $"screen {screen}");
                    }
                    continue;
                }
            }
            if (session.Job is { } waiting)
            {
                // A program that waits for the user with a time limit (WAITRCD) sends its next screen by itself.
                programEvent ??= waiting.NextAsync(_stop.Token).AsTask();
                if (await Task.WhenAny(reading, programEvent) == programEvent)
                {
                    await PumpAsync();
                    if (signedOff) return device;
                    continue;
                }
            }
            var count = await reading;
            reading = null;
            if (count == 0) return device;
            foreach (var e in decoder.Push(buffer.AsSpan(0, count)))
            {
                switch (e)
                {
                    case TelnetEvent.Negotiate n:
                        Trace(id, $"<- {CommandText(n.Command)} {Telnet.OptionName(n.Option)}");
                        break;
                    case TelnetEvent.Subnegotiation s:
                        Trace(id, $"<- {DescribeSubnegotiation(s)}");
                        break;
                    case TelnetEvent.Record r:
                        Trace(id, $"<- record, {r.Data.Length} bytes{(started ? "" : " (before the session started: ignored)")}");
                        break;
                    case TelnetEvent.Control c:
                        Trace(id, $"<- IAC {c.Code}");
                        break;
                }

                switch (e)
                {
                    case TelnetEvent.Negotiate { Command: NegotiationCommand.Will } n when Supported(n.Option):
                        clientWill.Add(n.Option);
                        await AskAsync(n.Option);
                        if (n.Option == TelnetOption.NewEnviron && !environmentRequested)
                        {
                            environmentRequested = true;
                            // As an IBM i asks (RFC 4777's bytes): the server seed for automatic sign-on,
                            // the substitute password, then every variable the client has.
                            await SendAsync(Telnet.EncodeSubnegotiation(TelnetOption.NewEnviron,
                                    [1, 3, .. "IBMRSEED"u8, .. serverSeed, 3, .. "IBMSUBSPW"u8, 3, 0]),
                                "SB NEW-ENVIRON SEND USERVAR IBMRSEED(server seed) USERVAR IBMSUBSPW USERVAR VAR");
                        }
                        if (n.Option == TelnetOption.TerminalType && environment) await TerminalTypeAsync();
                        break;
                    case TelnetEvent.Negotiate { Command: NegotiationCommand.Will } n:
                        await NegotiateAsync(NegotiationCommand.Dont, n.Option);
                        break;
                    case TelnetEvent.Negotiate { Command: NegotiationCommand.Wont } n:
                        clientWill.Remove(n.Option);
                        if (n.Option == TelnetOption.NewEnviron && !environment)
                        {
                            Log($"#{id} the client won't use NEW-ENVIRON: no device name from it");
                            environment = true;
                            await TerminalTypeAsync();
                        }
                        else if (!started && n.Option is TelnetOption.TerminalType or TelnetOption.EndOfRecord or TelnetOption.Binary)
                        {
                            Log($"#{id} the client won't use {Telnet.OptionName(n.Option)}: it isn't a 5250 client");
                            return device;
                        }
                        break;
                    case TelnetEvent.Negotiate { Command: NegotiationCommand.Do } n
                        when n.Option is TelnetOption.EndOfRecord or TelnetOption.Binary:
                        clientDo.Add(n.Option);
                        await OfferAsync(n.Option);
                        break;
                    case TelnetEvent.Negotiate { Command: NegotiationCommand.Do, Option: TelnetOption.TimingMark }:
                        // RFC 860: the reply is the mark. Clients use it to check the host is there.
                        await NegotiateAsync(NegotiationCommand.Will, TelnetOption.TimingMark);
                        break;
                    case TelnetEvent.Negotiate { Command: NegotiationCommand.Do } n:
                        await NegotiateAsync(NegotiationCommand.Wont, n.Option);
                        break;
                    case TelnetEvent.Negotiate { Command: NegotiationCommand.Dont } n:
                        clientDo.Remove(n.Option);
                        offered.Remove(n.Option);
                        if (!started && n.Option is TelnetOption.EndOfRecord or TelnetOption.Binary)
                        {
                            Log($"#{id} the client won't take {Telnet.OptionName(n.Option)}: it isn't a 5250 client");
                            return device;
                        }
                        break;
                    case TelnetEvent.Subnegotiation { Option: TelnetOption.NewEnviron } s
                        when s.Data.Length > 0 && s.Data[0] == 0 && !environment:
                        environment = true;
                        variables = EnvironmentVariables(s.Data);
                        requested = DevName(variables);
                        await TerminalTypeAsync();
                        break;
                    case TelnetEvent.Subnegotiation { Option: TelnetOption.TerminalType } s
                        when s.Data.Length > 0 && s.Data[0] == 0 && !terminalType:
                        terminalType = true;
                        terminal = System.Text.Encoding.ASCII.GetString(s.Data, 1, s.Data.Length - 1);
                        Log($"#{id} terminal type {terminal}");
                        await AskAsync(TelnetOption.EndOfRecord);
                        await OfferAsync(TelnetOption.EndOfRecord);
                        await AskAsync(TelnetOption.Binary);
                        await OfferAsync(TelnetOption.Binary);
                        break;
                    case TelnetEvent.Record r when started && EnhancedQueryReply(r.Data) is { } enhanced:
                        // The QUERY reply: nothing on the screen changes.
                        session.State.Enhanced = enhanced;
                        Log($"#{id} 5250 query reply: {(enhanced ? "enhanced interface" : "no enhanced interface")}");
                        if (pendingSignOn is { } signingOn)
                        {
                            pendingSignOn = null;
                            if (!await AfterAutomaticSignOnAsync(signingOn)) return device;
                        }
                        break;
                    case TelnetEvent.Record when started && pendingSignOn is { } unanswered:
                        // A client that doesn't answer the QUERY: its first record (on a blank screen) is dropped.
                        pendingSignOn = null;
                        if (!await AfterAutomaticSignOnAsync(unanswered)) return device;
                        break;
                    case TelnetEvent.Record r when started && session.Job is { } running:
                        // The program is waiting on this screen: the input is its own.
                        if (ReadInput(r.Data, null) is { } reply)
                        {
                            running.Reply(reply.Input);
                            await PumpAsync();
                            if (signedOff) return device;
                        }
                        break;
                    case TelnetEvent.Record r when started:
                        var (next, message) = HandleRecord(r.Data, screen, session);
                        if (next is null) return device;
                        screen = next.Value;
                        if (session.Job is not null)
                        {
                            await PumpAsync();
                            if (signedOff) return device;
                        }
                        else await SendAsync(Show(screen, message, session), $"screen {screen}");
                        break;
                }
                if (started || !terminalType || !environment) continue;
                if (!(clientWill.Contains(TelnetOption.EndOfRecord) && clientWill.Contains(TelnetOption.Binary)
                    && clientDo.Contains(TelnetOption.EndOfRecord) && clientDo.Contains(TelnetOption.Binary)))
                {
                    continue;
                }
                started = true;
                string? collision = null;
                lock (_gate)
                {
                    if (requested is not null && _devices.Contains(requested))
                    {
                        collision = requested;
                    }
                    else
                    {
                        device = requested ?? NextDefaultDevice();
                        _devices.Add(device);
                        held.Value = device;
                    }
                }
                if (collision is not null)
                {
                    Log($"#{id} device {collision} is in use");
                    await SendAsync(StartupRecord("8902", collision), "startup response 8902 (device in use)");
                    return null;
                }
                Log($"#{id} session started on {device}");
                // 3477 and 3180 displays show 27 x 132 as well as 24 x 80.
                session.State = new JobState(device!, terminal is not null && (terminal.Contains("3477") || terminal.Contains("3180")));
                // Device errors come before sign-on errors (RFC 4777): only a started device signs on.
                var automatic = AutomaticSignOn(id, variables, serverSeed);
                // The record reports a refused sign-on only to a client that asked for it (IBMSENDCONFREC).
                var code = automatic is { User: null } refused && VariableText(variables, "IBMSENDCONFREC")?.Trim().ToUpperInvariant() == "YES"
                    ? refused.Code : "I902";
                await SendAsync(StartupRecord(code, device!), $"startup response {code}");
                // As the IBM i does: a 5250 QUERY, whose reply says whether the display has the enhanced interface.
                await SendAsync(HostRecord(0x03, Query), "5250 query");
                // A signed-on user's menu or program waits for the reply, which says how to draw it.
                if (automatic is { User: { } user }) pendingSignOn = user;
                else await SendAsync(Show(Screen.SignOn, automatic?.Message, session), $"screen {Screen.SignOn}");
            }
        }
        }
        finally
        {
            // A program still running ends with its session.
            session.Job?.Cancel();
            session.Run?.Finish(false, "The 5250 session closed before the program ended.");
            listed.IdleUser = null;
            lock (_gate) _terminals.Remove(listed);
        }
    }

    /// <summary>The options this side takes from the client.</summary>
    private static bool Supported(int option) =>
        option is TelnetOption.NewEnviron or TelnetOption.TerminalType or TelnetOption.EndOfRecord or TelnetOption.Binary;

    private static string CommandText(NegotiationCommand command) => command.ToString().ToUpperInvariant();

    /// <summary>
    /// A subnegotiation for the trace. NEW-ENVIRON variables show their names, and values only for
    /// those that can't hold a secret (IBMRSEED, IBMSUBSPW and a password-carrying USERVAR can).
    /// </summary>
    private static string DescribeSubnegotiation(TelnetEvent.Subnegotiation s)
    {
        var verb = s.Data.Length == 0 ? "" : s.Data[0] switch { 0 => " IS", 1 => " SEND", 2 => " INFO", _ => $" {s.Data[0]}" };
        if (s.Option == TelnetOption.TerminalType && s.Data.Length > 0 && s.Data[0] == 0)
            return $"SB TERMINAL-TYPE IS {System.Text.Encoding.ASCII.GetString(s.Data, 1, s.Data.Length - 1)}";
        if (s.Option == TelnetOption.NewEnviron && s.Data.Length > 0 && s.Data[0] is 0 or 2)
        {
            var variables = EnvironmentVariables(s.Data).Select(v =>
                v.Value is null ? $"{v.Kind} {v.Name}"
                : TraceableVariables.Contains(v.Name) ? $"{v.Kind} {v.Name}={Ascii(v.Value)}"
                : $"{v.Kind} {v.Name}=({v.Value.Length} characters, not shown)");
            return $"SB NEW-ENVIRON{verb} {string.Join(", ", variables)}".TrimEnd();
        }
        return $"SB {Telnet.OptionName(s.Option)}{verb} ({s.Data.Length} bytes)";
    }

    private static readonly HashSet<string> TraceableVariables =
        ["DEVNAME", "KBDTYPE", "CODEPAGE", "CHARSET", "USER", "IBMFONT", "IBMTRANSFORM", "IBMMFRTYPMDL",
         "IBMMSGQNAME", "IBMMSGQLIB", "IBMASSOCPRT", "IBMPAGESIZE", "IBMWIDTH", "IBMSENDCONFREC"];

    private string NextDefaultDevice()
    {
        for (var i = 1; ; i++)
        {
            var name = $"QPADEV{i:0000}";
            if (!_devices.Contains(name)) return name;
        }
    }

    /// <summary>
    /// The variables of a NEW-ENVIRON IS or INFO (RFC 1572): VAR or USERVAR, name, and value as sent
    /// (null when none was given; a seed or substitute password is binary). ESC (2) quotes the next byte.
    /// </summary>
    private static List<(string Kind, string Name, byte[]? Value)> EnvironmentVariables(byte[] data)
    {
        var variables = new List<(string Kind, string Name, byte[]? Value)>();
        var name = new List<byte>();
        var value = new List<byte>();
        string? kind = null;
        var inValue = false;
        void Finish()
        {
            if (kind is not null)
            {
                variables.Add((kind, System.Text.Encoding.ASCII.GetString([.. name]), inValue ? [.. value] : null));
            }
            name.Clear();
            value.Clear();
            inValue = false;
            kind = null;
        }
        for (var i = 1; i < data.Length; i++)
        {
            var b = data[i];
            if (b == 2 && i + 1 < data.Length)
            {
                (inValue ? value : name).Add(data[++i]);
            }
            else if (b is 0 or 3)
            {
                Finish();
                kind = b == 0 ? "VAR" : "USERVAR";
            }
            else if (b == 1)
            {
                inValue = true;
            }
            else
            {
                (inValue ? value : name).Add(b);
            }
        }
        Finish();
        return variables;
    }

    private static string Ascii(byte[] value) => System.Text.Encoding.ASCII.GetString(value);

    /// <summary>A variable's value, as sent (the first, when the client sent it twice), or null.</summary>
    private static byte[]? Value(List<(string Kind, string Name, byte[]? Value)> variables, string name) =>
        variables.FirstOrDefault(v => v.Name == name && v.Value is not null).Value;

    /// <summary>A variable's value as text, or null.</summary>
    private static string? VariableText(List<(string Kind, string Name, byte[]? Value)> variables, string name) =>
        Value(variables, name) is { } value ? Ascii(value) : null;

    /// <summary>The device name the client asks for (DEVNAME), or null.</summary>
    private static string? DevName(List<(string Kind, string Name, byte[]? Value)> variables) =>
        VariableText(variables, "DEVNAME") is { Length: > 0 } name ? name : null;

    /// <summary>
    /// An automatic sign-on (RFC 4777 section 5) with the client's USER and IBMSUBSPW, or null when it
    /// sent no password. The password is plain text when the client's seed (IBMRSEED) is empty or zeros,
    /// otherwise a substitute made with both seeds: DES at password levels 0 and 1, SHA-1 at 2 and 3,
    /// as the host servers check it. A user it signs on has <c>User</c> set; one refused gets the
    /// RFC's code and the message the sign-on screen shows with it. It never logs a password.
    /// </summary>
    private (string Code, string? User, string? Message)? AutomaticSignOn(
        int id, List<(string Kind, string Name, byte[]? Value)> variables, byte[] serverSeed)
    {
        var sent = Value(variables, "IBMSUBSPW");
        if (sent is null) return null;
        var user = (VariableText(variables, "USER") ?? "").Trim().ToUpperInvariant();
        var clientSeed = Value(variables, "IBMRSEED") ?? [];
        var plain = clientSeed.All(b => b == 0);
        var level = _users.PasswordLevel;
        var how = plain ? "plain text password" : level >= 2 ? "SHA-1 password substitute" : "DES password substitute";
        // The codes are RFC 4777's; the messages the sign-on screen's (CPF1120, CPF1107, CPF1394).
        (string, string?, string?) Refused(string code, string why, string message)
        {
            Log($"#{id} automatic sign-on rejected ({how}): {why}");
            return (code, null, message);
        }

        if (user.Length is 0 or > 10) return Refused("0002", "no user", "User required");
        var profile = _users.Find(user);
        if (profile is null) return Refused("0002", $"no user {user}", $"User {user} does not exist.");
        if (profile.Disabled) return Refused("0003", $"{user} is disabled", $"User profile {user} cannot sign on.");
        if (profile.HasNoPassword) return Refused("0004", $"no password (*NONE) for {user}", "Password not correct for user profile.");
        bool matches;
        if (plain)
        {
            matches = _users.PasswordMatches(profile, System.Text.Encoding.UTF8.GetString(sent));
        }
        else
        {
            try
            {
                var expected = clientSeed.Length != 8 ? null
                    : Passwords.Substitute(level, Passwords.Token(level, profile.User, profile.Password), profile.User, clientSeed, serverSeed, 1);
                matches = expected is not null && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(sent, expected);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                // DES refuses a weak key: no substitute matches it.
                matches = false;
            }
        }
        if (!matches) return Refused("0004", $"wrong password for {user}", "Password not correct for user profile.");
        if (profile.PasswordExpired)
            return Refused("0005", $"{user}'s password has expired", "Password has expired. Password must be changed to continue sign-on request.");
        _users.NoteSignOn(profile);
        Log($"#{id} automatic sign-on by {user} ({how})");
        return ("I902", profile.User, null);
    }

    /// <summary>The profile whose expired password is being changed, between sign-on and the change.</summary>
    private sealed class SignOnSession
    {
        public UserProfile? Changing { get; set; }

        /// <summary>Who signed on.</summary>
        public string User { get; set; } = "";

        /// <summary>The source screen shown, when one is.</summary>
        public Panel? Panel { get; set; }

        /// <summary>The program running, when one is.</summary>
        public InteractiveJob? Job { get; set; }

        /// <summary>While the initial program of a profile with INLMNU(*SIGNOFF) runs: its end signs off.</summary>
        public bool SignOffAfter { get; set; }

        /// <summary>The program the debugger asked this session to run, while it runs.</summary>
        public SessionRun? Run { get; set; }

        /// <summary>The job the session's commands and programs run in: its library list, overrides and display.</summary>
        public JobState State { get; set; } = new();

        /// <summary>The commands run from the command line, oldest first: the last <see cref="Retained"/>, for F9.</summary>
        public List<string> History { get; } = [];

        /// <summary>How many commands back F9 has gone (0 the last), or -1 when it hasn't.</summary>
        public int Recalled { get; set; } = -1;

        /// <summary>What the main menu's command line shows when it's next shown: a command F9 retrieved, or one F12 left.</summary>
        public string? CommandLine { get; set; }

        public const int Retained = 20;

        /// <summary>Keeps a command run from the command line, for F9 (not again when it's the one before).</summary>
        public void Remember(string command)
        {
            if (History.Count > 0 && History[^1] == command) return;
            History.Add(command);
            if (History.Count > Retained) History.RemoveAt(0);
        }
    }

    /// <summary>
    /// A read reply as input: cursor row, cursor column, AID, then SBA row column data for each
    /// field. Null for any other record (one with no cursor, such as a query reply). The contents
    /// of a field <paramref name="secret"/> picks are returned apart, and recorded as asterisks.
    /// </summary>
    private (ReceivedInput Input, Dictionary<(int Row, int Column), string> Secrets)? ReadInput(byte[] bytes, Func<int, int, bool>? secret)
    {
        if (Records.Parse(bytes) is not ParsedRecord.Data { Record: var record }) return null;
        var data = record.Data;
        if (record.Opcode is not (Opcode.NoOperation or Opcode.PutGet) || data.Length < 3 || data[0] == 0) return null;
        var fields = new List<ReceivedField>();
        var secrets = new Dictionary<(int Row, int Column), string>();
        var i = 3;
        while (i < data.Length)
        {
            if (data[i] != 0x11 || i + 2 >= data.Length) break;
            var row = data[i + 1];
            var column = data[i + 2];
            i += 3;
            var start = i;
            while (i < data.Length && data[i] != 0x11) i++;
            var text = Ebcdic.Decode(data.AsSpan(start, i - start)).Replace('\0', ' ').TrimEnd();
            var hidden = secret?.Invoke(row, column) ?? false;
            if (hidden) secrets[(row, column)] = text;
            fields.Add(new ReceivedField(row, column, hidden ? new string('*', text.Length) : text) { Bytes = hidden ? [] : data[start..i] });
        }
        var input = new ReceivedInput(data[2], data[0], data[1], fields);
        lock (_gate) _inputs.Add(input);
        return (input, secrets);
    }

    /// <summary>
    /// Applies one client record. Returns the screen to show next (null to close the
    /// connection) and an error-row message for it. A record that is not a read reply changes nothing.
    /// </summary>
    private (Screen? Next, string? Message) HandleRecord(byte[] bytes, Screen screen, SignOnSession session)
    {
        // Password fields' contents are kept here only: what's recorded has asterisks instead.
        if (ReadInput(bytes, (row, column) => column == FieldColumn
                && (screen == Screen.SignOn && row == PasswordRow
                    || screen == Screen.ChangePassword && row is CurrentPasswordRow or NewPasswordRow or VerifyPasswordRow))
            is not var (input, secrets))
        {
            return (screen, null);
        }
        var aid = input.Aid;

        string Secret(int row) => secrets.GetValueOrDefault((row, FieldColumn), "");

        if (screen == Screen.SignOn)
        {
            if (aid != EnterAid) return (Screen.SignOn, null);
            var user = (input.FieldAt(UserRow, FieldColumn)?.Trim() ?? "").ToUpperInvariant();
            if (user.Length == 0)
            {
                Log("sign-on rejected: user required");
                return (Screen.SignOn, "User required");
            }
            // The messages are an IBM i's: CPF1120, CPF1107, CPF1394 and CPF1396.
            var (result, profile) = _users.Check(user, Secret(PasswordRow));
            switch (result)
            {
                case SignOnResult.SignedOn:
                    Log($"sign-on by {user}");
                    session.User = user;
                    return SignedOn(session, null);
                case SignOnResult.UnknownUser:
                    Log($"sign-on rejected: no user {user}");
                    return (Screen.SignOn, $"User {user} does not exist.");
                case SignOnResult.WrongPassword or SignOnResult.NoPassword:
                    Log($"sign-on rejected: {(result == SignOnResult.NoPassword ? "no password (*NONE)" : "wrong password")} for {user}");
                    return (Screen.SignOn, "Password not correct for user profile.");
                case SignOnResult.Disabled:
                    Log($"sign-on rejected: {user} is disabled");
                    return (Screen.SignOn, $"User profile {user} cannot sign on.");
                default:
                    Log($"sign-on by {user}: password expired, changing it");
                    session.Changing = profile;
                    return (Screen.ChangePassword, "Password has expired. Password must be changed to continue sign-on request.");
            }
        }

        if (screen == Screen.ChangePassword && session.Changing is { } changing)
        {
            if (aid is F3Aid or F12Aid)
            {
                Log($"password change for {changing.User} cancelled");
                session.Changing = null;
                return (Screen.SignOn, null);
            }
            if (aid != EnterAid) return (Screen.ChangePassword, null);
            var (current, newPassword, verify) = (Secret(CurrentPasswordRow), Secret(NewPasswordRow), Secret(VerifyPasswordRow));
            var problem = !_users.PasswordMatches(changing, current) ? "Current password not correct."
                : newPassword != verify ? "New password and verify password do not match."
                : _users.NewPasswordProblem(changing, newPassword);
            if (problem is not null)
            {
                Log($"password change for {changing.User} refused: {problem}");
                return (Screen.ChangePassword, problem);
            }
            changing.ChangePassword(newPassword);
            Log($"password changed for {changing.User}; sign-on by {changing.User}");
            _users.NoteSignOn(changing);
            session.User = changing.User;
            session.Changing = null;
            return SignedOn(session, "Password changed successfully.");
        }

        if (screen == Screen.Wide)
        {
            Log("wide screen: back to the menu");
            return (Screen.Main, null);
        }

        if (screen is Screen.List1 or Screen.List2 or Screen.List3)
        {
            var page = screen - Screen.List1;
            if (aid == RollUpAid)
                return page == ListPages - 1 ? (screen, "Already at the last page (placeholder)") : (screen + 1, null);
            if (aid == RollDownAid)
                return page == 0 ? (screen, "Already at the first page (placeholder)") : (screen - 1, null);
            Log("list: back to the menu");
            return (Screen.Main, null);
        }

        if (screen == Screen.Panel && session.Panel is { } panel)
        {
            var result = panel.Handle(input);
            if (result.Command is { } command)
            {
                session.Panel = null;
                // A prompted command is one run from the command line.
                if (panel is CommandPromptPanel) session.Remember(command);
                return Command(command, session);
            }
            // F3 or F12 on a prompt: back to the command line, with the command as it was typed.
            if (result.Next is null && panel is CommandPromptPanel cancelled) session.CommandLine = cancelled.Typed;
            session.Panel = result.Next;
            return (result.Next is null ? Screen.Main : Screen.Panel, result.Message);
        }

        var typed = input.FieldAt(SelectionRow, SelectionColumn)?.Trim() ?? "";
        session.CommandLine = null;
        // F9: the command before the one retrieved last, round to the last again after the first.
        if (aid == F9Aid)
        {
            if (session.History.Count == 0) return (Screen.Main, "No command to retrieve.");
            session.Recalled = (session.Recalled + 1) % session.History.Count;
            session.CommandLine = session.History[^(session.Recalled + 1)];
            return (Screen.Main, null);
        }
        session.Recalled = -1;
        // F4, or a command with ? before it: its prompt.
        if (aid == F4Aid || aid == EnterAid && typed.StartsWith('?'))
        {
            var command = typed.TrimStart('?').Trim();
            if (command.Length == 0) return (Screen.Main, "Type a command, then press F4 to prompt for its parameters.");
            var (prompt, problem) = CommandPromptPanel.For(_machine, command, session.User);
            if (prompt is null)
            {
                session.CommandLine = command;
                return (Screen.Main, problem);
            }
            Log($"prompt {command.Split(' ', '(')[0].ToUpperInvariant()} by {session.User}");
            session.Panel = prompt;
            return (Screen.Panel, null);
        }
        if (aid == F3Aid)
        {
            Log("sign-off (F3)");
            return (Screen.SignOn, null);
        }
        if (aid == EnterAid)
        {
            var text = typed;
            if (text == "90" || text.Equals("signoff", StringComparison.OrdinalIgnoreCase))
            {
                Log("sign-off (SIGNOFF)");
                return (null, null);
            }
            if (text == "4")
            {
                Log("main menu: list");
                return (Screen.List1, null);
            }
            if (text == "132")
            {
                Log("main menu: wide screen");
                return (Screen.Wide, null);
            }
            if (text == "5")
            {
                Log("main menu: system options");
                session.Panel = new SystemMenuPanel(_machine, _machine.DefaultLibrary(session.User), Log);
                return (Screen.Panel, null);
            }
            if (text.Length > 0 && text.All(char.IsAsciiDigit))
            {
                Log("main menu: invalid option");
                return (Screen.Main, $"Option {text} is not valid (placeholder)");
            }
            if (text.Length > 0)
            {
                session.Remember(text);
                return Command(text, session);
            }
        }
        return (Screen.Main, null);
    }

    /// <summary>
    /// What follows a sign-on, as the user profile says: its initial program (INLPGM), called as the session's job, then
    /// the main menu, or with INLMNU(*SIGNOFF) the sign-off. No initial program shows the main menu, or signs off at once
    /// with INLMNU(*SIGNOFF), as an IBM i does.
    /// </summary>
    private (Screen? Next, string? Message) SignedOn(SignOnSession session, string? message)
    {
        var profile = _machine.Store.FindUser(session.User);
        var program = profile?.InitialProgram ?? "*NONE";
        var signOff = profile?.InitialMenu == "*SIGNOFF";
        if (program == "*NONE")
        {
            if (!signOff) return (Screen.Main, message);
            Log($"sign-off: {session.User} has no initial program and INLMNU(*SIGNOFF)");
            return (null, null);
        }
        Log($"initial program {program} for {session.User}");
        session.SignOffAfter = signOff;
        return Command($"CALL {program}", session);
    }

    /// <summary>
    /// A command typed on the main menu's command line. WRKMBRPDM, WRKLIB, WRKUSRPRF and STRSEU open the
    /// screens; CALL runs its program as this session's job; the machine runs the rest. Only the
    /// command's name is logged: its parameters can hold anything.
    /// </summary>
    private (Screen? Next, string? Message) Command(string text, SignOnSession session)
    {
        ClCommand command;
        try
        {
            command = ClCommand.Parse(text);
        }
        catch (FormatException e)
        {
            return (Screen.Main, e.Message);
        }
        Log($"command {command.Name} by {session.User}");
        switch (command.Name)
        {
            case "WRKLIB":
                session.Panel = new LibraryListPanel(_machine, _machine.DefaultLibrary(session.User), Log);
                return (Screen.Panel, null);
            case "WRKUSRPRF":
                // The user maintenance program.
                return Command("CALL USRMNT", session);
            case "WRKMBRPDM":
                session.Panel = new MemberListPanel(_machine, _machine.DefaultLibrary(session.User), Log);
                return (Screen.Panel, null);
            case "STRSEU":
            {
                if (command.Value("SRCMBR", 1)?.ToUpperInvariant() is not { } name) return (Screen.Main, "Parameter SRCMBR required.");
                var (library, file) = command.Value("SRCFILE", 0) is { } f ? Machine.Qualified(f) : (null, null);
                var list = new MemberListPanel(_machine, _machine.DefaultLibrary(session.User), Log);
                var member = _machine.Store.FindMember(library, file, name, _machine.DefaultLibrary(session.User));
                if (member is null)
                {
                    // A new member, of the type given (RPGLE without one).
                    var type = command.Value("TYPE", 2)?.ToUpperInvariant() ?? "RPGLE";
                    if (!Machine.IsName(name) || Machine.TypeForExtension(type) is null || file is not null && !Machine.IsName(file))
                        return (Screen.Main, $"Member {name} can't be created: check its name, file and type (RPGLE, SQLRPGLE, DSPF, SQL).");
                    if (library is not null && !_machine.Store.HasLibrary(library)) return (Screen.Main, $"Library {library} not found.");
                    member = new Member(library ?? _machine.DefaultLibrary(session.User), file ?? Machine.DefaultFile(type), name, type, type is "RPGLE" or "SQLRPGLE" ? "**FREE" : "");
                }
                session.Panel = new EditorPanel(_machine, member, list, Log);
                return (Screen.Panel, null);
            }
            default:
            {
                // In the session's job, on its own thread: a program's screens and DSPLY's messages come through this session.
                session.Panel = null;
                session.State.Screen = null;
                session.State.Messages.Clear();
                session.Job = InteractiveJob.Start(session.User, job =>
                {
                    var result = _machine.Run(text, job);
                    if (!result.Ok) throw new ProgramFailed(result.Message);
                    return result.Message.Length > 0 ? result.Message : job.State.Messages.LastOrDefault();
                }, _stop.Token, session.State);
                return (Screen.Program, null);
            }
        }
    }

    private byte[] Show(Screen screen, string? message, SignOnSession session) => screen switch
    {
        Screen.Panel when session.Panel is { } panel => panel.Render(message),
        Screen.SignOn => SignOnScreen(message, PasswordField),
        Screen.ChangePassword => ChangePasswordScreen(message, PasswordField),
        Screen.Wide => WideScreen(),
        Screen.List1 or Screen.List2 or Screen.List3 => ListScreen(screen - Screen.List1, message),
        _ => MainScreen(message, session.CommandLine),
    };

    // ---- screens ----

    private const int UserRow = 6;
    private const int PasswordRow = 7;
    private const int FieldColumn = 53;
    private const int CurrentPasswordRow = 8;
    private const int NewPasswordRow = 10;
    private const int VerifyPasswordRow = 12;

    /// <summary>
    /// A password field's SF: at password levels 0 and 1, 10 characters and monocase (the client
    /// upper-cases them); at 2 and 3, case-sensitive and to the edge of the screen. Nondisplay either way.
    /// </summary>
    private byte[] PasswordField =>
        _users.PasswordLevel >= 2 ? Sf(0x4000, 0x27, 80 - FieldColumn) : Sf(0x4020, 0x27, 10);
    private const int SelectionRow = 20;
    private const int SelectionColumn = 7;

    private static byte[] SignOnScreen(string? message, byte[] passwordField) =>
        Screen5250(
            Header(0x18),
            Sba(1, 34),
            [0x22],
            Text("Sign On"),
            [0x20],
            Sba(6, 17),
            Text("User"),
            Sba(UserRow, FieldColumn - 1),
            Sf(0x4020, 0x24, 10),
            Sba(PasswordRow, 17),
            Text("Password"),
            Sba(PasswordRow, FieldColumn - 1),
            passwordField,
            Message(message));

    private static byte[] ChangePasswordScreen(string? message, byte[] passwordField) =>
        Screen5250(
            Header(0x18),
            Sba(1, 33),
            [0x22],
            Text("Change Password"),
            [0x20],
            Sba(6, 2),
            Text("Type choices, press Enter."),
            Sba(CurrentPasswordRow, 4),
            Text("Current password . . . . . . . ."),
            Sba(CurrentPasswordRow, FieldColumn - 1),
            passwordField,
            Sba(NewPasswordRow, 4),
            Text("New password . . . . . . . . . ."),
            Sba(NewPasswordRow, FieldColumn - 1),
            passwordField,
            Sba(VerifyPasswordRow, 4),
            Text("New password (to verify) . . . ."),
            Sba(VerifyPasswordRow, FieldColumn - 1),
            passwordField,
            Sba(22, 2),
            Text("F3=Exit   F12=Cancel"),
            Message(message));

    /// <summary>The command line's length: as an IBM i's, from row 20 column 7 to row 21 column 79.</summary>
    private const int CommandLength = 153;

    /// <summary>The main menu, its command line showing <paramref name="command"/> (as changed, so Enter sends it) when there's one.</summary>
    private static byte[] MainScreen(string? message, string? command = null) =>
        Screen5250(
            Header(0x18),
            Sba(1, 2),
            Text("MAIN"),
            Sba(1, 33),
            [0x22],
            Text("IBM i Main Menu"),
            [0x20],
            Sba(4, 2),
            Text("Select one of the following:"),
            Sba(6, 5),
            Text("1. Placeholder option one"),
            Sba(7, 5),
            Text("2. Placeholder option two"),
            Sba(8, 5),
            Text("3. Placeholder option three"),
            Sba(9, 5),
            Text("4. Placeholder list (3 pages)"),
            Sba(12, 5),
            Text("5. System options (users, libraries, source)"),
            Sba(10, 4),
            Text("90. Sign off"),
            Sba(11, 3),
            Text("132. Wide placeholder screen (27 x 132)"),
            Sba(19, 2),
            Text("Selection or command"),
            Sba(SelectionRow, 2),
            Text("===>"),
            Sba(SelectionRow, SelectionColumn - 1),
            command is null ? Sf(0x4000, 0x24, CommandLength) : Join(Sf(0x4800, 0x24, CommandLength), Text(command.Length > CommandLength ? command[..CommandLength] : command)),
            Sba(22, 2),
            Text("F3=Exit   F4=Prompt   F9=Retrieve   F12=Cancel"),
            Message(message));

    private const int ListPages = 3;
    private const int ListPageSize = 5;
    private const int ListFirstRow = 7;

    /// <summary>
    /// One page of the placeholder list: an option field per record, a heading row, the
    /// option legend and More... or Bottom, as a subfile shows them.
    /// </summary>
    private static byte[] ListScreen(int page, string? message)
    {
        var rows = new List<byte[]>();
        for (var i = 0; i < ListPageSize; i++)
        {
            var n = page * ListPageSize + i + 1;
            var row = ListFirstRow + i;
            rows.Add(Join(
                Sba(row, 2),
                Sf(0x4000, 0x24, 1),
                Sba(row, 4),
                [0x20],
                Sba(row, 7),
                Text($"ITEM{n:000}"),
                Sba(row, 19),
                Text($"Placeholder item {n}"),
                Sba(row, 50),
                Text($"{n * 3,6}.00{(n % 4 == 0 ? "-" : " ")}")));
        }
        return Screen5250(
            Header(0x18),
            Sba(1, 2),
            Text("LIST"),
            Sba(1, 28),
            [0x22],
            Text("Work with Placeholder Items"),
            [0x20],
            Sba(3, 2),
            Text("Type options, press Enter."),
            Sba(4, 3),
            Text("2=Change   4=Delete   5=Display"),
            // The attribute in column 1, so each heading starts over its column.
            Sba(6, 1),
            [0x22],
            Text("Opt  Item        Description                    Quantity"),
            [0x20],
            Join([.. rows]),
            Sba(ListFirstRow + ListPageSize, 70),
            Text(page == ListPages - 1 ? "Bottom" : "More..."),
            Sba(22, 2),
            Text("F3=Exit   F12=Cancel"),
            Message(message));
    }

    private static byte[] WideScreen() =>
        Screen5250Wide(
            Header(27),
            Sba(1, 55),
            [0x22],
            Text("Wide Placeholder Screen"),
            [0x20],
            Sba(3, 2),
            Text("Left edge"),
            // Ends in column 132, the last.
            Sba(3, 123),
            Text("Right edge"),
            Sba(26, 2),
            Text("F3=Exit   F12=Cancel"));

    // ---- Telnet and 5250 framing ----

    private static byte[] StartupRecord(string code, string deviceName)
    {
        var record = new byte[0x49];
        byte[] head = [0x00, 0x49, 0x12, 0xa0, 0x90, 0x00, 0x05, 0x60, 0x06, 0x00, 0x20, 0xc0, 0x00, 0x3d, 0x00, 0x00];
        head.CopyTo(record, 0);
        Ebcdic.Encode(code).CopyTo(record, 16);
        Ebcdic.Encode("SYSTEM  ").CopyTo(record, 20);
        Ebcdic.Encode(deviceName.PadRight(10, ' ')).CopyTo(record, 28);
        return Telnet.EncodeRecord(record);
    }
}
