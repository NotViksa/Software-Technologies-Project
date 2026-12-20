using System.Diagnostics;
using BoardGameCafe.Web.Application.Common;
using BoardGameCafe.Web.Application.Dtos;
using BoardGameCafe.Web.Domain.Entities;
using BoardGameCafe.Web.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace BoardGameCafe.Tests;

[Trait("Category", "Integration")]
public class BookingConcurrencyIntegrationTests : IClassFixture<SqlServerBookingTestFixture>
{
    private static readonly DateTime TargetDate = new(2026, 12, 1);
    private readonly SqlServerBookingTestFixture _fixture;
    private readonly ITestOutputHelper _testOutputHelper;

    public BookingConcurrencyIntegrationTests(SqlServerBookingTestFixture fixture, ITestOutputHelper testOutputHelper)
    {
        _fixture = fixture;
        _testOutputHelper = testOutputHelper;
    }
    
    [Fact]
    public async Task CreateAsync_ValidRequestAgainstSqlServer_PersistsReservationAndGuaranteedCopy()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }
        
        var scenario = await _fixture.SeedSingleTableScenarioAsync(includeGameCopy: true);
        var startAt = TargetDate.AddHours(14);
        var endAt = TargetDate.AddHours(16);
        
        await using var requestDb = _fixture.CreateDbContext();
        var bookingService = SqlServerBookingTestFixture.CreateBookingService(requestDb, scenario.CustomerId);
        
        var command = new CreateReservationCommand(
        CustomerUserId: scenario.CustomerId,
        StartAt: startAt,
        EndAt: endAt,
        PartySize: 4,
        GameId: scenario.GameId,
        CafeId: scenario.CafeId);
        
        var result = await bookingService.CreateAsync(command, CancellationToken.None);
        
        Assert.True(result.IsSuccess);
        Assert.Equal(scenario.TableId, result.Value!.TableId);
        Assert.Equal(scenario.GameCopyId, result.Value.GameCopyId);
        Assert.True(result.Value.IsCopyGuaranteed);
        
        await using var verifyDb = _fixture.CreateDbContext();
        var persisted = await verifyDb.Reservations
            .Include(r => r.Games)
            .SingleAsync(r => r.Id == result.Value.Id);
        
        Assert.Equal(ReservationStatus.Pending, persisted.Status);
        Assert.Single(persisted.Games);
        Assert.Equal(scenario.GameCopyId, persisted.Games.Single().GameCopyId);
    }
    
    [Fact]
    public async Task CreateAsync_OverlappingBookingOnSameTable_ReturnsReservationConflict()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }
        
        var scenario = await _fixture.SeedSingleTableScenarioAsync(includeGameCopy: false);
        var startAt = TargetDate.AddHours(17);
        var endAt = TargetDate.AddHours(19);
        
        // Request 1 books the only table
        await using (var firstDb = _fixture.CreateDbContext())
        {
            var firstService = SqlServerBookingTestFixture.CreateBookingService(firstDb, scenario.CustomerId);
            var firstResult = await firstService.CreateAsync(
                new CreateReservationCommand(
                    CustomerUserId: scenario.CustomerId,
                    StartAt: startAt,
                    EndAt: endAt,
                    PartySize: 4,
                    CafeId: scenario.CafeId),
                CancellationToken.None);
            
            Assert.True(firstResult.IsSuccess);
        }
        
        // Request 2 tries to book an overlapping interval on the same table
        await using (var secondDb = _fixture.CreateDbContext())
        {
            var secondService = SqlServerBookingTestFixture.CreateBookingService(secondDb, scenario.CustomerId);
            var secondResult = await secondService.CreateAsync(
                new CreateReservationCommand(
                    CustomerUserId: scenario.CustomerId,
                    StartAt: startAt.AddMinutes(30),
                    EndAt: endAt.AddMinutes(30),
                    PartySize: 2,
                    CafeId: scenario.CafeId),
                CancellationToken.None);
            
            Assert.True(secondResult.IsFailure);
            Assert.Equal(ErrorCodes.ReservationConflict, secondResult.ErrorCode);
        }
        
        await using var verifyDb = _fixture.CreateDbContext();
        var count = await verifyDb.Reservations.CountAsync(r => r.TableId == scenario.TableId);
        Assert.Equal(1, count);
    }
    
    [Fact]
    public async Task CreateAsync_GameCopyWithin15MinuteTurnaroundBuffer_ReturnsCopyNotAvailable()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }
        
        var scenario = await _fixture.SeedSingleTableScenarioAsync(includeGameCopy: true);
        
        // Add a second free table so table availability is NOT the bottleneck—only the single game copy is
        await using (var setupDb = _fixture.CreateDbContext())
        {
            var zone = await setupDb.Zones.FirstAsync();
            setupDb.Tables.Add(new Table
            {
                ZoneId = zone.Id,
                Name = "T2",
                Capacity = 4,
                IsActive = true
            });
            await setupDb.SaveChangesAsync();
        }
        
        // First booking: 11:00 - 13:00 (copy is blocked until 13:15 with the 15-min buffer)
        await using (var firstDb = _fixture.CreateDbContext())
        {
            var firstService = SqlServerBookingTestFixture.CreateBookingService(firstDb, scenario.CustomerId);
            var firstResult = await firstService.CreateAsync(
                new CreateReservationCommand(
                    CustomerUserId: scenario.CustomerId,
                    StartAt: TargetDate.AddHours(11),
                    EndAt: TargetDate.AddHours(13),
                    PartySize: 4,
                    GameId: scenario.GameId,
                    CafeId: scenario.CafeId),
                CancellationToken.None);
            
            Assert.True(firstResult.IsSuccess);
        }
        
        // Second booking starts at 13:10 (inside the 15-minute copy turnaround buffer)
        await using (var secondDb = _fixture.CreateDbContext())
        {
            var secondService = SqlServerBookingTestFixture.CreateBookingService(secondDb, scenario.CustomerId);
            var secondResult = await secondService.CreateAsync(
                new CreateReservationCommand(
                    CustomerUserId: scenario.CustomerId,
                    StartAt: TargetDate.AddHours(13).AddMinutes(10),
                    EndAt: TargetDate.AddHours(15),
                    PartySize: 4,
                    GameId: scenario.GameId,
                    CafeId: scenario.CafeId),
                CancellationToken.None);
            
            Assert.True(secondResult.IsFailure);
            Assert.Equal(ErrorCodes.CopyNotAvailable, secondResult.ErrorCode);
        }
    }
    
    [Fact]
    public async Task CreateAsync_20ParallelRequestsForSameTable_OnlyOneSucceedsAnd19ReturnConflict()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }
        
        const int concurrentRequests = 20;
        var scenario = await _fixture.SeedSingleTableScenarioAsync(includeGameCopy: true);
        var startAt = TargetDate.AddHours(14);
        var endAt = TargetDate.AddHours(16);
        
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        
        var tasks = Enumerable.Range(0, concurrentRequests)
            .Select(_ => Task.Run(async () =>
            {
                await startGate.Task;
                
                await using var requestDb = _fixture.CreateDbContext();
                var bookingService = SqlServerBookingTestFixture.CreateBookingService(requestDb, scenario.CustomerId);
                
                return await bookingService.CreateAsync(
                new CreateReservationCommand(
                CustomerUserId: scenario.CustomerId,
                StartAt: startAt,
                EndAt: endAt,
                PartySize: 4,
                GameId: scenario.GameId,
                CafeId: scenario.CafeId),
                CancellationToken.None);
            }))
            .ToArray();
        
        startGate.SetResult();
        var results = await Task.WhenAll(tasks);
        
        var successes = results.Where(r => r.IsSuccess).ToList();
        var failures =  results.Where(r => r.IsFailure).ToList();
        
        Assert.Single(successes);
        Assert.Equal(concurrentRequests - 1, failures.Count);
        Assert.All(failures, f => Assert.Equal(ErrorCodes.ReservationConflict, f.ErrorCode));
        
        await using var verifyDb = _fixture.CreateDbContext();
        var persistedCount = await verifyDb.Reservations.CountAsync(r => r.TableId == scenario.TableId);
        Assert.Equal(1, persistedCount);
    }
    
    [Fact]
    public async Task CreateAsync_20ParallelRequestsForSingleGameCopy_OnlyOneSucceeds()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }
        
        const int concurrentRequests = 20;
        var scenario = await _fixture.SeedSingleTableScenarioAsync(includeGameCopy: true);
        
        // Seed 20 extra tables so tables are NOT the bottleneck; only the single game copy is
        await using (var setupDb = _fixture.CreateDbContext())
        {
            var zone =  await setupDb.Zones.FirstAsync();
            for (var i = 2; i <= concurrentRequests + 1; i++)
            {
                setupDb.Tables.Add(new Table
                {
                    ZoneId = zone.Id,
                    Name = $"T{i}",
                    Capacity = 4,
                    IsActive = true
                });
            }
            
            await setupDb.SaveChangesAsync();
        }
        
        var startAt = TargetDate.AddHours(15);
        var endAt = TargetDate.AddHours(17);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        
        var tasks = Enumerable.Range(0, concurrentRequests)
            .Select(_ => Task.Run(async () =>
            {
                await startGate.Task;
                
                await using var requestDb = _fixture.CreateDbContext();
                var bookingService = SqlServerBookingTestFixture.CreateBookingService(requestDb, scenario.CustomerId);
                
                return await bookingService.CreateAsync(
                new CreateReservationCommand(
                CustomerUserId: scenario.CustomerId,
                StartAt: startAt,
                EndAt: endAt,
                PartySize: 4,
                GameId: scenario.GameId,
                CafeId: scenario.CafeId),
                CancellationToken.None);
            }))
            .ToArray();
        
        startGate.SetResult();
        var results = await Task.WhenAll(tasks);
        
        var successes = results.Where(r => r.IsSuccess).ToList();
        var failures =  results.Where(r => r.IsFailure).ToList();
        
        Assert.Single(successes);
        Assert.Equal(concurrentRequests - 1, failures.Count);
        Assert.All(failures, f => Assert.Equal(ErrorCodes.CopyNotAvailable, f.ErrorCode));
        
        await using var verifyDb = _fixture.CreateDbContext();
        var reservedCopiesCount = await verifyDb.ReservationGames.CountAsync(rg => rg.GameCopyId == scenario.GameCopyId);
        Assert.Equal(1, reservedCopiesCount);
    }
    
    [Fact]
    public async Task CreateAsync_20ParallelRequests_CompletesWithinSub1SecondAverageLatency()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }
        
        const int concurrentRequests = 20;
        var scenario = await _fixture.SeedSingleTableScenarioAsync(includeGameCopy: true);
        
        // Warm up EF Core query compilation and SQL connection pool on a separate morning slot
        await using (var warmupDb = _fixture.CreateDbContext())
        {
            var warmupService = SqlServerBookingTestFixture.CreateBookingService(warmupDb, scenario.CustomerId);
            var warmup = await warmupService.CreateAsync(
            new CreateReservationCommand(
            CustomerUserId: scenario.CustomerId,
            StartAt: TargetDate.AddHours(10),
            EndAt: TargetDate.AddHours(11),
            PartySize: 4,
            GameId: scenario.GameId,
            CafeId: scenario.CafeId),
            CancellationToken.None);
            
            Assert.True(warmup.IsSuccess, $"{warmup.ErrorCode}: {warmup.ErrorMessage}");
        }
        
        var startAt = TargetDate.AddHours(18);
        var endAt = TargetDate.AddHours(20);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        
        var tasks = Enumerable.Range(0, concurrentRequests)
            .Select(_ => Task.Run(async () =>
            {
                await startGate.Task;
                
                var sw = Stopwatch.StartNew();
                await using var requestDb = _fixture.CreateDbContext();
                var bookingService = SqlServerBookingTestFixture.CreateBookingService(requestDb, scenario.CustomerId);
                
                var result = await bookingService.CreateAsync(
                new CreateReservationCommand(
                CustomerUserId: scenario.CustomerId,
                StartAt: startAt,
                EndAt: endAt,
                PartySize: 4,
                GameId: scenario.GameId,
                CafeId: scenario.CafeId),
                CancellationToken.None);
                
                sw.Stop();
                return (Result: result, ElapsedMs: sw.Elapsed.TotalMilliseconds);
            }))
            .ToArray();
        
        var batchWatch = Stopwatch.StartNew();
        startGate.SetResult();
        var outcomes = await Task.WhenAll(tasks);
        batchWatch.Stop();
        
        Assert.Equal(1, outcomes.Count(o => o.Result.IsSuccess));
        Assert.Equal(concurrentRequests - 1, outcomes.Count(o => o.Result.ErrorCode == ErrorCodes.ReservationConflict));
        
        var averageLatencyMs = outcomes.Average(o => o.ElapsedMs);
        Assert.True(
        averageLatencyMs < 1000,
        $"Expected average concurrent allocation latency < 1000ms, but measured {averageLatencyMs:F1}ms (batch total: {batchWatch.ElapsedMilliseconds}ms).");
    }
    
    [Fact]
    public async Task CreateAsync_20ParallelRequestsWith50TablesAnd1000Copies_CompletesWithinP95Under1Second()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }
        
        const int concurrentRequests = 20;
        var scenario = await _fixture.SeedScaleScenarioAsync(tableCount: 50, gameCount: 50, copiesPerGame: 20);
        
        await using (var warmupDb = _fixture.CreateDbContext())
        {
            var warmupService = SqlServerBookingTestFixture.CreateBookingService(warmupDb, scenario.CustomerId);
            var warmup = await warmupService.CreateAsync(
                new CreateReservationCommand(
                    CustomerUserId: scenario.CustomerId,
                    StartAt: TargetDate.AddHours(10),
                    EndAt: TargetDate.AddHours(11),
                    PartySize: 4,
                    GameId: scenario.GameId,
                    CafeId: scenario.CafeId),
                CancellationToken.None);
            
            Assert.True(warmup.IsSuccess, $"{warmup.ErrorCode}: {warmup.ErrorMessage}");
        }
        
        var startAt = TargetDate.AddHours(14);
        var endAt = TargetDate.AddHours(16);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        
        var tasks = Enumerable.Range(0, concurrentRequests)
            .Select(_ => Task.Run(async () =>
            {
                await startGate.Task;
                
                var sw = Stopwatch.StartNew();
                await using var requestDb = _fixture.CreateDbContext();
                var bookingService = SqlServerBookingTestFixture.CreateBookingService(requestDb, scenario.CustomerId);
                
                var result = await bookingService.CreateAsync(
                    new CreateReservationCommand(
                        CustomerUserId: scenario.CustomerId,
                        StartAt: startAt,
                        EndAt: endAt,
                        PartySize: 4,
                        GameId: scenario.GameId,
                        CafeId: scenario.CafeId),
                    CancellationToken.None);
                
                sw.Stop();
                return (Result: result, ElapsedMs: sw.Elapsed.TotalMilliseconds);
            }))
            .ToArray();
        
        startGate.SetResult();
        var outcomes = await Task.WhenAll(tasks);
        
        Assert.All(outcomes, o => Assert.True(o.Result.IsSuccess, $"{o.Result.ErrorCode}: {o.Result.ErrorMessage}"));
        Assert.Equal(concurrentRequests, outcomes.Select(o => o.Result.Value!.TableId).Distinct().Count());
        Assert.Equal(concurrentRequests, outcomes.Select(o => o.Result.Value!.GameCopyId).Distinct().Count());
        
        var sortedLatencies = outcomes.Select(o => o.ElapsedMs).OrderBy(ms => ms).ToArray();
        var p95Index = (int)Math.Ceiling(0.95 * sortedLatencies.Length) - 1;
        var p95LatencyMs = sortedLatencies[p95Index];
        
        _testOutputHelper.WriteLine($"[NFR-04] 50 tables / 1000 copies (20 parallel): p95={p95LatencyMs:F1}ms, avg={sortedLatencies.Average():F1}ms, max={sortedLatencies[^1]:F1}ms");
        
        Assert.True(
            p95LatencyMs <= 1000,
            $"Expected p95 latency <= 1000ms for 50 tables / 1000 copies, but measured p95={p95LatencyMs:F1}ms (max={sortedLatencies[^1]:F1}ms).");
    }
}