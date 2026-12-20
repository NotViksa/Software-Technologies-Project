using System.Text.Json;

namespace BoardGameCafe.Web.Application.Dtos;

public enum ReservationEmailEvent
{
    Created,
    Confirmed,
    Cancelled
}

public sealed record ReservationEmailRequest(
    Guid ReservationId,
    ReservationEmailEvent Event,
    Guid CustomerUserId,
    Guid TableId,
    DateTime StartAt,
    DateTime EndAt,
    int PartySize,
    Guid? GameId,
    bool IsCopyGuaranteed);

public sealed record ReservationEmailSnapshot(
    Guid ReservationId,
    string CafeName,
    string TimeZoneId,
    string CustomerName,
    string TableName,
    string ZoneName,
    DateTime StartAtUtc,
    DateTime EndAtUtc,
    int PartySize,
    string? GameTitle,
    bool IsCopyGuaranteed);

public static class EmailNotificationJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web);
}
