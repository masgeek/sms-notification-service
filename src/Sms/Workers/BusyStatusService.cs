using FeeSyncer.Shared;

namespace FeeSyncer.Sms.Workers;

/// <summary>Publishes whether an SMS batch is running so the Updater can defer a restart.</summary>
public sealed class BusyStatusService : IHostedService, IAsyncDisposable
{
    private readonly BusyStatusServer _server;

    public BusyStatusService(NotificationProcessor processor)
    {
        _server = new BusyStatusServer(StatusPipe.NameFor(Constants.ServiceName), () =>
        {
            var busy = processor.IsBusy;
            return new BusyStatus(
                Constants.ServiceName,
                VersionHelper.GetCurrentVersion(),
                busy,
                busy ? ["sms-batch"] : [],
                DateTimeOffset.UtcNow);
        });
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _server.Start();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => _server.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}
