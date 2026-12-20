using BoardGameCafe.Web.Application.Dtos;

namespace BoardGameCafe.Web.Application.Abstractions;

public interface IReservationEmailOutbox
{
    Task ScheduleAsync(ReservationEmailRequest request, CancellationToken ct = default);
}
