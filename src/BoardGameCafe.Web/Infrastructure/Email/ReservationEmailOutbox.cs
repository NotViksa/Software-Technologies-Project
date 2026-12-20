using System.Text.Json;
using BoardGameCafe.Web.Application.Abstractions;
using BoardGameCafe.Web.Application.Dtos;
using BoardGameCafe.Web.Domain.Entities;
using BoardGameCafe.Web.Domain.Enums;
using BoardGameCafe.Web.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BoardGameCafe.Web.Infrastructure.Email;

public sealed class ReservationEmailOutbox : IReservationEmailOutbox
{
    private readonly AppDbContext _dbContext;
    private readonly EmailOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ReservationEmailOutbox> _logger;

    public ReservationEmailOutbox(
        AppDbContext dbContext,
        IOptions<EmailOptions> options,
        TimeProvider timeProvider,
        ILogger<ReservationEmailOutbox> logger)
    {
        _dbContext = dbContext;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task ScheduleAsync(ReservationEmailRequest request, CancellationToken ct = default)
    {
        var (templateKey, deduplicationSuffix) = request.Event switch
        {
            ReservationEmailEvent.Created => ("reservation-created", "created"),
            ReservationEmailEvent.Confirmed => ("reservation-confirmed", "confirmed"),
            ReservationEmailEvent.Cancelled => ("reservation-cancelled", "cancelled"),
            _ => throw new ArgumentOutOfRangeException(nameof(request), request.Event, "Unknown reservation email event.")
        };

        var customer = await _dbContext.Users
            .AsNoTracking()
            .Where(u => u.Id == request.CustomerUserId)
            .Select(u => new { u.Email, u.DisplayName })
            .FirstOrDefaultAsync(ct);

        if (customer is null || !EmailOptionsValidator.IsValidEmail(customer.Email))
        {
            _logger.LogWarning(
                "Email notification for reservation {ReservationId} ({EmailEvent}) was not scheduled because the customer email is missing or invalid.",
                request.ReservationId,
                request.Event);
            return;
        }

        var table = await _dbContext.Tables
            .AsNoTracking()
            .Where(t => t.Id == request.TableId)
            .Select(t => new { t.Name, ZoneName = t.Zone.Name })
            .FirstOrDefaultAsync(ct);

        if (table is null)
        {
            _logger.LogWarning(
                "Email notification for reservation {ReservationId} ({EmailEvent}) was not scheduled because the table was not found.",
                request.ReservationId,
                request.Event);
            return;
        }

        string? gameTitle = null;
        if (request.GameId.HasValue)
        {
            gameTitle = await _dbContext.Games
                .AsNoTracking()
                .Where(g => g.Id == request.GameId.Value)
                .Select(g => g.Title)
                .FirstOrDefaultAsync(ct);
        }

        var timeZoneId = _options.Outbox.TimeZoneId;
        DateTime startAtUtc;
        DateTime endAtUtc;
        try
        {
            var timeZone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            startAtUtc = NormalizeToUtc(request.StartAt, timeZone);
            endAtUtc = NormalizeToUtc(request.EndAt, timeZone);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            _logger.LogWarning(
                "Email notification for reservation {ReservationId} ({EmailEvent}) was not scheduled because the email time zone configuration is invalid.",
                request.ReservationId,
                request.Event);
            return;
        }

        var deduplicationKey = $"reservation:{request.ReservationId}:{deduplicationSuffix}:v1";
        var alreadyScheduled =
            _dbContext.EmailOutboxMessages.Local.Any(m => m.DeduplicationKey == deduplicationKey) ||
            await _dbContext.EmailOutboxMessages
                .AsNoTracking()
                .AnyAsync(m => m.DeduplicationKey == deduplicationKey, ct);

        if (alreadyScheduled)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var snapshot = new ReservationEmailSnapshot(
            request.ReservationId,
            _options.Brevo.SenderName,
            timeZoneId,
            EmailDeliveryPolicy.Truncate(customer.DisplayName?.Trim(), 200) ?? string.Empty,
            table.Name,
            table.ZoneName,
            startAtUtc,
            endAtUtc,
            request.PartySize,
            gameTitle,
            request.IsCopyGuaranteed && !string.IsNullOrWhiteSpace(gameTitle));

        var message = new EmailOutboxMessage
        {
            ReservationId = request.ReservationId,
            DeduplicationKey = deduplicationKey,
            RecipientEmail = customer.Email!.Trim(),
            RecipientName = EmailDeliveryPolicy.Truncate(customer.DisplayName?.Trim(), 200) ?? string.Empty,
            TemplateKey = templateKey,
            TemplateVersion = 1,
            TemplateDataJson = JsonSerializer.Serialize(snapshot, EmailNotificationJson.Options),
            Status = EmailOutboxStatus.Pending,
            AttemptCount = 0,
            NextAttemptAt = now,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now.AddHours(Math.Max(1, _options.Outbox.MessageTtlHours))
        };

        _dbContext.EmailOutboxMessages.Add(message);
    }

    private static DateTime NormalizeToUtc(DateTime value, TimeZoneInfo timeZone)
    {
        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), timeZone)
        };
    }
}
