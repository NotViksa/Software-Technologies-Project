using System.Data;
using BoardGameCafe.Web.Application.Common;
using BoardGameCafe.Web.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace BoardGameCafe.Tests;

[Trait("Category", "Integration")]
public class SqlServerTransactionRunnerIntegrationTests : IClassFixture<SqlServerBookingTestFixture>
{
    private readonly SqlServerBookingTestFixture _fixture;

    public SqlServerTransactionRunnerIntegrationTests(SqlServerBookingTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_AfterResult_RestoresReadCommittedIsolationOnPooledConnection(bool succeeds)
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await using var seedDb = _fixture.CreateDbContext();
        var connectionString = seedDb.Database.GetDbConnection().ConnectionString;
        var builder = new SqlConnectionStringBuilder(connectionString)
        {
            MaxPoolSize = 1,
            MinPoolSize = 1
        };
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(builder.ConnectionString)
            .Options;
        await using var db = new AppDbContext(options);
        var runner = new SqlServerTransactionRunner(db);

        var result = await runner.ExecuteAsync(
            Guid.NewGuid(),
            new DateTime(2026, 12, 19),
            _ => Task.FromResult(succeeds
                ? Result<int>.Success(1)
                : Result<int>.Failure(ErrorCodes.ReservationConflict, "Test failure.")),
            CancellationToken.None);

        Assert.Equal(succeeds, result.IsSuccess);
        Assert.Equal(2, await ReadIsolationLevelAsync(db));
    }

    private static async Task<int> ReadIsolationLevelAsync(AppDbContext db)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID";
        var value = await command.ExecuteScalarAsync();
        return Convert.ToInt32(value);
    }
}
