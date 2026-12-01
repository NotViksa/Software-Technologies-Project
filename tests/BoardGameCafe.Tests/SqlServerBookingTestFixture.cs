using BoardGameCafe.Web.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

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
            if (string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            
            throw new InvalidOperationException(
            "No reachable SQL Server instance found. Start SQL Server (e.g., 'docker compose up -d sqlserver' or LocalDB) " +
            "or set TEST_SQLSERVER_CONNECTION_STRING before running SQL Server integration tests.");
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
        var candidates = new List<string>();
        
        var envConnection = Environment.GetEnvironmentVariable("TEST_SQLSERVER_CONNECTION_STRING");
        if (!string.IsNullOrWhiteSpace(envConnection))
        {
            candidates.Add(envConnection);
        }
        
        candidates.Add(@"Server=(localdb)\mssqllocaldb;Database=master;Trusted_Connection=True;TrustServerCertificate=True;Connect Timeout=2");
        candidates.Add("Server=localhost,1433;Database=master;User Id=sa;Password=Your_password123;TrustServerCertificate=True;Connect Timeout=2");
        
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
}