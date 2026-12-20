using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BoardGameCafe.Web.Infrastructure.Email;

public sealed class EmailOutboxProcessor : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly EmailOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<EmailOutboxProcessor> _logger;

    public EmailOutboxProcessor(
        IServiceScopeFactory scopeFactory,
        IOptions<EmailOptions> options,
        TimeProvider timeProvider,
        ILogger<EmailOutboxProcessor> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Outbox.Enabled)
        {
            _logger.LogInformation("Email outbox worker is disabled.");
            return;
        }

        var validationError = EmailOptionsValidator.ValidateForSending(_options);
        if (validationError is not null)
        {
            _logger.LogError(
                "Email outbox worker is enabled but its configuration is invalid: {ConfigurationError}",
                validationError);
            return;
        }

        _logger.LogInformation(
            "Email outbox worker started with batch size {BatchSize} and polling interval {PollingIntervalSeconds} seconds.",
            _options.Outbox.BatchSize,
            _options.Outbox.PollingIntervalSeconds);

        var nextCleanupAt = DateTimeOffset.MinValue;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var pause = TimeSpan.FromSeconds(Math.Max(1, _options.Outbox.PollingIntervalSeconds));
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var dispatcher = scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
                    var now = _timeProvider.GetUtcNow();

                    if (now >= nextCleanupAt)
                    {
                        try
                        {
                            var removed = await dispatcher.CleanupAsync(now.UtcDateTime, stoppingToken);
                            if (removed > 0)
                            {
                                _logger.LogInformation(
                                    "Email outbox cleanup removed {RemovedCount} old messages.",
                                    removed);
                            }
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(
                                "Email outbox cleanup failed with {ExceptionType}. Detail: {ExceptionDetail}",
                                ex.GetType().Name,
                                DescribeException(ex));
                        }

                        nextCleanupAt = now.AddMinutes(Math.Max(1, _options.Outbox.CleanupIntervalMinutes));
                    }

                    var result = await dispatcher.ProcessBatchAsync(stoppingToken);
                    if (result.ConfigurationFailure)
                    {
                        pause = TimeSpan.FromSeconds(Math.Max(1, _options.Outbox.ConfigurationBackoffSeconds));
                    }

                    if (result.Claimed > 0 ||
                        result.Recovered > 0 ||
                        result.Expired > 0 ||
                        result.Exhausted > 0 ||
                        result.ConfigurationFailure)
                    {
                        _logger.LogInformation(
                            "Email outbox cycle finished: claimed {Claimed}, sent {Sent}, retried {Retried}, failed {Failed}, recovered {Recovered}, expired {Expired}, exhausted {Exhausted}, configuration failures {ConfigurationFailures}.",
                            result.Claimed,
                            result.Sent,
                            result.Retried,
                            result.Failed,
                            result.Recovered,
                            result.Expired,
                            result.Exhausted,
                            result.ConfigurationFailures);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        "Email outbox cycle failed with {ExceptionType}. The worker will continue after the polling interval. Detail: {ExceptionDetail}",
                        ex.GetType().Name,
                        DescribeException(ex));
                }

                try
                {
                    await Task.Delay(pause, _timeProvider, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
        finally
        {
            _logger.LogInformation("Email outbox worker stopped.");
        }
    }

    private string DescribeException(Exception exception)
    {
        var parts = new List<string>();
        for (var current = exception; current is not null && parts.Count < 4; current = current.InnerException)
        {
            if (current is SqlException sqlException)
            {
                var message = EmailDeliveryPolicy.SanitizeMessage(
                    sqlException.Message,
                    _options.Brevo.ApiKey,
                    400) ?? string.Empty;
                parts.Add(
                    $"SqlException(Number={sqlException.Number}, State={sqlException.State}, Class={sqlException.Class}, Message={message})");
            }
            else
            {
                parts.Add(current.GetType().Name);
            }
        }

        return string.Join(" -> ", parts);
    }
}
