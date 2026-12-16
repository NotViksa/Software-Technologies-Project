using System.Globalization;
using BoardGameCafe.Web.Application.Abstractions;
using BoardGameCafe.Web.Application.Common;
using BoardGameCafe.Web.Application.Dtos;
using BoardGameCafe.Web.Domain.Enums;
using BoardGameCafe.Web.Infrastructure.Persistence;
using BoardGameCafe.Web.Presentation.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BoardGameCafe.Web.Presentation.Controllers;

public class ReservationsController : Controller
{
    private const int MaxBookingDaysAhead = 30;
    private const int MinPartySize = 1;
    private const int MaxPartySize = 12;
    private const int MinDurationMinutes = 60;

    private static readonly int[] DurationOptions = [60, 90, 120, 180, 240];

    private readonly AppDbContext _dbContext;
    private readonly IAvailabilityService _availabilityService;
    private readonly IBookingService _bookingService;
    private readonly ICurrentUserContext _currentUser;

    public ReservationsController(
        AppDbContext dbContext,
        IAvailabilityService availabilityService,
        IBookingService bookingService,
        ICurrentUserContext currentUser)
    {
        _dbContext = dbContext;
        _availabilityService = availabilityService;
        _bookingService = bookingService;
        _currentUser = currentUser;
    }

    [HttpGet]
    public async Task<IActionResult> Index(
        string? date,
        string? time,
        int? partySize,
        int? duration,
        Guid? gameId,
        CancellationToken ct)
    {
        var hours = await LoadCafeHoursAsync(ct);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var maxDate = today.AddDays(MaxBookingDaysAhead);
        var games = await LoadGameOptionsAsync(ct);

        var searched = !string.IsNullOrWhiteSpace(date)
            || !string.IsNullOrWhiteSpace(time)
            || partySize.HasValue
            || duration.HasValue
            || gameId.HasValue;

        var formDate = TryParseDate(date, out var parsedDate) ? parsedDate : today;
        if (formDate < today) formDate = today;
        if (formDate > maxDate) formDate = maxDate;
        if (!searched && DateTime.Now.TimeOfDay >= hours.Closing - TimeSpan.FromMinutes(MinDurationMinutes))
        {
            formDate = today.AddDays(1);
        }

        var formParty = partySize is >= MinPartySize and <= MaxPartySize ? partySize.Value : 2;
        var formDuration = duration.HasValue && DurationOptions.Contains(duration.Value) ? duration.Value : 120;
        var formTime = TryParseTime(time, out var parsedTime)
            ? parsedTime
            : DefaultStartTime(formDate, hours, today, formDuration);
        var formGameId = gameId.HasValue && games.Any(g => g.Id == gameId.Value) ? gameId : null;

        var errors = new List<string>();
        if (TempData["AvailabilityError"] is string flashError && !string.IsNullOrWhiteSpace(flashError))
        {
            errors.Add(flashError);
        }

        BookingRequest? request = null;
        if (searched)
        {
            var validation = ValidateBooking(date, time, partySize, duration, gameId, hours);
            if (!validation.IsValid)
            {
                errors.Add(validation.Error!);
            }
            else
            {
                var candidate = validation.Request!;
                var game = games.FirstOrDefault(g => g.Id == candidate.GameId);
                if (candidate.GameId.HasValue && game is null)
                {
                    errors.Add("Избраната игра не е налична.");
                }
                else if (game is not null && (candidate.PartySize < game.MinPlayers || candidate.PartySize > game.MaxPlayers))
                {
                    errors.Add($"Играта „{game.Title}“ е за {game.MinPlayers}–{game.MaxPlayers} играчи.");
                }
                else
                {
                    request = candidate;
                }
            }
        }

        var isAvailable = false;
        string? failureText = null;
        string? recommendedTableName = null;
        Guid? recommendedTableId = null;
        IReadOnlyList<AvailableTableDto> tables = [];
        IReadOnlyList<AvailabilitySlotViewModel> slots = [];

        if (request is not null)
        {
            var result = await _availabilityService.FindAsync(
                new AvailabilityRequest(request.StartAt, request.EndAt, request.PartySize, request.GameId), ct);

            isAvailable = result.IsAvailable;
            tables = result.AvailableTables;

            if (result.IsAvailable)
            {
                var recommendedTable = result.RecommendedTableId is { } recommendedId
                    ? tables.FirstOrDefault(t => t.TableId == recommendedId)
                    : null;
                recommendedTableName = recommendedTable?.TableName;
                recommendedTableId = recommendedTable?.TableId;
            }
            else
            {
                failureText = MapAvailabilityError(result.FailureCode);
            }

            slots = await BuildSlotsAsync(request, hours, ct);
        }

        return View(new AvailabilityPageViewModel
        {
            Date = formDate,
            TimeText = FormatTime(formTime.ToTimeSpan()),
            DurationMinutes = formDuration,
            PartySize = formParty,
            GameId = formGameId,
            Searched = searched,
            Error = errors.Count > 0 ? string.Join(" ", errors) : null,
            IsAvailable = isAvailable,
            FailureText = failureText,
            RecommendedTableName = recommendedTableName,
            RecommendedTableId = recommendedTableId,
            Games = games,
            Slots = slots,
            AvailableTables = tables,
            Zones = await LoadZonesAsync(ct),
            OpeningText = FormatTime(hours.Opening),
            ClosingText = FormatTime(hours.Closing),
            MinDateText = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            MaxDateText = maxDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        });
    }

    [Authorize]
    [HttpGet]
    public async Task<IActionResult> Create(
        string? date,
        string? time,
        int? partySize,
        int? duration,
        Guid? gameId,
        Guid? tableId,
        CancellationToken ct)
    {
        IActionResult BackToSearch() =>
            RedirectToAction(nameof(Index), new { date, time, partySize, duration, gameId });

        var hours = await LoadCafeHoursAsync(ct);
        var validation = ValidateBooking(date, time, partySize, duration, gameId, hours);
        if (!validation.IsValid)
        {
            TempData["AvailabilityError"] = validation.Error;
            return BackToSearch();
        }

        var request = validation.Request!;
        var game = await LoadGameOptionAsync(request.GameId, ct);
        if (request.GameId.HasValue && game is null)
        {
            TempData["AvailabilityError"] = "Избраната игра не е налична.";
            return BackToSearch();
        }

        if (game is not null && (request.PartySize < game.MinPlayers || request.PartySize > game.MaxPlayers))
        {
            TempData["AvailabilityError"] = $"Играта „{game.Title}“ е за {game.MinPlayers}–{game.MaxPlayers} играчи.";
            return BackToSearch();
        }

        var availability = await _availabilityService.FindAsync(
            new AvailabilityRequest(request.StartAt, request.EndAt, request.PartySize, request.GameId), ct);
        if (!availability.IsAvailable || availability.AvailableTables.Count == 0)
        {
            TempData["AvailabilityError"] = availability.IsAvailable
                ? "Няма свободна маса за избрания час."
                : MapAvailabilityError(availability.FailureCode);
            return BackToSearch();
        }

        var tables = availability.AvailableTables;
        var recommendedId = availability.RecommendedTableId is { } recId
            && tables.Any(t => t.TableId == recId)
                ? recId
                : (Guid?)null;
        var selectedId = tableId is { } requestedId && tables.Any(t => t.TableId == requestedId)
            ? requestedId
            : recommendedId ?? tables[0].TableId;

        return View(BuildFormModel(request, game, tables, selectedId, recommendedId));
    }

    [Authorize]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Confirm(ReservationFormInput input, CancellationToken ct)
    {
        var hours = await LoadCafeHoursAsync(ct);
        var validation = ValidateBooking(input.Date, input.Time, input.PartySize, input.Duration, input.GameId, hours);

        if (!validation.IsValid)
        {
            TempData["AvailabilityError"] = validation.Error;
            return RedirectToSearch(input);
        }

        var request = validation.Request!;
        var userId = _currentUser.UserId;
        if (!userId.HasValue)
        {
            return Challenge();
        }

        if (!input.TableId.HasValue)
        {
            TempData["AvailabilityError"] = "Изберете маса.";
            return RedirectToSearch(input);
        }

        var availability = await _availabilityService.FindAsync(
            new AvailabilityRequest(request.StartAt, request.EndAt, request.PartySize, request.GameId), ct);
        if (!availability.IsAvailable || !availability.AvailableTables.Any(t => t.TableId == input.TableId.Value))
        {
            TempData["AvailabilityError"] = "Избраната маса вече не е свободна. Изберете друга.";
            return RedirectToSearch(input);
        }

        var notes = string.IsNullOrWhiteSpace(input.Notes) ? null : input.Notes.Trim();
        if (notes is { Length: > 500 })
        {
            TempData["AvailabilityError"] = "Бележките могат да бъдат до 500 символа.";
            return RedirectToSearch(input);
        }

        var result = await _bookingService.CreateAsync(new CreateReservationCommand(
            CustomerUserId: userId.Value,
            StartAt: request.StartAt,
            EndAt: request.EndAt,
            PartySize: request.PartySize,
            GameId: request.GameId,
            PreferredTableId: input.TableId.Value,
            Notes: notes,
            CafeId: null), ct);

        if (result.IsFailure)
        {
            TempData["AvailabilityError"] = MapCreationError(result.ErrorCode);
            return RedirectToSearch(input);
        }

        TempData["ReservationMessage"] =
            $"Резервацията е създадена: {result.Value!.TableName}, {result.Value.StartAt:dd.MM.yyyy HH:mm}.";
        return RedirectToAction(nameof(My));
    }

    [Authorize]
    [HttpGet]
    public async Task<IActionResult> My(CancellationToken ct)
    {
        var userId = _currentUser.UserId;
        if (!userId.HasValue)
        {
            return Challenge();
        }

        var reservations = await _dbContext.Reservations
            .AsNoTracking()
            .Include(r => r.Table)
            .ThenInclude(t => t.Zone)
            .Include(r => r.Games)
            .ThenInclude(g => g.Game)
            .Where(r => r.CustomerUserId == userId.Value)
            .OrderByDescending(r => r.StartAt)
            .ToListAsync(ct);

        var now = DateTime.Now;
        var items = reservations.Select(r => new CustomerReservationViewModel
        {
            Id = r.Id,
            TableName = r.Table.Name,
            ZoneName = r.Table.Zone.Name,
            StartAt = r.StartAt,
            EndAt = r.EndAt,
            PartySize = r.PartySize,
            Status = r.Status,
            GameTitle = r.Games.Select(g => g.Game.Title).FirstOrDefault(),
            Notes = r.Notes,
            CanCancel = r.Status is ReservationStatus.Pending or ReservationStatus.Confirmed && r.EndAt > now
        }).ToList();

        return View(new MyReservationsViewModel
        {
            Reservations = items,
            Message = TempData["ReservationMessage"] as string,
            Error = TempData["ReservationError"] as string
        });
    }

    [Authorize]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(Guid id, CancellationToken ct)
    {
        var result = await _bookingService.CancelAsync(id, ct);
        if (result.IsFailure)
        {
            TempData["ReservationError"] = MapCancelError(result.ErrorCode);
        }
        else
        {
            TempData["ReservationMessage"] = "Резервацията е отменена.";
        }

        return RedirectToAction(nameof(My));
    }

    private IActionResult RedirectToSearch(ReservationFormInput input) =>
        RedirectToAction(nameof(Index), new
        {
            date = input.Date,
            time = input.Time,
            partySize = input.PartySize,
            duration = input.Duration,
            gameId = input.GameId
        });

    private async Task<CafeHours> LoadCafeHoursAsync(CancellationToken ct)
    {
        var cafe = await _dbContext.Cafes
            .AsNoTracking()
            .Where(c => c.IsActive)
            .OrderBy(c => c.Name)
            .FirstOrDefaultAsync(ct);

        return new CafeHours(
            cafe?.OpeningTime ?? new TimeSpan(10, 0, 0),
            cafe?.ClosingTime ?? new TimeSpan(23, 0, 0));
    }

    private async Task<IReadOnlyList<GameOptionViewModel>> LoadGameOptionsAsync(CancellationToken ct) =>
        await _dbContext.Games
            .AsNoTracking()
            .Where(g => g.IsActive)
            .OrderBy(g => g.Title)
            .Select(g => new GameOptionViewModel(g.Id, g.Title, g.MinPlayers, g.MaxPlayers))
            .ToListAsync(ct);

    private async Task<GameOptionViewModel?> LoadGameOptionAsync(Guid? gameId, CancellationToken ct)
    {
        if (!gameId.HasValue)
        {
            return null;
        }

        return await _dbContext.Games
            .AsNoTracking()
            .Where(g => g.Id == gameId.Value && g.IsActive)
            .Select(g => new GameOptionViewModel(g.Id, g.Title, g.MinPlayers, g.MaxPlayers))
            .FirstOrDefaultAsync(ct);
    }

    private async Task<IReadOnlyList<ZoneTablesViewModel>> LoadZonesAsync(CancellationToken ct)
    {
        var zones = await _dbContext.Zones
            .AsNoTracking()
            .Include(z => z.Tables)
            .Where(z => z.IsActive)
            .OrderBy(z => z.Name)
            .ToListAsync(ct);

        return zones.Select(z => new ZoneTablesViewModel(
            z.Name,
            z.Description,
            z.Tables
                .Where(t => t.IsActive)
                .OrderBy(t => t.Capacity)
                .ThenBy(t => t.Name)
                .Select(t => new TableInfoViewModel(t.Name, t.Capacity))
                .ToList()))
            .ToList();
    }

    private async Task<IReadOnlyList<AvailabilitySlotViewModel>> BuildSlotsAsync(
        BookingRequest request,
        CafeHours hours,
        CancellationToken ct)
    {
        var slots = new List<AvailabilitySlotViewModel>();
        var now = DateTime.Now;
        var firstHour = TimeSpan.FromHours(Math.Ceiling(hours.Opening.TotalHours));

        for (var offset = firstHour; offset + TimeSpan.FromMinutes(request.Duration) <= hours.Closing; offset += TimeSpan.FromHours(1))
        {
            var startAt = request.Date.ToDateTime(TimeOnly.FromTimeSpan(offset));
            if (startAt <= now)
            {
                continue;
            }

            var result = await _availabilityService.FindAsync(
                new AvailabilityRequest(
                    startAt,
                    startAt.AddMinutes(request.Duration),
                    request.PartySize,
                    request.GameId),
                ct);

            slots.Add(new AvailabilitySlotViewModel(FormatTime(offset), result.IsAvailable));
        }

        return slots;
    }

    private static BookingValidation ValidateBooking(
        string? dateText,
        string? timeText,
        int? partySize,
        int? duration,
        Guid? gameId,
        CafeHours hours)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var maxDate = today.AddDays(MaxBookingDaysAhead);

        if (!TryParseDate(dateText, out var date))
        {
            return BookingValidation.Fail("Изберете валидна дата.");
        }

        if (date < today || date > maxDate)
        {
            return BookingValidation.Fail(
                $"Изберете дата между {today:dd.MM.yyyy} и {maxDate:dd.MM.yyyy}.");
        }

        if (!TryParseTime(timeText, out var time))
        {
            return BookingValidation.Fail("Изберете валиден начален час.");
        }

        if (partySize is null || partySize < MinPartySize || partySize > MaxPartySize)
        {
            return BookingValidation.Fail(
                $"Броят гости трябва да е между {MinPartySize} и {MaxPartySize}.");
        }

        if (duration is null || !DurationOptions.Contains(duration.Value))
        {
            return BookingValidation.Fail("Изберете валидна продължителност.");
        }

        var startAt = date.ToDateTime(time);
        var endAt = startAt.AddMinutes(duration.Value);

        if (startAt < DateTime.Now)
        {
            return BookingValidation.Fail("Началният час трябва да е в бъдещето.");
        }

        if (time.ToTimeSpan() < hours.Opening || endAt.Date != startAt.Date || endAt.TimeOfDay > hours.Closing)
        {
            return BookingValidation.Fail(
                $"Работното време е {FormatTime(hours.Opening)}–{FormatTime(hours.Closing)}.");
        }

        return BookingValidation.Ok(new BookingRequest(date, time, duration.Value, partySize.Value, gameId));
    }

    private static ReservationFormViewModel BuildFormModel(
        BookingRequest request,
        GameOptionViewModel? game,
        IReadOnlyList<AvailableTableDto> tables,
        Guid selectedTableId,
        Guid? recommendedTableId) => new()
        {
            Date = request.Date,
            TimeText = FormatTime(request.Time.ToTimeSpan()),
            DurationMinutes = request.Duration,
            PartySize = request.PartySize,
            GameId = request.GameId,
            GameTitle = game?.Title,
            EndAt = request.EndAt,
            AvailableTables = tables,
            SelectedTableId = selectedTableId,
            RecommendedTableId = recommendedTableId
        };

    private static TimeOnly DefaultStartTime(DateOnly date, CafeHours hours, DateOnly today, int duration)
    {
        if (date > today)
        {
            return new TimeOnly(18, 0);
        }

        var now = DateTime.Now;
        var opening = hours.Opening;
        var latest = hours.Closing - TimeSpan.FromMinutes(duration);
        if (latest < opening) latest = opening;

        var candidate = new TimeSpan(now.Hour, 0, 0)
            .Add(TimeSpan.FromMinutes(((now.Minute / 30) + 1) * 30));
        if (candidate < opening) candidate = opening;
        if (candidate > latest) candidate = latest;

        return TimeOnly.FromTimeSpan(candidate);
    }

    private static string MapAvailabilityError(string? code) => code switch
    {
        ErrorCodes.ValidationError =>
            "Избраният интервал е извън работното време или играта не поддържа този брой играчи.",
        ErrorCodes.NotFound => "Избраната игра не е налична.",
        ErrorCodes.CopyNotAvailable =>
            "Няма свободно копие от избраната игра за този час. Опитайте друг час или без конкретна игра.",
        ErrorCodes.ReservationConflict =>
            "Няма свободна маса за избрания час. Опитайте друг час или по-малка компания.",
        _ => "Няма свободна маса за избрания час."
    };

    private static string MapCreationError(string? code) => code switch
    {
        ErrorCodes.ValidationError =>
            "Данните за резервацията са невалидни. Проверете часа, продължителността и броя гости.",
        ErrorCodes.NotFound => "Избраната игра не е налична.",
        ErrorCodes.ReservationConflict => "Този час или маса току-що беше зает. Изберете друг свободен час или маса.",
        ErrorCodes.CopyNotAvailable => "Няма свободно копие от избраната игра за този час.",
        ErrorCodes.Forbidden => "Нямате права за тази операция.",
        _ => "Резервацията не беше създадена. Опитайте отново."
    };

    private static string MapCancelError(string? code) => code switch
    {
        ErrorCodes.NotFound => "Резервацията не е намерена.",
        ErrorCodes.Forbidden => "Не можете да отмените чужда резервация.",
        ErrorCodes.InvalidStateTransition => "Тази резервация вече не може да бъде отменена.",
        _ => "Резервацията не беше отменена. Опитайте отново."
    };

    private static bool TryParseDate(string? text, out DateOnly date) =>
        DateOnly.TryParseExact(
            text?.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out date);

    private static bool TryParseTime(string? text, out TimeOnly time)
    {
        time = default;
        var value = text?.Trim();
        return !string.IsNullOrEmpty(value)
            && TimeOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
    }

    private static string FormatTime(TimeSpan time) => time.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

    private sealed record CafeHours(TimeSpan Opening, TimeSpan Closing);

    private sealed record BookingRequest(DateOnly Date, TimeOnly Time, int Duration, int PartySize, Guid? GameId)
    {
        public DateTime StartAt => Date.ToDateTime(Time);

        public DateTime EndAt => StartAt.AddMinutes(Duration);
    }

    private sealed record BookingValidation(BookingRequest? Request, string? Error)
    {
        public bool IsValid => Request is not null;

        public static BookingValidation Ok(BookingRequest request) => new(request, null);

        public static BookingValidation Fail(string error) => new(null, error);
    }
}
