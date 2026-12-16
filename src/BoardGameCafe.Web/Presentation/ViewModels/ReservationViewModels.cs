using BoardGameCafe.Web.Application.Dtos;
using BoardGameCafe.Web.Domain.Enums;

namespace BoardGameCafe.Web.Presentation.ViewModels;

public class AvailabilityPageViewModel
{
    public DateOnly Date { get; init; }
    public string TimeText { get; init; } = "18:00";
    public int DurationMinutes { get; init; } = 120;
    public int PartySize { get; init; } = 2;
    public Guid? GameId { get; init; }
    public bool Searched { get; init; }
    public string? Error { get; init; }
    public bool IsAvailable { get; init; }
    public string? FailureText { get; init; }
    public string? RecommendedTableName { get; init; }
    public Guid? RecommendedTableId { get; init; }
    public IReadOnlyList<GameOptionViewModel> Games { get; init; } = [];
    public IReadOnlyList<AvailabilitySlotViewModel> Slots { get; init; } = [];
    public IReadOnlyList<AvailableTableDto> AvailableTables { get; init; } = [];
    public IReadOnlyList<ZoneTablesViewModel> Zones { get; init; } = [];
    public string OpeningText { get; init; } = "10:00";
    public string ClosingText { get; init; } = "23:00";
    public string MinDateText { get; init; } = "";
    public string MaxDateText { get; init; } = "";
}

public record GameOptionViewModel(Guid Id, string Title, int MinPlayers, int MaxPlayers);

public record AvailabilitySlotViewModel(string Label, bool IsAvailable);

public record ZoneTablesViewModel(string Name, string Description, IReadOnlyList<TableInfoViewModel> Tables);

public record TableInfoViewModel(string Name, int Capacity);

public class ReservationFormViewModel
{
    public DateOnly Date { get; init; }
    public string TimeText { get; init; } = "";
    public int DurationMinutes { get; init; }
    public int PartySize { get; init; }
    public Guid? GameId { get; init; }
    public string? GameTitle { get; init; }
    public DateTime EndAt { get; init; }
    public IReadOnlyList<AvailableTableDto> AvailableTables { get; init; } = [];
    public Guid SelectedTableId { get; init; }
    public Guid? RecommendedTableId { get; init; }
}

public class ReservationFormInput
{
    public string? Date { get; set; }
    public string? Time { get; set; }
    public int Duration { get; set; }
    public int PartySize { get; set; }
    public Guid? GameId { get; set; }
    public Guid? TableId { get; set; }
    public string? Notes { get; set; }
}

public class MyReservationsViewModel
{
    public IReadOnlyList<CustomerReservationViewModel> Reservations { get; init; } = [];
    public string? Message { get; init; }
    public string? Error { get; init; }
}

public class CustomerReservationViewModel
{
    public Guid Id { get; init; }
    public string TableName { get; init; } = "";
    public string ZoneName { get; init; } = "";
    public DateTime StartAt { get; init; }
    public DateTime EndAt { get; init; }
    public int PartySize { get; init; }
    public ReservationStatus Status { get; init; }
    public string? GameTitle { get; init; }
    public string Notes { get; init; } = "";
    public bool CanCancel { get; init; }
}
