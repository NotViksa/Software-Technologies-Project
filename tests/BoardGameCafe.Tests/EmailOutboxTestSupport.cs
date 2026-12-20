using System.Text.Json;
using BoardGameCafe.Web.Application.Dtos;
using BoardGameCafe.Web.Domain.Entities;
using BoardGameCafe.Web.Domain.Enums;
using BoardGameCafe.Web.Infrastructure.Email;
using BoardGameCafe.Web.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BoardGameCafe.Tests;

internal sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public FakeTimeProvider(DateTimeOffset utcNow)
    {
        _utcNow = utcNow;
    }

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void SetUtcNow(DateTimeOffset value) => _utcNow = value;

    public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
}

internal sealed record CapturedHttpRequest(
    HttpMethod Method,
    Uri? RequestUri,
    string? ApiKey,
    string? Accept,
    string? ContentType,
    string Body);

internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

    public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    {
        _responder = responder;
    }

    public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : this((request, _) => Task.FromResult(responder(request)))
    {
    }

    public List<CapturedHttpRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(ct);
        var apiKey = request.Headers.TryGetValues("api-key", out var values)
            ? string.Join(",", values)
            : null;
        Requests.Add(new CapturedHttpRequest(
            request.Method,
            request.RequestUri,
            apiKey,
            request.Headers.Accept.ToString(),
            request.Content?.Headers.ContentType?.ToString(),
            body));
        return await _responder(request, ct);
    }
}

internal sealed class StubBrevoEmailClient : IBrevoEmailClient
{
    public Func<BrevoEmailMessage, CancellationToken, Task<BrevoEmailResult>> Handler { get; set; } =
        (_, _) => Task.FromResult(new BrevoEmailResult(BrevoDeliveryOutcome.Success, MessageId: "brevo-message-id"));

    public List<BrevoEmailMessage> Sent { get; } = [];

    public async Task<BrevoEmailResult> SendAsync(BrevoEmailMessage message, CancellationToken ct)
    {
        Sent.Add(message);
        return await Handler(message, ct);
    }
}

internal sealed class RecordingLogger<T> : ILogger<T>
{
    public List<string> Messages { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        Messages.Add(formatter(state, exception));
    }
}

internal static class TestEmailOptions
{
    public const string ApiKey = "test-api-key-not-a-secret";

    public static EmailOptions Create(Action<EmailOptions>? configure = null)
    {
        var options = new EmailOptions
        {
            Brevo = new BrevoOptions
            {
                ApiKey = ApiKey,
                BaseUrl = "https://api.brevo.test/v3/",
                SenderEmail = "noreply@boardgamecafe.test",
                SenderName = "BoardGame Café",
                ReplyToEmail = ""
            },
            Outbox = new OutboxOptions
            {
                Enabled = true,
                BatchSize = 20,
                PollingIntervalSeconds = 10,
                HttpTimeoutSeconds = 15,
                LeaseSeconds = 120,
                MessageTtlHours = 24,
                MaxAttempts = 5,
                RetryDelaysSeconds = [60, 300, 900, 3600],
                RetryJitterRatio = 0.1,
                ConfigurationBackoffSeconds = 60,
                CleanupIntervalMinutes = 60,
                SentRetentionDays = 30,
                FailedRetentionDays = 90,
                TimeZoneId = "Europe/Sofia"
            }
        };
        configure?.Invoke(options);
        return options;
    }
}

internal static class TestEmailData
{
    public static readonly DateTime StartUtc = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
    public static readonly DateTime EndUtc = new(2026, 12, 5, 14, 0, 0, DateTimeKind.Utc);

    public static ReservationEmailSnapshot CreateSnapshot(
        Guid? reservationId = null,
        string customerName = "Test Customer",
        string? gameTitle = "Catan",
        bool isCopyGuaranteed = true)
    {
        return new ReservationEmailSnapshot(
            reservationId ?? Guid.NewGuid(),
            "BoardGame Café",
            "Europe/Sofia",
            customerName,
            "T1",
            "Main Hall",
            StartUtc,
            EndUtc,
            4,
            gameTitle,
            isCopyGuaranteed);
    }

    public static string SerializeSnapshot(ReservationEmailSnapshot? snapshot = null)
    {
        return JsonSerializer.Serialize(snapshot ?? CreateSnapshot(), EmailNotificationJson.Options);
    }

    public static EmailOutboxMessage CreatePending(DateTime nowUtc, Action<EmailOutboxMessage>? configure = null)
    {
        var id = Guid.NewGuid();
        var message = new EmailOutboxMessage
        {
            Id = id,
            ReservationId = Guid.NewGuid(),
            DeduplicationKey = $"test:{id:N}",
            RecipientEmail = "recipient@example.test",
            RecipientName = "Test Customer",
            TemplateKey = "reservation-created",
            TemplateVersion = 1,
            TemplateDataJson = SerializeSnapshot(),
            Status = EmailOutboxStatus.Pending,
            AttemptCount = 0,
            NextAttemptAt = nowUtc,
            CreatedAt = nowUtc,
            UpdatedAt = nowUtc,
            ExpiresAt = nowUtc.AddHours(24)
        };
        configure?.Invoke(message);
        return message;
    }

    public static EmailOutboxDispatcher CreateDispatcher(
        AppDbContext db,
        IBrevoEmailClient client,
        EmailOptions? options = null,
        TimeProvider? timeProvider = null,
        ILogger<EmailOutboxDispatcher>? logger = null)
    {
        return new EmailOutboxDispatcher(
            db,
            client,
            new EmailTemplateRenderer(),
            Options.Create(options ?? TestEmailOptions.Create()),
            timeProvider ?? TimeProvider.System,
            logger ?? NullLogger<EmailOutboxDispatcher>.Instance);
    }
}
