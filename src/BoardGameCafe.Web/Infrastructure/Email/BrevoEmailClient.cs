using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BoardGameCafe.Web.Infrastructure.Email;

public interface IBrevoEmailClient
{
    Task<BrevoEmailResult> SendAsync(BrevoEmailMessage message, CancellationToken ct);
}

public sealed class BrevoEmailClient : IBrevoEmailClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly EmailOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BrevoEmailClient> _logger;

    public BrevoEmailClient(
        HttpClient httpClient,
        IOptions<EmailOptions> options,
        TimeProvider timeProvider,
        ILogger<BrevoEmailClient> logger)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
        _httpClient.Timeout = TimeSpan.FromSeconds(Math.Max(1, _options.Outbox.HttpTimeoutSeconds));
    }

    public async Task<BrevoEmailResult> SendAsync(BrevoEmailMessage message, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var validationError = EmailOptionsValidator.ValidateForSending(_options);
        if (validationError is not null)
        {
            _logger.LogWarning(
                "Brevo email delivery is not configured: {ConfigurationError}",
                validationError);
            return new BrevoEmailResult(
                BrevoDeliveryOutcome.ConfigurationFailure,
                ErrorCode: EmailOutboxErrorCodes.ConfigurationInvalid,
                ErrorMessage: validationError);
        }

        var payload = new BrevoSendRequest
        {
            Sender = new BrevoContact(_options.Brevo.SenderEmail.Trim(), _options.Brevo.SenderName.Trim()),
            To = [new BrevoContact(message.ToEmail, message.ToName)],
            Subject = message.Subject,
            HtmlContent = message.HtmlBody,
            TextContent = message.TextBody,
            ReplyTo = string.IsNullOrWhiteSpace(_options.Brevo.ReplyToEmail)
                ? null
                : new BrevoContact(_options.Brevo.ReplyToEmail.Trim(), null)
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, BuildRequestUri());
        request.Headers.TryAddWithoutValidation("api-key", _options.Brevo.ApiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(
            JsonSerializer.Serialize(payload, JsonOptions),
            Encoding.UTF8,
            "application/json");

        try
        {
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                ct);
            var responseBody = await response.Content.ReadAsStringAsync(ct);
            var statusCode = (int)response.StatusCode;
            var outcome = EmailDeliveryPolicy.ClassifyStatus(statusCode);

            if (outcome == BrevoDeliveryOutcome.Success)
            {
                return new BrevoEmailResult(
                    outcome,
                    MessageId: ReadMessageId(responseBody),
                    ErrorCode: null,
                    ErrorMessage: null);
            }

            var (brevoCode, brevoMessage) = ReadBrevoError(responseBody);
            var errorCode = string.IsNullOrWhiteSpace(brevoCode)
                ? EmailOutboxErrorCodes.HttpStatus(statusCode)
                : EmailDeliveryPolicy.Truncate(brevoCode.Trim(), 64)!;
            var errorMessage = EmailDeliveryPolicy.SanitizeMessage(
                string.IsNullOrWhiteSpace(brevoMessage)
                    ? $"Brevo responded with HTTP {statusCode}."
                    : brevoMessage,
                _options.Brevo.ApiKey);
            var retryAfter = outcome == BrevoDeliveryOutcome.TransientFailure
                ? ReadRetryAfter(response)
                : null;

            _logger.LogWarning(
                "Brevo rejected an email request with HTTP {StatusCode} ({ErrorCode}).",
                statusCode,
                errorCode);
            return new BrevoEmailResult(outcome, ErrorCode: errorCode, ErrorMessage: errorMessage, RetryAfter: retryAfter);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Brevo email request timed out.");
            return new BrevoEmailResult(
                BrevoDeliveryOutcome.TransientFailure,
                ErrorCode: EmailOutboxErrorCodes.Timeout,
                ErrorMessage: "The Brevo request timed out.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            _logger.LogWarning("Brevo email request failed with a network error.");
            return new BrevoEmailResult(
                BrevoDeliveryOutcome.TransientFailure,
                ErrorCode: EmailOutboxErrorCodes.NetworkError,
                ErrorMessage: "The Brevo request failed because of a network error.");
        }
    }

    private Uri BuildRequestUri()
    {
        var baseUrl = _options.Brevo.BaseUrl.Trim();
        if (!baseUrl.EndsWith('/'))
        {
            baseUrl += "/";
        }

        return new Uri(new Uri(baseUrl, UriKind.Absolute), "smtp/email");
    }

    private string? ReadMessageId(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("messageId", out var messageIdElement) &&
                messageIdElement.ValueKind == JsonValueKind.String)
            {
                var value = messageIdElement.GetString();
                if (string.IsNullOrWhiteSpace(value))
                {
                    return null;
                }

                return EmailDeliveryPolicy.Truncate(value.Trim(), 128);
            }
        }
        catch (JsonException)
        {
            _logger.LogWarning("Brevo returned a success response without a readable JSON body.");
        }

        return null;
    }

    private static (string? Code, string? Message) ReadBrevoError(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return (null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            string? code = null;
            string? message = null;

            if (document.RootElement.TryGetProperty("code", out var codeElement))
            {
                code = codeElement.ValueKind switch
                {
                    JsonValueKind.String => codeElement.GetString(),
                    JsonValueKind.Number => codeElement.GetRawText(),
                    _ => null
                };
            }

            if (document.RootElement.TryGetProperty("message", out var messageElement) &&
                messageElement.ValueKind == JsonValueKind.String)
            {
                message = messageElement.GetString();
            }

            return (code, message);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private TimeSpan? ReadRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is null)
        {
            return null;
        }

        TimeSpan? delay = null;
        if (retryAfter.Delta.HasValue)
        {
            delay = retryAfter.Delta.Value;
        }
        else if (retryAfter.Date.HasValue)
        {
            delay = retryAfter.Date.Value - _timeProvider.GetUtcNow();
        }

        if (!delay.HasValue)
        {
            return null;
        }

        if (delay.Value < TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return delay.Value > TimeSpan.FromDays(7) ? TimeSpan.FromDays(7) : delay.Value;
    }

    private sealed class BrevoSendRequest
    {
        public required BrevoContact Sender { get; init; }
        public required List<BrevoContact> To { get; init; }
        public required string Subject { get; init; }
        public required string HtmlContent { get; init; }
        public required string TextContent { get; init; }
        public BrevoContact? ReplyTo { get; init; }
    }

    private sealed class BrevoContact
    {
        public BrevoContact(string email, string? name)
        {
            Email = email;
            Name = name;
        }

        public string Email { get; }
        public string? Name { get; }
    }
}
