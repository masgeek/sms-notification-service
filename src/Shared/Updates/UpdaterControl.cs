using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace FeeSyncer.Shared;

public static class UpdaterPipe
{
    public const string Name = "FeeSyncer.Updater.Control";
}

/// <summary>Requests from the Tray that the Updater worker acts on.</summary>
public sealed class UpdaterControlState
{
    public const int MaxSnoozeMinutes = 24 * 60;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0);
    private DateTimeOffset? _snoozedUntil;
    private bool _checkRequested;
    private bool _updateNowRequested;

    public DateTimeOffset? SnoozedUntil
    {
        get { lock (_gate) return _snoozedUntil; }
    }

    public void Snooze(TimeSpan duration, DateTimeOffset now)
    {
        var capped = duration > TimeSpan.FromMinutes(MaxSnoozeMinutes) ? TimeSpan.FromMinutes(MaxSnoozeMinutes) : duration;
        lock (_gate)
            _snoozedUntil = capped <= TimeSpan.Zero ? null : now + capped;

        _wake.Release();
    }

    public void RequestCheck()
    {
        lock (_gate)
            _checkRequested = true;

        _wake.Release();
    }

    public void RequestUpdateNow()
    {
        lock (_gate)
        {
            _updateNowRequested = true;
            _snoozedUntil = null;
        }

        _wake.Release();
    }

    public bool TakeCheckRequest()
    {
        lock (_gate)
        {
            var value = _checkRequested;
            _checkRequested = false;
            return value;
        }
    }

    public bool TakeUpdateNowRequest()
    {
        lock (_gate)
        {
            var value = _updateNowRequested;
            _updateNowRequested = false;
            return value;
        }
    }

    /// <summary>Sleeps for <paramref name="delay"/> or until the Tray asks for something.</summary>
    public async Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await _wake.WaitAsync(delay, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }
}

public sealed record ControlReply(bool Ok, string Message, UpdaterStatus? Status = null);

/// <summary>
/// Line-based control pipe with a fixed verb allow-list: STATUS, CHECK, UPDATE_NOW, SNOOZE &lt;minutes&gt;.
/// Anyone local may read STATUS; the other verbs need an administrator token on the calling client.
/// </summary>
public sealed class UpdaterControlServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly UpdaterControlState _control;
    private readonly Func<UpdaterStatus> _status;
    private readonly Func<NamedPipeServerStream, bool> _isAdministrator;
    private readonly Func<DateTimeOffset> _now;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public UpdaterControlServer(
        string pipeName,
        UpdaterControlState control,
        Func<UpdaterStatus> status,
        Func<NamedPipeServerStream, bool>? isAdministrator = null,
        Func<DateTimeOffset>? now = null)
    {
        _pipeName = pipeName;
        _control = control;
        _status = status;
        _isAdministrator = isAdministrator ?? CallerIsAdministrator;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public void Start() => _loop ??= Task.Run(() => RunAsync(_cts.Token));

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = CreateServer();
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                var connection = server;
                server = null;
                _ = Task.Run(() => ServeAsync(connection, ct), CancellationToken.None);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                AppLogger.Warn("Updater", $"Control pipe error: {ex.Message}");
                try { await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
            finally
            {
                if (server is not null)
                    await server.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var line = await ReadCommandAsync(server, timeout.Token).ConfigureAwait(false);
            var reply = line is null ? new ControlReply(false, "Command too long.") : Handle(line, server);

            await using var writer = new StreamWriter(server, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(JsonSerializer.Serialize(reply).AsMemory(), timeout.Token).ConfigureAwait(false);
            await PipeDrain.WaitAsync(server, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // Client went away, was too slow or sent nothing.
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Reads one line of at most 256 characters; null when the client sends more without ending the line.</summary>
    private static async Task<string?> ReadCommandAsync(Stream stream, CancellationToken ct)
    {
        const int maxChars = 256;
        var bytes = new List<byte>();
        var one = new byte[1];
        while (bytes.Count <= maxChars)
        {
            if (await stream.ReadAsync(one, ct).ConfigureAwait(false) == 0)
                return System.Text.Encoding.UTF8.GetString([.. bytes]);

            if (one[0] == (byte)'\n')
                return System.Text.Encoding.UTF8.GetString([.. bytes]);

            bytes.Add(one[0]);
        }

        return null;
    }

    private ControlReply Handle(string? line, NamedPipeServerStream server)
    {
        var parts = (line ?? string.Empty).Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var verb = parts.Length > 0 ? parts[0].ToUpperInvariant() : string.Empty;

        if (verb == "STATUS")
            return new ControlReply(true, "ok", _status());

        if (verb is not ("CHECK" or "UPDATE_NOW" or "SNOOZE"))
            return new ControlReply(false, "Unknown command.");

        if (!_isAdministrator(server))
            return new ControlReply(false, "Administrator rights are required.");

        switch (verb)
        {
            case "CHECK":
                _control.RequestCheck();
                return new ControlReply(true, "Checking for updates.");
            case "UPDATE_NOW":
                _control.RequestUpdateNow();
                return new ControlReply(true, "Update requested.");
            default:
                if (parts.Length < 2 || !int.TryParse(parts[1], out var minutes) || minutes < 0)
                    return new ControlReply(false, "SNOOZE needs a number of minutes.");

                _control.Snooze(TimeSpan.FromMinutes(minutes), _now());
                return new ControlReply(true, minutes == 0 ? "Snooze cleared." : "Snoozed.");
        }
    }

    private static bool CallerIsAdministrator(NamedPipeServerStream server)
    {
        var administrator = false;
        server.RunAsClient(() =>
        {
            using var identity = WindowsIdentity.GetCurrent();
            administrator = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        });
        return administrator;
    }

    private NamedPipeServerStream CreateServer()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));

        return NamedPipeServerStreamAcl.Create(
            _pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 4,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 0,
            outBufferSize: 0,
            security);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        _cts.Dispose();
    }
}

public static class UpdaterControlClient
{
    /// <summary>Sends one command; returns null when the Updater is not running or does not answer.</summary>
    public static async Task<ControlReply?> SendAsync(
        string command,
        TimeSpan timeout,
        string pipeName = UpdaterPipe.Name,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);

            await using var writer = new StreamWriter(client, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(command.AsMemory(), timeoutCts.Token).ConfigureAwait(false);

            using var reader = new StreamReader(client, leaveOpen: true);
            var line = await reader.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
            return line is null ? null : JsonSerializer.Deserialize<ControlReply>(line);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
