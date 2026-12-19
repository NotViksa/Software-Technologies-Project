using System.Text.RegularExpressions;

namespace BoardGameCafe.Web.Infrastructure.Email;

public enum BrevoDeliveryOutcome
{
    Success,
    TransientFailure,
    PermanentFailure,
    ConfigurationFailure
}

public sealed record BrevoEmailMessage(
    string ToEmail,
    string ToName,
    string Subject,
    string HtmlBody,
    string TextBody);

public sealed record BrevoEmailResult(
    BrevoDeliveryOutcome Outcome,
    string? MessageId = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    TimeSpan? RetryAfter = null);

public static class EmailOutboxErrorCodes
{
    public const string Expired = "expired";
    public const string AttemptsExhausted = "attempts-exhausted";
    public const string LeaseExpired = "lease-expired";
    public const string TemplateNotFound = "template-not-found";
    public const string TemplateDataInvalid = "template-data-invalid";
    public const string TemplateRenderFailed = "template-render-failed";
    public const string ConfigurationInvalid = "configuration-invalid";
    public const string Timeout = "timeout";
    public const string NetworkError = "network-error";
    public const string UnexpectedError = "unexpected-error";

    public static string HttpStatus(int statusCode) => $"http-{statusCode}";
}

public static class EmailDeliveryPolicy
{
    private static readonly Regex EmailPattern = new(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}",
        RegexOptions.Compiled);
    private static readonly Regex WhitespacePattern = new(@"\s+", RegexOptions.Compiled);

    public static BrevoDeliveryOutcome ClassifyStatus(int statusCode)
    {
        if (statusCode is >= 200 and < 300)
        {
            return BrevoDeliveryOutcome.Success;
        }

        if (statusCode is 401 or 403)
        {
            return BrevoDeliveryOutcome.ConfigurationFailure;
        }

        if (statusCode is 408 or 429 || statusCode >= 500)
        {
            return BrevoDeliveryOutcome.TransientFailure;
        }

        return BrevoDeliveryOutcome.PermanentFailure;
    }

    public static TimeSpan ComputeBackoff(int completedAttempts, OutboxOptions options, double jitterSample)
    {
        var delays = options.RetryDelaysSeconds is { Length: > 0 } ? options.RetryDelaysSeconds : [60];
        var index = Math.Clamp(completedAttempts - 1, 0, delays.Length - 1);
        var baseSeconds = Math.Max(0, delays[index]);
        var jitterRatio = Math.Clamp(options.RetryJitterRatio, 0, 1);
        var sample = Math.Clamp(jitterSample, 0, 1);
        var factor = 1 + ((sample * 2) - 1) * jitterRatio;
        return TimeSpan.FromSeconds(baseSeconds * factor);
    }

    public static string? SanitizeMessage(string? message, string? secret, int maxLength = 500)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        var sanitized = message.Replace("\r", " ").Replace("\n", " ");
        if (!string.IsNullOrEmpty(secret))
        {
            sanitized = sanitized.Replace(secret, "[redacted]", StringComparison.Ordinal);
        }

        sanitized = EmailPattern.Replace(sanitized, "[redacted-email]");
        sanitized = WhitespacePattern.Replace(sanitized, " ").Trim();
        return Truncate(sanitized, maxLength);
    }

    public static string? Truncate(string? value, int maxLength)
    {
        if (value is null || value.Length <= maxLength)
        {
            return value;
        }

        if (maxLength <= 3)
        {
            return value[..maxLength];
        }

        return value[..(maxLength - 3)] + "...";
    }
}
