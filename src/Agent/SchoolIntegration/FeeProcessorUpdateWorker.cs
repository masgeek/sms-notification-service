using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using FeeSyncer.Shared;

namespace FeeSyncer.Agent.SchoolIntegration;

internal sealed class FeeProcessorUpdateWorker(IOptions<AgentOptions> options, BusyTracker busy) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (options.Value.FeeProcessorUpdateEnabled)
            {
                try
                {
                    using (busy.Begin("fee-processor-deploy"))
                        await RunUpdateAsync(stoppingToken);
                }
                catch (Exception exception)
                {
                    FeeProcessorActivityLogger.Write($"Automatic update failed: {exception}");
                }
            }

            var settings = options.Value;
            var interval = FeeProcessorInterval.TryParse(settings.FeeProcessorUpdateInterval, out var parsed)
                ? parsed
                : TimeSpan.FromHours(Math.Max(1, settings.FeeProcessorUpdateIntervalHours));
            // Task.Delay rejects delays above ~49.7 days, so wait out long intervals in chunks.
            var maxChunk = TimeSpan.FromDays(30);
            var remaining = interval;
            while (remaining > TimeSpan.Zero)
            {
                var chunk = remaining > maxChunk ? maxChunk : remaining;
                await Task.Delay(chunk, stoppingToken);
                remaining -= chunk;
            }
        }
    }

    private async Task RunUpdateAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.FeeProcessorPath)
            || string.IsNullOrWhiteSpace(settings.FeeProcessorRepository))
        {
            FeeProcessorActivityLogger.Write("Updates are enabled but the application path or repository is not configured.");
            return;
        }

        var php = FeeProcessorToolResolver.Resolve(settings.PhpExecutablePath, "php");
        var composer = FeeProcessorToolResolver.Resolve(settings.ComposerExecutablePath, "composer");
        if (string.IsNullOrWhiteSpace(php) || string.IsNullOrWhiteSpace(composer))
        {
            FeeProcessorActivityLogger.Write("Update requires PHP and Composer, but one or both tools were not found.");
            return;
        }

        var request = new FeeProcessorDeploymentRequest(
            settings.FeeProcessorPath,
            settings.FeeProcessorRepository,
            string.IsNullOrWhiteSpace(settings.FeeProcessorBranch) ? "main" : settings.FeeProcessorBranch,
            settings.FeeProcessorTag.Trim(),
            settings.FeeProcessorBackupPath,
            php,
            composer,
            settings.FeeProcessorSshUsername,
            settings.FeeProcessorSshKeyPath,
            settings.FeeProcessorSshPassphrase,
            GitExecutablePath: settings.GitExecutablePath);
        await new FeeProcessorDeploymentRunner().RunAsync(
            request,
            progress: null,
            cancellationToken: cancellationToken);
    }

}
