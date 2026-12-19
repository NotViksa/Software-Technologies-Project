using System.Net.Mail;

namespace BoardGameCafe.Web.Infrastructure.Email;

public sealed class EmailOptions
{
    public const string SectionName = "Email";

    public BrevoOptions Brevo { get; set; } = new();
    public OutboxOptions Outbox { get; set; } = new();
}

public sealed class BrevoOptions
{
    public string ApiKey { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://api.brevo.com/v3/";
    public string SenderEmail { get; set; } = string.Empty;
    public string SenderName { get; set; } = string.Empty;
    public string? ReplyToEmail { get; set; }
}

public sealed class OutboxOptions
{
    public bool Enabled { get; set; }
    public int BatchSize { get; set; } = 20;
    public int PollingIntervalSeconds { get; set; } = 10;
    public int HttpTimeoutSeconds { get; set; } = 15;
    public int LeaseSeconds { get; set; } = 120;
    public int MessageTtlHours { get; set; } = 24;
    public int MaxAttempts { get; set; } = 5;
    public int[] RetryDelaysSeconds { get; set; } = [60, 300, 900, 3600];
    public double RetryJitterRatio { get; set; } = 0.1;
    public int ConfigurationBackoffSeconds { get; set; } = 60;
    public int CleanupIntervalMinutes { get; set; } = 60;
    public int SentRetentionDays { get; set; } = 30;
    public int FailedRetentionDays { get; set; } = 90;
    public string TimeZoneId { get; set; } = "Europe/Sofia";
}

public static class EmailOptionsValidator
{
    public static string? ValidateForSending(EmailOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Brevo.ApiKey))
        {
            return "Email:Brevo:ApiKey is not configured.";
        }

        if (!IsValidEmail(options.Brevo.SenderEmail))
        {
            return "Email:Brevo:SenderEmail is not a valid email address.";
        }

        if (string.IsNullOrWhiteSpace(options.Brevo.SenderName))
        {
            return "Email:Brevo:SenderName is not configured.";
        }

        if (!string.IsNullOrWhiteSpace(options.Brevo.ReplyToEmail) && !IsValidEmail(options.Brevo.ReplyToEmail))
        {
            return "Email:Brevo:ReplyToEmail is not a valid email address.";
        }

        if (!Uri.TryCreate(options.Brevo.BaseUrl, UriKind.Absolute, out var baseUri) ||
            !string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return "Email:Brevo:BaseUrl must be an absolute HTTPS URL.";
        }

        var outbox = options.Outbox;
        if (outbox.HttpTimeoutSeconds <= 0)
        {
            return "Email:Outbox:HttpTimeoutSeconds must be greater than zero.";
        }

        if (outbox.LeaseSeconds <= outbox.HttpTimeoutSeconds)
        {
            return "Email:Outbox:LeaseSeconds must be greater than Email:Outbox:HttpTimeoutSeconds.";
        }

        if (outbox.MaxAttempts < 1)
        {
            return "Email:Outbox:MaxAttempts must be at least 1.";
        }

        if (outbox.BatchSize < 1)
        {
            return "Email:Outbox:BatchSize must be at least 1.";
        }

        if (outbox.PollingIntervalSeconds < 1)
        {
            return "Email:Outbox:PollingIntervalSeconds must be at least 1.";
        }

        if (outbox.MessageTtlHours < 1)
        {
            return "Email:Outbox:MessageTtlHours must be at least 1.";
        }

        if (outbox.RetryJitterRatio < 0 || outbox.RetryJitterRatio > 1)
        {
            return "Email:Outbox:RetryJitterRatio must be between 0 and 1.";
        }

        if ((outbox.RetryDelaysSeconds ?? []).Any(delay => delay < 0))
        {
            return "Email:Outbox:RetryDelaysSeconds cannot contain negative values.";
        }

        if (outbox.ConfigurationBackoffSeconds < 1)
        {
            return "Email:Outbox:ConfigurationBackoffSeconds must be at least 1.";
        }

        if (outbox.CleanupIntervalMinutes < 1)
        {
            return "Email:Outbox:CleanupIntervalMinutes must be at least 1.";
        }

        if (outbox.SentRetentionDays < 1 || outbox.FailedRetentionDays < 1)
        {
            return "Email:Outbox storage retention periods must be at least 1 day.";
        }

        if (string.IsNullOrWhiteSpace(outbox.TimeZoneId) ||
            !TimeZoneInfo.TryFindSystemTimeZoneById(outbox.TimeZoneId, out _))
        {
            return "Email:Outbox:TimeZoneId is not a known time zone.";
        }

        return null;
    }

    public static bool IsValidEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return false;
        }

        var trimmed = email.Trim();
        return trimmed.Length <= 256 &&
               MailAddress.TryCreate(trimmed, out var parsed) &&
               string.Equals(parsed.Address, trimmed, StringComparison.OrdinalIgnoreCase);
    }
}
