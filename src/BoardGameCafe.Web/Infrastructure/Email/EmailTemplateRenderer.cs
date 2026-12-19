using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BoardGameCafe.Web.Application.Dtos;

namespace BoardGameCafe.Web.Infrastructure.Email;

public sealed record RenderedEmail(string Subject, string HtmlBody, string TextBody);

public sealed class EmailTemplateException : Exception
{
    public string Code { get; }

    public EmailTemplateException(string code, string message)
        : base(message)
    {
        Code = code;
    }
}

public sealed class EmailTemplateRenderer
{
    private static readonly CultureInfo BulgarianCulture = CultureInfo.GetCultureInfo("bg-BG");
    private static readonly Regex TokenPattern = new(@"\{\{([A-Za-z][A-Za-z0-9]*)\}\}", RegexOptions.Compiled);

    private static readonly Dictionary<string, TemplateDefinition> Definitions = new(StringComparer.Ordinal)
    {
        ["reservation-created"] = new("ReservationCreated", "Получена заявка за резервация №{{ReservationNumber}}"),
        ["reservation-confirmed"] = new("ReservationConfirmed", "Потвърдена резервация №{{ReservationNumber}}"),
        ["reservation-cancelled"] = new("ReservationCancelled", "Отменена резервация №{{ReservationNumber}}")
    };

    public RenderedEmail Render(string templateKey, int templateVersion, string templateDataJson)
    {
        if (templateVersion != 1 ||
            string.IsNullOrWhiteSpace(templateKey) ||
            !Definitions.TryGetValue(templateKey, out var definition))
        {
            throw new EmailTemplateException(
                "template-not-found",
                $"Email template '{templateKey}' version {templateVersion} was not found.");
        }

        ReservationEmailSnapshot? snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize<ReservationEmailSnapshot>(
                templateDataJson,
                EmailNotificationJson.Options);
        }
        catch (JsonException)
        {
            throw new EmailTemplateException(
                "template-data-invalid",
                $"Email template data for '{templateKey}' version {templateVersion} is not valid JSON.");
        }

        if (snapshot is null)
        {
            throw new EmailTemplateException(
                "template-data-invalid",
                $"Email template data for '{templateKey}' version {templateVersion} is empty.");
        }

        DateTime localStart;
        DateTime localEnd;
        try
        {
            var timeZone = TimeZoneInfo.FindSystemTimeZoneById(snapshot.TimeZoneId);
            localStart = TimeZoneInfo.ConvertTimeFromUtc(
                DateTime.SpecifyKind(snapshot.StartAtUtc, DateTimeKind.Utc),
                timeZone);
            localEnd = TimeZoneInfo.ConvertTimeFromUtc(
                DateTime.SpecifyKind(snapshot.EndAtUtc, DateTimeKind.Utc),
                timeZone);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new EmailTemplateException(
                "template-data-invalid",
                $"Email snapshot for '{templateKey}' version {templateVersion} has an unknown time zone.");
        }

        var hasGame = !string.IsNullOrWhiteSpace(snapshot.GameTitle);
        var guaranteeNote = string.Empty;
        if (hasGame)
        {
            guaranteeNote = snapshot.IsCopyGuaranteed
                ? " — гарантиран екземпляр"
                : " — екземплярът не е гарантиран";
        }

        var reservationNumber = snapshot.ReservationId.ToString("N")[..8].ToUpperInvariant();
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CustomerName"] = string.IsNullOrWhiteSpace(snapshot.CustomerName) ? "клиент" : snapshot.CustomerName,
            ["CafeName"] = snapshot.CafeName ?? string.Empty,
            ["ReservationNumber"] = reservationNumber,
            ["TableName"] = snapshot.TableName ?? string.Empty,
            ["ZoneName"] = snapshot.ZoneName ?? string.Empty,
            ["Date"] = localStart.ToString("dd.MM.yyyy 'г.'", BulgarianCulture),
            ["StartTime"] = localStart.ToString("HH:mm", BulgarianCulture),
            ["EndTime"] = localEnd.ToString("HH:mm", BulgarianCulture),
            ["PartySize"] = snapshot.PartySize.ToString(CultureInfo.InvariantCulture),
            ["GameTitle"] = snapshot.GameTitle ?? string.Empty,
            ["GuaranteeNote"] = guaranteeNote
        };
        var sections = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["HasGame"] = hasGame
        };

        var htmlTemplate = LoadTemplate(definition.ResourceName, "html");
        var textTemplate = LoadTemplate(definition.ResourceName, "txt");
        var subjectTemplate = LoadSubject(templateKey, templateVersion);

        var subject = ReplaceTokens(ApplySections(subjectTemplate, sections), values, encodeHtml: false);
        var htmlBody = ReplaceTokens(ApplySections(htmlTemplate, sections), values, encodeHtml: true);
        var textBody = ReplaceTokens(ApplySections(textTemplate, sections), values, encodeHtml: false);

        return new RenderedEmail(subject, htmlBody, textBody);
    }

    private static string LoadSubject(string templateKey, int templateVersion)
    {
        if (!Definitions.TryGetValue(templateKey, out var definition) || templateVersion != 1)
        {
            throw new EmailTemplateException(
                "template-not-found",
                $"Email template '{templateKey}' version {templateVersion} was not found.");
        }

        return definition.SubjectTemplate;
    }

    private static string LoadTemplate(string resourceName, string extension)
    {
        var fullName = $"{typeof(EmailTemplateRenderer).Namespace}.Templates.{resourceName}.{extension}";
        var assembly = typeof(EmailTemplateRenderer).Assembly;
        using var stream = assembly.GetManifestResourceStream(fullName);
        if (stream is null)
        {
            throw new EmailTemplateException(
                "template-not-found",
                $"Embedded email template resource '{resourceName}.{extension}' was not found.");
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string ApplySections(string template, IReadOnlyDictionary<string, bool> sections)
    {
        var result = template;
        foreach (var (name, enabled) in sections)
        {
            var escapedName = Regex.Escape(name);
            var openToken = @"\{\{#" + escapedName + @"\}\}";
            var closeToken = @"\{\{/" + escapedName + @"\}\}";
            var positivePattern = openToken + @"([\s\S]*?)" + closeToken;
            var negativePattern = @"\{\{\^" + escapedName + @"\}\}([\s\S]*?)\{\{/" + escapedName + @"\}\}";

            result = Regex.Replace(result, positivePattern, match => enabled ? match.Groups[1].Value : string.Empty);
            result = Regex.Replace(result, negativePattern, match => enabled ? string.Empty : match.Groups[1].Value);
        }

        return result;
    }

    private static string ReplaceTokens(
        string template,
        IReadOnlyDictionary<string, string> values,
        bool encodeHtml)
    {
        return TokenPattern.Replace(template, match =>
        {
            var token = match.Groups[1].Value;
            if (!values.TryGetValue(token, out var value))
            {
                throw new EmailTemplateException(
                    "template-render-failed",
                    $"Email template token '{token}' has no value.");
            }

            return encodeHtml ? WebUtility.HtmlEncode(value) : value;
        });
    }

    private sealed record TemplateDefinition(string ResourceName, string SubjectTemplate);
}
