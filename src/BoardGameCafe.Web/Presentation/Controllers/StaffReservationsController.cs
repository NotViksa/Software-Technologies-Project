using BoardGameCafe.Web.Application.Abstractions;
using BoardGameCafe.Web.Application.Common;
using BoardGameCafe.Web.Domain.Enums;
using BoardGameCafe.Web.Presentation.Common;
using BoardGameCafe.Web.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BoardGameCafe.Web.Presentation.Controllers;

[Authorize(Roles = Roles.Staff)]
public class StaffReservationsController : Controller
{
    private readonly AppDbContext _db;
    private readonly IBookingService _bookingService;

    public StaffReservationsController(AppDbContext db, IBookingService bookingService)
    {
        _db = db;
        _bookingService = bookingService;
    }

    [HttpGet]
    public async Task<IActionResult> Index(
        CancellationToken ct)
    {
        ViewData["StaffReservationMessage"] = TempData["StaffReservationMessage"];
        ViewData["StaffReservationError"] = TempData["StaffReservationError"];

        var reservations = await _db.Reservations
            .AsNoTracking()
            .Include(x => x.Customer)
            .Include(x => x.Table)
            .ThenInclude(x => x.Zone)
            .Include(x => x.Games)
            .ThenInclude(x => x.Game)
            .ToListAsync(ct);

        return View(reservations);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangeStatus(
        Guid id,
        ReservationStatus status,
        CancellationToken ct)
    {
        var result = await _bookingService.ChangeStatusAsync(id, status, ct);
        if (result.IsFailure)
        {
            TempData["StaffReservationError"] = MapStatusError(result.ErrorCode);
        }
        else
        {
            TempData["StaffReservationMessage"] = $"Резервацията е обновена: {ReservationStatusDisplay.Label(status)}.";
        }

        return RedirectToAction(nameof(Index));
    }

    private static string MapStatusError(string? code) => code switch
    {
        ErrorCodes.NotFound => "Резервацията не е намерена.",
        ErrorCodes.Forbidden => "Нямате права за тази операция.",
        ErrorCodes.InvalidStateTransition => "Тази резервация вече е в различно състояние. Опреснете страницата.",
        ErrorCodes.ReservationConflict => "Резервацията е променена от друг. Опреснете страницата.",
        _ => "Резервацията не беше обновена. Опитайте отново."
    };
}
