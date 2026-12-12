using FeeSyncer.Sms.Data;
using FeeSyncer.Sms.Models;
using FeeSyncer.Sms.Services;

namespace FeeSyncer.Sms.Workers;

/// <summary>
/// Shared notification processing logic used by both the table change listener
/// and the retry poller. Thread-safe via SemaphoreSlim.
/// </summary>
public sealed class NotificationProcessor
{
    private readonly ILogger<NotificationProcessor> _logger;
    private readonly INotificationRepository _repository;
    private readonly ISmsSender _smsSender;
    private readonly SemaphoreSlim _processingLock = new(1, 1);
    private int _inFlightCount;

    public int InFlightCount => _inFlightCount;

    /// <summary>True while a batch holds the processing lock or a send is in flight.</summary>
    public bool IsBusy => _processingLock.CurrentCount == 0 || _inFlightCount > 0;

    public NotificationProcessor(ILogger<NotificationProcessor> logger, INotificationRepository repository, ISmsSender smsSender)
    {
        _logger = logger;
        _repository = repository;
        _smsSender = smsSender;
    }

    public async Task ProcessPendingAsync(CancellationToken stoppingToken)
    {
        bool acquired;
        try
        {
            acquired = await _processingLock.WaitAsync(0, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!acquired)
        {
            _logger.LogDebug("[Queue] Batch already in progress, skipping this event");
            return;
        }

        try
        {
            var notifications = await _repository.GetPendingAsync();

            if (notifications.Count == 0)
            {
                _logger.LogDebug("[Queue] No pending notifications");
                return;
            }

            _logger.LogInformation("[Queue] Found {Count} pending notification(s)", notifications.Count);

            foreach (var notification in notifications)
            {
                if (stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning("[Queue] Shutdown requested, {Remaining} notification(s) skipped",
                        notifications.Count - notifications.IndexOf(notification));
                    break;
                }

                try
                {
                    await ProcessNotification(notification);
                }
                catch (Exception ex)
                {
                    // Keep going: one failed status write must not strand the rest of the batch.
                    _logger.LogError(ex, "[Queue] Failed to process notification {Id}; continuing with the batch", notification.Id);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Queue] Failed to process pending notifications");
        }
        finally
        {
            _processingLock.Release();
        }
    }

    private async Task UpdateStatusWithRetryAsync(long notificationId, NotificationStatus status)
    {
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await _repository.UpdateStatusAsync(notificationId, status);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                _logger.LogWarning(ex, "[Queue] Failed to mark notification {Id} as {Status} (attempt {Attempt}/{Max})",
                    notificationId, status, attempt, maxAttempts);
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt));
            }
        }
    }

    private async Task ProcessNotification(SmsNotification notification)
    {
        var notifId = notification.Id;
        var phone = notification.PhoneNumber;

        Interlocked.Increment(ref _inFlightCount);
        try
        {
            var result = await _smsSender.SendAsync(notification);

            if (result.Success)
            {
                // The SMS has been delivered; a failed status write would cause a duplicate
                // send on the next poll, so retry the write before giving up.
                await UpdateStatusWithRetryAsync(notifId, NotificationStatus.PROCESSED);
                return;
            }

            // Save the error response from the API
            if (!string.IsNullOrEmpty(result.ErrorMessage))
            {
                await _repository.UpdateDescriptionAsync(notifId, result.ErrorMessage);
            }

            // Non-retryable errors (e.g. 400 Bad Request) — cancel immediately
            if (!result.Retryable)
            {
                _logger.LogError("[SMS] Notification {Id} to {Phone} failed with non-retryable error — CANCELLED",
                    notifId, phone);
                await _repository.UpdateStatusAsync(notifId, NotificationStatus.CANCELLED);
                return;
            }

            var nextRetry = notification.RetryCount + 1;
            if (nextRetry >= notification.MaxRetries)
            {
                _logger.LogError("[SMS] Notification {Id} to {Phone} failed after {Count}/{Limit} retries — CANCELLED",
                    notifId, phone, nextRetry, notification.MaxRetries);
                await _repository.UpdateStatusAsync(notifId, NotificationStatus.CANCELLED);
            }
            else
            {
                var retryAfter = _smsSender.CalculateRetryAfter(nextRetry);
                _logger.LogWarning("[SMS] Notification {Id} to {Phone} failed — retry {Count}/{Limit} scheduled at {RetryAfter}",
                    notifId, phone, nextRetry, notification.MaxRetries, retryAfter);
                await _repository.UpdateRetryAsync(notifId, nextRetry, retryAfter);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _inFlightCount);
        }
    }
}
