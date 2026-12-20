using BoardGameCafe.Web.Application.Common;
using BoardGameCafe.Web.Application.Dtos;
using BoardGameCafe.Web.Domain.Entities;
using BoardGameCafe.Web.Domain.Enums;
using BoardGameCafe.Web.Infrastructure.Persistence;
using BoardGameCafe.Web.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace BoardGameCafe.Tests;

public class AvailabilityServiceTests
{
    private static readonly DateTime BaseDate = new(2026, 12, 15);
    
    private static AppDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"AvailabilityTests_{Guid.NewGuid()}")
            .Options;
        
        return new AppDbContext(options);
    }
    
    private static async Task<(Cafe Cafe, Zone ActiveZone, Table SmallTable, Table LargeTable, Game Game, GameCopy Copy)>
        SeedAsync(AppDbContext db)
    {
        var cafe = new Cafe
        {
            Name = "Meeple House",
            OpeningTime = new TimeSpan(10, 0, 0),
            ClosingTime = new TimeSpan(23, 0, 0),
            IsActive = true
        };
        
        var activeZone = new Zone { Name = "Main Hall", IsActive = true };
        var inactiveZone = new Zone { Name = "Closed Patio", IsActive = false };
        
        var smallTable = new Table { Zone = activeZone, ZoneId = activeZone.Id, Name = "T1", Capacity = 4, IsActive = true };
        var largeTable = new Table { Zone = activeZone, ZoneId = activeZone.Id, Name = "T2", Capacity = 6, IsActive = true };
        var closedZoneTable = new Table { Zone = inactiveZone, ZoneId = inactiveZone.Id, Name = "T-Closed", Capacity = 4, IsActive = true };
        
        var game = new Game
        {
            Title = "Catan",
            MinPlayers = 3,
            MaxPlayers = 4,
            DurationMinutes = 90,
            IsActive = true
        };
        
        var copy = new GameCopy
        {
            Game = game,
            GameId = game.Id,
            InventoryCode = "CATAN-01",
            Condition = GameCondition.New,
            Status = GameCopyStatus.Available
        };
        
        db.Cafes.Add(cafe);
        db.Zones.AddRange(activeZone, inactiveZone);
        db.Tables.AddRange(smallTable, largeTable, closedZoneTable);
        db.Games.Add(game);
        db.GameCopies.Add(copy);
        await db.SaveChangesAsync();
        
        return (cafe, activeZone, smallTable, largeTable, game, copy);
    }
    
    [Fact]
    public async Task FindAsync_ValidRequestWithGame_ReturnsBestFitTableCopyAndExcludesInactiveZone()
    {
        await using var db = CreateDbContext();
        var data = await SeedAsync(db);
        var service = new AvailabilityService(db);
        
        var result = await service.FindAsync(
            new AvailabilityRequest(BaseDate.AddHours(14), BaseDate.AddHours(16), PartySize: 4, GameId: data.Game.Id, CafeId: data.Cafe.Id),
            CancellationToken.None);
        
        Assert.True(result.IsAvailable);
        Assert.Equal(data.SmallTable.Id, result.RecommendedTableId);
        Assert.Equal(data.Copy.Id, result.AvailableGameCopyId);
        Assert.Equal(2, result.AvailableTables.Count);
        Assert.DoesNotContain(result.AvailableTables, t => t.TableName == "T-Closed");
    }
    
    [Fact]
    public async Task FindAsync_OutsideCafeWorkingHours_ReturnsValidationError()
    {
        await using var db = CreateDbContext();
        var data = await SeedAsync(db);
        var service = new AvailabilityService(db);
        
        var result = await service.FindAsync(
            new AvailabilityRequest(BaseDate.AddHours(8), BaseDate.AddHours(10), PartySize: 2, CafeId: data.Cafe.Id),
            CancellationToken.None);
        
        Assert.False(result.IsAvailable);
        Assert.Equal(ErrorCodes.ValidationError, result.FailureCode);
        Assert.Empty(result.AvailableTables);
    }
    
    [Fact]
    public async Task FindAsync_MissingOrInactiveGame_ReturnsNotFound()
    {
        await using var db = CreateDbContext();
        var data = await SeedAsync(db);
        var service = new AvailabilityService(db);
        
        var result = await service.FindAsync(
            new AvailabilityRequest(BaseDate.AddHours(14), BaseDate.AddHours(16), PartySize: 3, GameId: Guid.NewGuid(), CafeId: data.Cafe.Id),
            CancellationToken.None);
        
        Assert.False(result.IsAvailable);
        Assert.Equal(ErrorCodes.NotFound, result.FailureCode);
    }
    
    [Fact]
    public async Task FindAsync_CopyBusyWithin15MinBuffer_ReturnsCopyNotAvailableWithFreeTablesStillListed()
    {
        await using var db = CreateDbContext();
        var data = await SeedAsync(db);
        
        db.Reservations.Add(new Reservation
        {
            CustomerUserId = Guid.NewGuid(),
            TableId = data.LargeTable.Id,
            StartAt = BaseDate.AddHours(12),
            EndAt = BaseDate.AddHours(14),
            PartySize = 4,
            Status = ReservationStatus.Confirmed,
            Games = [new ReservationGame { GameId = data.Game.Id, GameCopyId = data.Copy.Id, IsCopyGuaranteed = true }]
        });
        
        await db.SaveChangesAsync();
        
        var service = new AvailabilityService(db);
        var result = await service.FindAsync(
            new AvailabilityRequest(BaseDate.AddHours(14).AddMinutes(10), BaseDate.AddHours(16), PartySize: 4, GameId: data.Game.Id, CafeId: data.Cafe.Id),
            CancellationToken.None);
        
        Assert.False(result.IsAvailable);
        Assert.Equal(ErrorCodes.CopyNotAvailable, result.FailureCode);
        Assert.Equal(2, result.AvailableTables.Count);
    }
    
    [Fact]
    public async Task FindAsync_AllSuitableTablesBooked_ReturnsReservationConflictAndEmptyTables()
    {
        await using var db = CreateDbContext();
        var data = await SeedAsync(db);
        
        db.Reservations.AddRange(
            new Reservation
            {
                CustomerUserId = Guid.NewGuid(),
                TableId = data.SmallTable.Id,
                StartAt = BaseDate.AddHours(14),
                EndAt = BaseDate.AddHours(16),
                PartySize = 4,
                Status = ReservationStatus.Confirmed
            },
            new Reservation
            {
                CustomerUserId = Guid.NewGuid(),
                TableId = data.LargeTable.Id,
                StartAt = BaseDate.AddHours(14),
                EndAt = BaseDate.AddHours(16),
                PartySize = 6,
                Status = ReservationStatus.Confirmed
            });
        
        await db.SaveChangesAsync();
        
        var service = new AvailabilityService(db);
        var result = await service.FindAsync(
            new AvailabilityRequest(BaseDate.AddHours(15), BaseDate.AddHours(17), PartySize: 4, CafeId: data.Cafe.Id),
            CancellationToken.None);
        
        Assert.False(result.IsAvailable);
        Assert.Equal(ErrorCodes.ReservationConflict, result.FailureCode);
        Assert.Empty(result.AvailableTables);
    }
}