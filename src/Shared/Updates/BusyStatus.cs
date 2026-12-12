using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace FeeSyncer.Shared;

/// <summary>Snapshot a service publishes so the Updater can tell whether a restart is safe.</summary>
public sealed record BusyStatus(string Service, string Version, bool Busy, string[] Reasons, DateTimeOffset At);

public static class StatusPipe
{
    public static string NameFor(string serviceName) => "FeeSyncer.Status." + serviceName;
}

/// <summary>
/// Serves <see cref="BusyStatus"/> as one JSON document per connection over a local named pipe.
/// Read-only: anything the client sends is ignored. Only local, authenticated users can connect.
/// </summary>
public sealed class BusyStatusServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly Func<BusyStatus> _snapshot;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public BusyStatusServer(string pipeName, Func<BusyStatus> snapshot)
    {
        _pipeName = pipeName;
        _snapshot = snapshot;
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

                // Each client is served on its own task so one that never reads cannot block the accept loop.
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
                AppLogger.Warn("Status", $"Status pipe {_pipeName} error: {ex.Message}");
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
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await JsonSerializer.SerializeAsync(server, _snapshot(), cancellationToken: timeout.Token).ConfigureAwait(false);
            await server.FlushAsync(timeout.Token).ConfigureAwait(false);
            await PipeDrain.WaitAsync(server, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // Client went away or did not read in time; nothing to report.
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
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
            PipeDirection.Out,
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

internal static class PipeDrain
{
    /// <summary>
    /// Waits for the client to read what was written, but never longer than <paramref name="limit"/>.
    /// WaitForPipeDrain itself cannot be cancelled; disposing the pipe afterwards unblocks it.
    /// </summary>
    public static async Task WaitAsync(NamedPipeServerStream server, TimeSpan limit)
    {
        var drain = Task.Run(server.WaitForPipeDrain);
        await Task.WhenAny(drain, Task.Delay(limit)).ConfigureAwait(false);
    }
}

public static class BusyStatusClient
{
    /// <summary>Returns the service's status, or null when it is not running or does not answer in time.</summary>
    public static async Task<BusyStatus?> QueryAsync(string pipeName, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.In, PipeOptions.Asynchronous);
            await client.ConnectAsync(timeoutCts.Token).ConfigureAwait(false);
            return await JsonSerializer.DeserializeAsync<BusyStatus>(client, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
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
