using BoardGameCafe.Web.Application.Abstractions;
using BoardGameCafe.Web.Domain.Entities;
using BoardGameCafe.Web.Domain.Enums;
using BoardGameCafe.Web.Infrastructure.Email;
using BoardGameCafe.Web.Infrastructure.Persistence;
using BoardGameCafe.Web.Infrastructure.Services;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BoardGameCafe.Tests;

public class SqlServerBookingTestFixture : IAsyncLifetime
{
    private readonly string _databaseName = $"BoardGameCafe_Test_{Guid.NewGuid():N}";
    private string? _connectionString;
    
    public bool IsAvailable => _connectionString is not null;
    
    public async Task InitializeAsync()
    {
        var serverBaseConnectionString = await ResolveReachableServerAsync();
        if (serverBaseConnectionString is null)
        {
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TEST_SQLSERVER_CONNECTION_STRING")))
            {
                throw new InvalidOperationException(
                    "TEST_SQLSERVER_CONNECTION_STRING is set, but the SQL Server instance is not reachable.");
            }

            if (string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            
            throw new InvalidOperationException(
            "No reachable SQL Server instance found. Start SQL Server (e.g., 'docker compose up -d sqlserver' or LocalDB) or set TEST_SQLSERVER_CONNECTION_STRING before running SQL Server integration tests.");
        }
        
        var builder = new SqlConnectionStringBuilder(serverBaseConnectionString)
        {
            InitialCatalog = _databaseName
        };
        _connectionString = builder.ConnectionString;
        
        await using var db = CreateDbContext();
        await db.Database.EnsureCreatedAsync();
    }
    
    public async Task DisposeAsync()
    {
        if (_connectionString is null)
        {
            return;
        }
        
        await using var db = CreateDbContext();
        await db.Database.EnsureDeletedAsync();
    }
    
    public AppDbContext CreateDbContext()
    {
        if (_connectionString is null)
        {
            throw new InvalidOperationException("SQL Server test fixture was not initialized.");
        }
        
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(_connectionString)
            .Options;
        
        return new AppDbContext(options);
    }
    
    private static async Task<string?> ResolveReachableServerAsync()
    {
        var config = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddUserSecrets(typeof(AppDbContext).Assembly, optional: true)
            .AddEnvironmentVariables()
            .Build();
        
        var candidates = new[]
            {
                Environment.GetEnvironmentVariable("TEST_SQLSERVER_CONNECTION_STRING"),
                config.GetConnectionString("DefaultConnection"),
                @"Server=(localdb)\mssqllocaldb;Database=master;Trusted_Connection=True;TrustServerCertificate=True"
            }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct();
        
        foreach (var candidate in candidates)
        {
            try
            {
                var builder = new SqlConnectionStringBuilder(candidate)
                {
                    InitialCatalog = "master",
                    ConnectTimeout = 2
                };
                
                await using var connection = new SqlConnection(builder.ConnectionString);
                await connection.OpenAsync();
                return builder.ConnectionString;
            }
            catch
            {
                // Try next SQL Server candidate
            }
        }
        
        return null;
    }
    
    public static BookingService CreateBookingService(
        AppDbContext db,
        Guid? actingUserId = null,
        bool isStaff = false,
        ILogger<ReservationEmailOutbox>? emailOutboxLogger = null)
    {
        var userContext = new TestUserContext
        {
            UserId = actingUserId,
            IsAuthenticated = actingUserId.HasValue,
            IsStaff = isStaff,
            IsManager = false,
            DisplayName = isStaff ? "Staff" : "Customer"
        };
        
        return new BookingService(
            db,
            new SqlServerTransactionRunner(db),
            userContext,
            CreateEmailOutbox(db, emailOutboxLogger));
    }

    public static EmailOptions CreateEmailOptions() => new()
    {
        Brevo = new BrevoOptions
        {
            SenderEmail = "noreply@boardgamecafe.test",
            SenderName = "BoardGame Café",
            BaseUrl = "https://api.brevo.test/v3/"
        },
        Outbox = new OutboxOptions
        {
            Enabled = false,
            TimeZoneId = "Europe/Sofia",
            MessageTtlHours = 24
        }
    };

    public static ReservationEmailOutbox CreateEmailOutbox(
        AppDbContext db,
        ILogger<ReservationEmailOutbox>? logger = null)
    {
        return new ReservationEmailOutbox(
            db,
            Options.Create(CreateEmailOptions()),
            TimeProvider.System,
            logger ?? NullLogger<ReservationEmailOutbox>.Instance);
    }
    
    public async Task ResetDataAsync()
    {
        await using var db = CreateDbContext();
        
        db.EmailOutboxMessages.RemoveRange(db.EmailOutboxMessages);
        db.ReservationGames.RemoveRange(db.ReservationGames);
        db.Sessions.RemoveRange(db.Sessions);
        db.Loans.RemoveRange(db.Loans);
        db.Reservations.RemoveRange(db.Reservations);
        db.GameCopies.RemoveRange(db.GameCopies);
        db.Games.RemoveRange(db.Games);
        db.Tables.RemoveRange(db.Tables);
        db.Zones.RemoveRange(db.Zones);
        db.Cafes.RemoveRange(db.Cafes);
        db.Users.RemoveRange(db.Users);
        db.AuditLogs.RemoveRange(db.AuditLogs);
        
        await db.SaveChangesAsync();
    }
    
    public async Task<SeededScenario> SeedSingleTableScenarioAsync(bool includeGameCopy = true)
    {
        await ResetDataAsync();
        await using var db = CreateDbContext();
        
        var cafe = new Cafe
        {
            Name = "BoardGame Café Sofia",
            Address = "10 Vitosha Blvd",
            OpeningTime = new TimeSpan(10, 0, 0),
            ClosingTime = new TimeSpan(23, 0, 0),
            IsActive = true
        };
        
        var zone = new Zone { Name = "Main Hall", IsActive = true };
        var table = new Table { Zone = zone, ZoneId = zone.Id, Name = "T1", Capacity = 4, IsActive = true };
        
        var customer = new ApplicationUser
        {
            UserName = $"customer-{Guid.NewGuid():N}@local.test",
            Email = $"customer-{Guid.NewGuid():N}@local.test",
            DisplayName = "Integration Test Customer"
        };
        
        db.Cafes.Add(cafe);
        db.Zones.Add(zone);
        db.Tables.Add(table);
        db.Users.Add(customer);
        
        Game? game = null;
        GameCopy? copy = null;
        
        if (includeGameCopy)
        {
            game = new Game
            {
                Title = "Catan",
                MinPlayers = 3,
                MaxPlayers = 4,
                DurationMinutes = 90,
                IsActive = true
            };
            
            copy = new GameCopy
            {
                Game = game,
                GameId = game.Id,
                InventoryCode = "CATAN-01",
                Condition = GameCondition.New,
                Status = GameCopyStatus.Available
            };
            
            db.Games.Add(game);
            db.GameCopies.Add(copy);
        }
        
        await db.SaveChangesAsync();
        
        return new SeededScenario(cafe.Id, table.Id, customer.Id, game?.Id, copy?.Id);
    }
    
    public async Task<SeededScenario> SeedScaleScenarioAsync(int tableCount = 50, int gameCount = 50, int copiesPerGame = 20)
    {
        await ResetDataAsync();
        await using var db = CreateDbContext();
        
        var cafe = new Cafe
        {
            Name = "BoardGame Café Sofia",
            Address = "10 Vitosha Blvd",
            OpeningTime = new TimeSpan(10, 0, 0),
            ClosingTime = new TimeSpan(23, 0, 0),
            IsActive = true
        };
        
        var zone = new Zone { Name = "Main Hall", IsActive = true };
        var customer = new ApplicationUser
        {
            UserName = $"scale-customer-{Guid.NewGuid():N}@local.test",
            Email = $"scale-customer-{Guid.NewGuid():N}@local.test",
            DisplayName = "Scale Test Customer"
        };
        
        var tables = Enumerable.Range(1, tableCount)
            .Select(i => new Table
            {
                Zone = zone,
                ZoneId = zone.Id,
                Name = $"T{i:D2}",
                Capacity = 4,
                IsActive = true
            })
            .ToList();
        
        var games = new List<Game>(gameCount);
        var copies = new List<GameCopy>(gameCount * copiesPerGame);
        
        for (var g = 1; g <= gameCount; g++)
        {
            var game = new Game
            {
                Title = $"Scale Game {g:D2}",
                MinPlayers = 2,
                MaxPlayers = 6,
                DurationMinutes = 60,
                IsActive = true
            };
            games.Add(game);
            
            for (var c = 1; c <= copiesPerGame; c++)
            {
                copies.Add(new GameCopy
                {
                    Game = game,
                    GameId = game.Id,
                    InventoryCode = $"G{g:D2}-C{c:D3}",
                    Condition = GameCondition.New,
                    Status = GameCopyStatus.Available
                });
            }
        }
        
        db.Cafes.Add(cafe);
        db.Zones.Add(zone);
        db.Users.Add(customer);
        db.Tables.AddRange(tables);
        db.Games.AddRange(games);
        db.GameCopies.AddRange(copies);
        
        await db.SaveChangesAsync();
        
        return new SeededScenario(cafe.Id, tables[0].Id, customer.Id, games[0].Id, copies[0].Id);
    }
    
    public sealed record SeededScenario(
        Guid CafeId,
        Guid TableId,
        Guid CustomerId,
        Guid? GameId,
        Guid? GameCopyId);
    
    private sealed class TestUserContext : ICurrentUserContext
    {
        public Guid? UserId { get; init; }
        public bool IsAuthenticated { get; init; }
        public bool IsManager { get; init; }
        public bool IsStaff { get; init; }
        public string? DisplayName { get; init; }
    }
}
