using BoardGameCafe.Web.Application.Abstractions;
using BoardGameCafe.Web.Infrastructure.Email;
using BoardGameCafe.Web.Infrastructure.Persistence;
using BoardGameCafe.Web.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BoardGameCafe.Web.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is not configured.");

        services.AddDbContext<AppDbContext>(options => options.UseSqlServer(connectionString));
        services.AddScoped<ICurrentUserContext, CurrentUserContext>();
        services.AddScoped<ICatalogueService, CatalogueService>();
        services.AddScoped<IDashboardService, DashboardService>();
        services.AddScoped<IAvailabilityService, AvailabilityService>();
        services.AddScoped<IInventoryService, InventoryService>();
        services.AddScoped<IBookingService, BookingService>();
        services.AddScoped<SqlServerTransactionRunner>();
        services.AddHostedService<ReservationExpirationWorker>();

        services.Configure<EmailOptions>(configuration.GetSection(EmailOptions.SectionName));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<EmailTemplateRenderer>();
        services.AddHttpClient<IBrevoEmailClient, BrevoEmailClient>()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddScoped<IReservationEmailOutbox, ReservationEmailOutbox>();
        services.AddScoped<EmailOutboxDispatcher>();
        services.AddHostedService<EmailOutboxProcessor>();

        return services;
    }
}
