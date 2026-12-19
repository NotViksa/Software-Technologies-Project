using BoardGameCafe.Web.Application.Common;
using BoardGameCafe.Web.Domain.Entities;
using BoardGameCafe.Web.Domain.Enums;
using BoardGameCafe.Web.Domain.Rules;

namespace BoardGameCafe.Tests;

public class ReservationAllocatorTests
{
    private static readonly TimeSpan OpenTime = new(10, 0, 0);
    private static readonly TimeSpan CloseTime = new(23, 0, 0);
    private static readonly DateTime BaseDate = new(2026, 11, 15);
    
    private static List<Table> CreateSampleTables() =>
    [
        new() { Id = Guid.NewGuid(), Name = "T1-Large", Capacity = 8, IsActive = true },
        new() { Id = Guid.NewGuid(), Name = "T2-Small", Capacity = 2, IsActive = true },
        new() { Id = Guid.NewGuid(), Name = "T3-Medium", Capacity = 4, IsActive = true },
        new() { Id = Guid.NewGuid(), Name = "T4-Inactive", Capacity = 4, IsActive = false }
    ];
    
    [Theory]
    [InlineData(1, "T2-Small")]
    [InlineData(2, "T2-Small")]
    [InlineData(3, "T3-Medium")]
    [InlineData(4, "T3-Medium")]
    [InlineData(5, "T1-Large")]
    [InlineData(8, "T1-Large")]
    public void Allocate_BestFitCapacity_SelectsSmallestSufficientActiveTable(int partySize, string expectedTableName)
    {
        var tables = CreateSampleTables();
        var start = BaseDate.AddHours(14);
        var end = BaseDate.AddHours(16);
        
        var result = ReservationAllocator.Allocate(partySize, start, end, OpenTime, CloseTime, tables, []);
        
        Assert.True(result.IsSuccess);
        Assert.Equal(expectedTableName, result.Value.Table.Name);
        Assert.Null(result.Value.Copy);
    }
    
    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    [InlineData(9)]
    public void Allocate_InvalidOrExcessivePartySize_Fails(int partySize)
    {
        var tables = CreateSampleTables();
        var start = BaseDate.AddHours(14);
        var end = BaseDate.AddHours(16);
        
        var result = ReservationAllocator.Allocate(partySize, start, end, OpenTime, CloseTime, tables, []);
        
        Assert.True(result.IsFailure);
    }
    
    [Theory]
    [InlineData(9, 0, 11, 0)]   // Starts before 10:00 opening
    [InlineData(21, 30, 23, 30)]    // Ends after 23:00 closing
    [InlineData(16, 0, 15, 0)]  // End before start
    [InlineData(16, 0, 16, 0)]  // Zero duration
    public void Allocate_OutsideWorkingHoursOrInvalidInterval_ReturnsValidationError(
        int startHour,
        int startMin,
        int endHour,
        int endMin)
    {
        var tables = CreateSampleTables();
        var start = BaseDate.AddHours(startHour).AddMinutes(startMin);
        var end = BaseDate.AddHours(endHour).AddMinutes(endMin);
        
        var result = ReservationAllocator.Allocate(4, start, end, OpenTime, CloseTime, tables, []);
        
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorCodes.ValidationError, result.ErrorCode);
    }
    
    [Fact]
    public void Allocate_WhenSmallestTableIsBooked_FallsBackToNextSmallestTable()
    {
        var tables = CreateSampleTables();
        var smallTable = tables.Single(t => t.Name == "T2-Small");
        
        var existingReservations = new List<Reservation>
        {
            new()
            {
                TableId = smallTable.Id,
                StartAt = BaseDate.AddHours(18),
                EndAt = BaseDate.AddHours(20),
                Status = ReservationStatus.Confirmed
            }
        };
        
        var result = ReservationAllocator.Allocate(
        2, BaseDate.AddHours(18).AddMinutes(30), BaseDate.AddHours(20),
        OpenTime, CloseTime, tables, existingReservations);
        
        Assert.True(result.IsSuccess);
        Assert.Equal("T3-Medium", result.Value.Table.Name);
    }
    
    [Theory]
    [InlineData(ReservationStatus.Cancelled)]
    [InlineData(ReservationStatus.Completed)]
    [InlineData(ReservationStatus.NoShow)]
    public void Allocate_NonBlockingReservationStatuses_DoNotBlockTable(ReservationStatus nonBlockingStatus)
    {
        var tables = CreateSampleTables();
        var smallTable = tables.Single(t => t.Name == "T2-Small");
        
        var existingReservations = new List<Reservation>
        {
            new()
            {
                TableId = smallTable.Id,
                StartAt = BaseDate.AddHours(18),
                EndAt = BaseDate.AddHours(20),
                Status = nonBlockingStatus
            }
        };
        
        var result = ReservationAllocator.Allocate(
        2, BaseDate.AddHours(18), BaseDate.AddHours(20), 
        OpenTime, CloseTime, tables, existingReservations);
        
        Assert.True(result.IsSuccess);
        Assert.Equal(smallTable.Id, result.Value.Table.Id);
    }
    
    [Fact]
    public void Allocate_WithGameCopyWithin15MinuteBuffer_ReturnsCopyNotAvailable()
    {
        var tables = CreateSampleTables();
        var gameId = Guid.NewGuid();
        var copy = new GameCopy
        {
            Id = Guid.NewGuid(),
            GameId = gameId,
            InventoryCode = "CATAN-01",
            Condition = GameCondition.Good,
            Status = GameCopyStatus.Available
        };

        var existingReservations = new List<Reservation>
        {
            new()
            {
                TableId = tables.First(t => t.Name == "T1-Large").Id,
                StartAt = BaseDate.AddHours(16),
                EndAt = BaseDate.AddHours(18),
                Status = ReservationStatus.Confirmed,
                Games = [new ReservationGame { GameId = gameId, GameCopyId = copy.Id, IsCopyGuaranteed = true }]
            }
        };
        
        // New request starts at 18:10 (violates the 15-minute buffer on CATAN-01)
        var conflictResult = ReservationAllocator.Allocate(2, BaseDate.AddHours(18).AddMinutes(10), 
        BaseDate.AddHours(20), OpenTime, CloseTime, tables, existingReservations, gameId,
        [copy]);
        
        Assert.True(conflictResult.IsFailure);
        Assert.Equal(ErrorCodes.CopyNotAvailable, conflictResult.ErrorCode);
        
        // Starting at 18:15 (exact end of buffer) succeeds
        var validResult = ReservationAllocator.Allocate(2, BaseDate.AddHours(18).AddMinutes(15), BaseDate.AddHours(20),
        OpenTime, CloseTime, tables, existingReservations, gameId, [copy]);
        
        Assert.True(validResult.IsSuccess);
        Assert.Equal(copy.Id, validResult.Value.Copy?.Id);
    }
    
    [Fact]
    public void Allocate_SkipsDamagedCopy_AndAssignsHealthyDuplicateCopy()
    {
        var tables = CreateSampleTables();
        var gameId = Guid.NewGuid();
        var damagedCopy = new GameCopy
        {
            Id = Guid.NewGuid(),
            GameId = gameId,
            InventoryCode = "DUNE-01",
            Condition = GameCondition.Damaged,
            Status = GameCopyStatus.Damaged
        };

        var healthyCopy = new GameCopy
        {
            Id = Guid.NewGuid(),
            GameId = gameId,
            InventoryCode = "DUNE-02",
            Condition = GameCondition.Good,
            Status = GameCopyStatus.Available
        };
        
        var result = ReservationAllocator.Allocate(4, BaseDate.AddHours(14), BaseDate.AddHours(17), 
        OpenTime, CloseTime, tables, [], gameId, [damagedCopy, healthyCopy]);
        
        Assert.True(result.IsSuccess);
        Assert.Equal(healthyCopy.Id, result.Value.Copy?.Id);
    }
    
    [Fact]
    public void Allocate_AntiFragmentation_PrefersTableWithBackToBackBookingOverEmptyTable()
    {
        var tableA = new Table { Id = Guid.NewGuid(), Name = "T-A", Capacity = 4, IsActive = true };
        var tableB = new Table { Id = Guid.NewGuid(), Name = "T-B", Capacity = 4, IsActive = true };
        
        // Table B already has a reservation from 12:00 to 14:00.
        // A new request for 14:00 to 16:00 should pick Table B (0 min idle gap) to keep Table A completely free for long sessions.
        var existingReservations = new List<Reservation>
        {
            new()
            {
                TableId = tableB.Id,
                StartAt = BaseDate.AddHours(12),
                EndAt = BaseDate.AddHours(14),
                Status = ReservationStatus.Confirmed
            }
        };
        
        var result = ReservationAllocator.Allocate(
        4,
        BaseDate.AddHours(14),
        BaseDate.AddHours(16),
        OpenTime,
        CloseTime,
        [tableA, tableB],
        existingReservations);
        
        Assert.True(result.IsSuccess);
        Assert.Equal(tableB.Id, result.Value.Table.Id);
    }
    
    [Fact]
    public void Allocate_CopyWearBalancing_PrefersBetterConditionAndLessUsedCopy()
    {
        var tables = CreateSampleTables();
        var gameId = Guid.NewGuid();
        
        var wornCopy = new GameCopy
        {
            Id = Guid.NewGuid(),
            GameId = gameId,
            InventoryCode = "CATAN-01",
            Condition = GameCondition.Worn,
            Status = GameCopyStatus.Available
        };
        
        var newCopy = new GameCopy
        {
            Id = Guid.NewGuid(),
            GameId = gameId,
            InventoryCode = "CATAN-02",
            Condition = GameCondition.New,
            Status = GameCopyStatus.Available
        };
        
        var result = ReservationAllocator.Allocate(
        4,
        BaseDate.AddHours(14),
        BaseDate.AddHours(16),
        OpenTime,
        CloseTime,
        tables,
        [],
        gameId,
        [wornCopy, newCopy]);
        
        Assert.True(result.IsSuccess);
        Assert.Equal(newCopy.Id, result.Value.Copy?.Id);
    }
    
    [Fact]
    public void Allocate_WhenPartySizeExceedsGamePlayerLimits_ReturnsValidationError()
    {
        var tables = CreateSampleTables();
        var duelGame = new Game
        {
            Id = Guid.NewGuid(),
            Title = "7 Wonders Duel",
            MinPlayers = 2,
            MaxPlayers = 2,
            DurationMinutes = 30,
            IsActive = true
        };

        var result = ReservationAllocator.Allocate(
        4,
        BaseDate.AddHours(14),
        BaseDate.AddHours(16),
        OpenTime,
        CloseTime,
        tables,
        [],
        duelGame.Id,
        [],
        null,
        duelGame);
        
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorCodes.ValidationError, result.ErrorCode);
    }
    
    [Fact]
    public void Allocate_WithPreferredTableId_SelectsPreferredTableOverSmallerBestFit()
    {
        var day = new DateTime(2026, 12, 12);
        var smallTable = new Table { Id = Guid.NewGuid(), Name = "T1", Capacity = 2, IsActive = true };
        var preferredLargeTable = new Table { Id = Guid.NewGuid(), Name = "T2", Capacity = 6, IsActive = true };
        
        var result = ReservationAllocator.Allocate(
            partySize: 2,
            startAt: day.AddHours(14),
            endAt: day.AddHours(16),
            openingTime: new TimeSpan(10, 0, 0),
            closingTime: new TimeSpan(23, 0, 0),
            candidateTables: [smallTable, preferredLargeTable],
            existingReservations: [],
            preferredTableId: preferredLargeTable.Id);
        
        Assert.True(result.IsSuccess);
        Assert.Equal(preferredLargeTable.Id, result.Value.Table.Id);
    }
    
    [Fact]
    public void Allocate_WithPreferredTableOccupied_ReturnsReservationConflictEvenWhenOtherTableIsFree()
    {
        var day = new DateTime(2026, 12, 12);
        var preferredTable = new Table { Id = Guid.NewGuid(), Name = "T1", Capacity = 4, IsActive = true };
        var otherFreeTable = new Table { Id = Guid.NewGuid(), Name = "T2", Capacity = 4, IsActive = true };
        
        var existing = new Reservation
        {
            TableId = preferredTable.Id,
            StartAt = day.AddHours(14),
            EndAt = day.AddHours(16),
            PartySize = 4,
            Status = ReservationStatus.Confirmed
        };
        
        var result = ReservationAllocator.Allocate(
            partySize: 4,
            startAt: day.AddHours(15),
            endAt: day.AddHours(17),
            openingTime: new TimeSpan(10, 0, 0),
            closingTime: new TimeSpan(23, 0, 0),
            candidateTables: [preferredTable, otherFreeTable],
            existingReservations: [existing],
            preferredTableId: preferredTable.Id);
        
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorCodes.ReservationConflict, result.ErrorCode);
    }
    
    [Fact]
    public void Allocate_ExactOpeningAndClosingHoursBoundary_Succeeds()
    {
        var day = new DateTime(2026, 12, 12);
        var table = new Table { Id = Guid.NewGuid(), Name = "T1", Capacity = 4, IsActive = true };
        
        var result = ReservationAllocator.Allocate(
            partySize: 4,
            startAt: day.AddHours(10),
            endAt: day.AddHours(23),
            openingTime: new TimeSpan(10, 0, 0),
            closingTime: new TimeSpan(23, 0, 0),
            candidateTables: [table],
            existingReservations: []);
        
        Assert.True(result.IsSuccess);
        Assert.Equal(table.Id, result.Value.Table.Id);
    }
    
    [Fact]
    public void Allocate_GameCopyStartingExactlyAt15MinuteTurnaroundBoundary_Succeeds()
    {
        var day = new DateTime(2026, 12, 12);
        var gameId = Guid.NewGuid();
        var copyId = Guid.NewGuid();
        var table1 = new Table { Id = Guid.NewGuid(), Name = "T1", Capacity = 4, IsActive = true };
        var table2 = new Table { Id = Guid.NewGuid(), Name = "T2", Capacity = 4, IsActive = true };
        
        var copy = new GameCopy
        {
            Id = copyId,
            GameId = gameId,
            InventoryCode = "CATAN-01",
            Condition = GameCondition.New,
            Status = GameCopyStatus.Available
        };
        
        // Ends at 14:00 -> blocked through 14:15; next booking at 14:15 must succeed
        var earlierReservation = new Reservation
        {
            Id = Guid.NewGuid(),
            TableId = table1.Id,
            StartAt = day.AddHours(12),
            EndAt = day.AddHours(14),
            PartySize = 4,
            Status = ReservationStatus.Confirmed,
            Games =
            [
                new ReservationGame
                {
                    GameId = gameId,
                    GameCopyId = copyId,
                    IsCopyGuaranteed = true
                }
            ]
        };
        
        var result = ReservationAllocator.Allocate(
            partySize: 4,
            startAt: day.AddHours(14).AddMinutes(15),
            endAt: day.AddHours(16),
            openingTime: new TimeSpan(10, 0, 0),
            closingTime: new TimeSpan(23, 0, 0),
            candidateTables: [table1, table2],
            existingReservations: [earlierReservation],
            requestedGameId: gameId,
            candidateCopies: [copy]);
        
        Assert.True(result.IsSuccess);
        Assert.Equal(copyId, result.Value.Copy!.Id);
    }
    
    [Fact]
    public void Allocate_SkipsInactiveTablesRetiredCopiesAndRejectsBelowMinPlayers()
    {
        var day = new DateTime(2026, 12, 12);
        var game = new Game { Id = Guid.NewGuid(), Title = "Catan", MinPlayers = 3, MaxPlayers = 4, IsActive = true };
        
        var inactiveSmall = new Table { Id = Guid.NewGuid(), Name = "T1", Capacity = 4, IsActive = false };
        var activeTable = new Table { Id = Guid.NewGuid(), Name = "T2", Capacity = 4, IsActive = true };
        
        var retiredCopy = new GameCopy { Id = Guid.NewGuid(), GameId = game.Id, InventoryCode = "C-01", Condition = GameCondition.New, Status = GameCopyStatus.Retired };
        var activeCopy = new GameCopy { Id = Guid.NewGuid(), GameId = game.Id, InventoryCode = "C-02", Condition = GameCondition.Good, Status = GameCopyStatus.Available };
        
        // Below MinPlayers -> ValidationError
        var tooFewPlayers = ReservationAllocator.Allocate(
            partySize: 2,
            startAt: day.AddHours(14),
            endAt: day.AddHours(16),
            openingTime: new TimeSpan(10, 0, 0),
            closingTime: new TimeSpan(23, 0, 0),
            candidateTables: [inactiveSmall, activeTable],
            existingReservations: [],
            requestedGameId: game.Id,
            candidateCopies: [retiredCopy, activeCopy],
            requestedGame: game);
        
        Assert.True(tooFewPlayers.IsFailure);
        Assert.Equal(ErrorCodes.ValidationError, tooFewPlayers.ErrorCode);
        
        // Valid party size -> skips inactive table and retired copy
        var valid = ReservationAllocator.Allocate(
            partySize: 3,
            startAt: day.AddHours(14),
            endAt: day.AddHours(16),
            openingTime: new TimeSpan(10, 0, 0),
            closingTime: new TimeSpan(23, 0, 0),
            candidateTables: [inactiveSmall, activeTable],
            existingReservations: [],
            requestedGameId: game.Id,
            candidateCopies: [retiredCopy, activeCopy],
            requestedGame: game);
        
        Assert.True(valid.IsSuccess);
        Assert.Equal(activeTable.Id, valid.Value.Table.Id);
        Assert.Equal(activeCopy.Id, valid.Value.Copy!.Id);
    }
    
    [Theory]
    [InlineData(ReservationStatus.Pending)]
    [InlineData(ReservationStatus.Confirmed)]
    [InlineData(ReservationStatus.CheckedIn)]
    [InlineData(ReservationStatus.InSession)]
    [InlineData(ReservationStatus.Overdue)]
    public void Allocate_BlockingReservationStatuses_BlockTable(ReservationStatus blockingStatus)
    {
        var table = new Table { Id = Guid.NewGuid(), Name = "T1", Capacity = 4, IsActive = true };
        var existing = new Reservation
        {
            TableId = table.Id,
            StartAt = BaseDate.AddHours(14),
            EndAt = BaseDate.AddHours(16),
            PartySize = 4,
            Status = blockingStatus
        };
        
        var result = ReservationAllocator.Allocate(
            partySize: 4,
            startAt: BaseDate.AddHours(15),
            endAt: BaseDate.AddHours(17),
            openingTime: OpenTime,
            closingTime: CloseTime,
            candidateTables: [table],
            existingReservations: [existing]);
        
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorCodes.ReservationConflict, result.ErrorCode);
    }
    
    [Fact]
    public void Allocate_MultiDayOvernightInterval_ReturnsValidationError()
    {
        var tables = CreateSampleTables();
        
        var result = ReservationAllocator.Allocate(
            partySize: 4,
            startAt: BaseDate.AddHours(22),
            endAt: BaseDate.AddDays(1).AddHours(1),
            openingTime: OpenTime,
            closingTime: CloseTime,
            candidateTables: tables,
            existingReservations: []);
        
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorCodes.ValidationError, result.ErrorCode);
    }
    
    [Fact]
    public void Allocate_SameConditionCopies_PrefersLessBookedCopyToday()
    {
        var tables = CreateSampleTables();
        var gameId = Guid.NewGuid();
        
        var busyEarlierCopy = new GameCopy
        {
            Id = Guid.NewGuid(),
            GameId = gameId,
            InventoryCode = "CATAN-01",
            Condition = GameCondition.Good,
            Status = GameCopyStatus.Available
        };
        
        var unusedCopy = new GameCopy
        {
            Id = Guid.NewGuid(),
            GameId = gameId,
            InventoryCode = "CATAN-02",
            Condition = GameCondition.Good,
            Status = GameCopyStatus.Available
        };
        
        // CATAN-01 was already used earlier in the day (10:00 - 12:00), free by 14:00
        var earlierBooking = new Reservation
        {
            TableId = tables.First(t => t.Name == "T1-Large").Id,
            StartAt = BaseDate.AddHours(10),
            EndAt = BaseDate.AddHours(12),
            Status = ReservationStatus.Confirmed,
            Games = [new ReservationGame { GameId = gameId, GameCopyId = busyEarlierCopy.Id, IsCopyGuaranteed = true }]
        };
        
        var result = ReservationAllocator.Allocate(
            partySize: 4,
            startAt: BaseDate.AddHours(14),
            endAt: BaseDate.AddHours(16),
            openingTime: OpenTime,
            closingTime: CloseTime,
            candidateTables: tables,
            existingReservations: [earlierBooking],
            requestedGameId: gameId,
            candidateCopies: [busyEarlierCopy, unusedCopy]);
        
        Assert.True(result.IsSuccess);
        Assert.Equal(unusedCopy.Id, result.Value.Copy!.Id);
    }
    
    [Fact]
    public void Allocate_InactiveRequestedGame_ReturnsValidationError()
    {
        var tables = CreateSampleTables();
        var inactiveGame = new Game
        {
            Id = Guid.NewGuid(),
            Title = "Archived Game",
            MinPlayers = 2,
            MaxPlayers = 4,
            DurationMinutes = 60,
            IsActive = false
        };
        
        var result = ReservationAllocator.Allocate(
            partySize: 3,
            startAt: BaseDate.AddHours(14),
            endAt: BaseDate.AddHours(16),
            openingTime: OpenTime,
            closingTime: CloseTime,
            candidateTables: tables,
            existingReservations: [],
            requestedGameId: inactiveGame.Id,
            candidateCopies: [],
            requestedGame: inactiveGame);
        
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorCodes.ValidationError, result.ErrorCode);
    }
}