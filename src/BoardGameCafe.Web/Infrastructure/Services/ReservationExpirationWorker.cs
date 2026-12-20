using BoardGameCafe.Web.Application.Abstractions;

namespace BoardGameCafe.Web.Infrastructure.Services;

public sealed class ReservationExpirationWorker(
    IServiceScopeFactory scopes,
    ILogger<ReservationExpirationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var bookingService = scope.ServiceProvider.GetRequiredService<IBookingService>();
                    var updated = await bookingService.ProcessExpirationsAsync(DateTime.Now, stoppingToken);
                    
                    if (updated > 0)
                    {
                        logger.LogInformation("Automatically expired {Count} reservations.", updated);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Reservation expiration run failed.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal application shutdown
        }
    }
}