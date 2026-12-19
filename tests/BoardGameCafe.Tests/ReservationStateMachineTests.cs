using BoardGameCafe.Web.Application.Common;
using BoardGameCafe.Web.Domain.Enums;
using BoardGameCafe.Web.Domain.Rules;

namespace BoardGameCafe.Tests;

public class ReservationStateMachineTests
{
    [Theory]
    [InlineData(ReservationStatus.Pending, ReservationStatus.Confirmed, true)]
    [InlineData(ReservationStatus.Pending, ReservationStatus.Cancelled, false)]
    [InlineData(ReservationStatus.Confirmed, ReservationStatus.Cancelled, false)]
    [InlineData(ReservationStatus.Confirmed, ReservationStatus.CheckedIn, true)]
    [InlineData(ReservationStatus.Confirmed, ReservationStatus.NoShow, true)]
    [InlineData(ReservationStatus.CheckedIn, ReservationStatus.InSession, true)]
    [InlineData(ReservationStatus.InSession, ReservationStatus.Completed, true)]
    [InlineData(ReservationStatus.InSession, ReservationStatus.Overdue, true)]
    [InlineData(ReservationStatus.Overdue, ReservationStatus.Completed, true)]
    public void ValidateTransition_ValidTransitions_ReturnsSuccess(ReservationStatus current, ReservationStatus next, bool isStaff)
    {
        var result = ReservationStateMachine.ValidateTransition(current, next, isStaff);
        
        Assert.True(result.IsSuccess);
        Assert.Null(result.ErrorCode);
    }
    
    [Theory]
    [InlineData(ReservationStatus.Confirmed, ReservationStatus.CheckedIn, false)] // Customer cannot check in
    [InlineData(ReservationStatus.Confirmed, ReservationStatus.NoShow, false)]    // Customer cannot mark NoShow
    [InlineData(ReservationStatus.Cancelled, ReservationStatus.Confirmed, true)]  // Cannot revive cancelled
    [InlineData(ReservationStatus.Completed, ReservationStatus.InSession, true)]  // Cannot reopen completed
    [InlineData(ReservationStatus.Pending, ReservationStatus.InSession, true)]    // Cannot skip CheckedIn
    [InlineData(ReservationStatus.Pending, ReservationStatus.Confirmed, false)]
    public void ValidateTransition_InvalidTransitions_ReturnsInvalidStateTransitionError(ReservationStatus current, ReservationStatus next, bool isStaff)
    {
        var result = ReservationStateMachine.ValidateTransition(current, next, isStaff);
        
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorCodes.InvalidStateTransition, result.ErrorCode);
    }
    
    [Theory]
    [InlineData(14, false)]
    [InlineData(15, true)]
    [InlineData(30, true)]
    public void ShouldMarkNoShow_ConfirmedReservation_Respects15MinuteGracePeriod(int minutesPastStart, bool expected)
    {
        var startAt = new DateTime(2026, 12, 10, 14, 0, 0);
        var currentTime = startAt.AddMinutes(minutesPastStart);
        
        var result = ReservationStateMachine.ShouldMarkNoShow(ReservationStatus.Confirmed, startAt, currentTime);
        
        Assert.Equal(expected, result);
    }
    
    [Theory]
    [InlineData(ReservationStatus.Pending)]
    [InlineData(ReservationStatus.CheckedIn)]
    [InlineData(ReservationStatus.InSession)]
    [InlineData(ReservationStatus.Cancelled)]
    public void ShouldMarkNoShow_NonConfirmedStatus_ReturnsFalse(ReservationStatus status)
    {
        var startAt = new DateTime(2026, 12, 10, 14, 0, 0);
        var result = ReservationStateMachine.ShouldMarkNoShow(status, startAt, startAt.AddHours(1));
        
        Assert.False(result);
    }
    
    [Theory]
    [InlineData(0, false)]
    [InlineData(15, false)]
    [InlineData(16, true)]
    [InlineData(45, true)]
    public void ShouldMarkOverdue_InSessionReservation_Respects15MinuteGracePeriod(int minutesPastEnd, bool expected)
    {
        var endAt = new DateTime(2026, 12, 10, 16, 0, 0);
        var currentTime = endAt.AddMinutes(minutesPastEnd);
        
        var result = ReservationStateMachine.ShouldMarkOverdue(ReservationStatus.InSession, endAt, currentTime);
        
        Assert.Equal(expected, result);
    }
}