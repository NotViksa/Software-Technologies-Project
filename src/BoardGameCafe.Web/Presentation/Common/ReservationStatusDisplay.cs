using BoardGameCafe.Web.Domain.Enums;

namespace BoardGameCafe.Web.Presentation.Common;

public static class ReservationStatusDisplay
{
    public static string Label(ReservationStatus status) => status switch
    {
        ReservationStatus.Pending => "Чака потвърждение",
        ReservationStatus.Confirmed => "Потвърдена",
        ReservationStatus.CheckedIn => "Настанена",
        ReservationStatus.InSession => "В сесия",
        ReservationStatus.Completed => "Приключена",
        ReservationStatus.Overdue => "Просрочена",
        ReservationStatus.Cancelled => "Отменена",
        ReservationStatus.NoShow => "Не се яви",
        _ => status.ToString()
    };

    public static string BadgeClass(ReservationStatus status) => status switch
    {
        ReservationStatus.Pending => "badge--pending",
        ReservationStatus.Confirmed => "badge--confirmed",
        ReservationStatus.CheckedIn => "badge--info",
        ReservationStatus.InSession => "badge--confirmed",
        ReservationStatus.Overdue => "badge--overdue",
        ReservationStatus.Cancelled => "badge--cancelled",
        ReservationStatus.Completed => "badge--neutral",
        _ => "badge--muted"
    };
}
