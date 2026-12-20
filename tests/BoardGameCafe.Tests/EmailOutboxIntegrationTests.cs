using System.Text.Json;
using BoardGameCafe.Web.Application.Common;
using BoardGameCafe.Web.Application.Dtos;
using BoardGameCafe.Web.Domain.Entities;
using BoardGameCafe.Web.Domain.Enums;
using BoardGameCafe.Web.Infrastructure.Email;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace BoardGameCafe.Tests;

[Trait("Category", "Integration")]
public class EmailOutboxIntegrationTests : IClassFixture<SqlServerBookingTestFixture>
{
    private static readonly DateTime TargetDate = new(2026, 12, 1);
    private static readonly DateTimeOffset NowOffset = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTime NowUtc = NowOffset.UtcDateTime;

    private readonly SqlServerBookingTestFixture _fixture;

    public EmailOutboxIntegrationTests(SqlServerBookingTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task CreateAsync_ValidReservation_CreatesSinglePendingCreatedMessageWithSnapshot()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        var scenario = await _fixture.SeedSingleTableScenarioAsync(includeGameCopy: true);
        await using var db = _fixture.CreateDbContext();
        var service = SqlServerBookingTestFixture.CreateBookingService(db, scenario.CustomerId);
        var command = new CreateReservationCommand(
            CustomerUserId: scenario.CustomerId,
            StartAt: TargetDate.AddHours(14),
            EndAt: TargetDate.AddHours(16),
            PartySize: 4,
            GameId: scenario.GameId,
            Notes: "<b>private note</b>",
            CafeId: scenario.CafeId);

        var result = await service.CreateAsync(command, CancellationToken.None);

        Assert.True(result.IsSuccess, $"{result.ErrorCode}: {result.ErrorMessage}");
        await using var verifyDb = _fixture.CreateDbContext();
        var message = await verifyDb.EmailOutboxMessages.SingleAsync();
        Assert.Equal(result.Value!.Id, message.ReservationId);
        Assert.Equal($"reservation:{message.ReservationId}:created:v1", message.DeduplicationKey);
        Assert.Equal("reservation-created", message.TemplateKey);
        Assert.Equal(1, message.TemplateVersion);
        Assert.Equal(EmailOutboxStatus.Pending, message.Status);
        Assert.Equal(0, message.AttemptCount);
        Assert.True(message.NextAttemptAt <= DateTime.UtcNow.AddSeconds(5));
        Assert.True(message.ExpiresAt > message.NextAttemptAt);
        Assert.Null(message.ClaimToken);
        Assert.Null(message.LockedUntil);
        Assert.Null(message.SentAt);
        Assert.Null(message.BrevoMessageId);
        Assert.Null(message.LastErrorCode);
        Assert.Null(message.LastErrorMessage);

        var customer = await verifyDb.Users.SingleAsync(user => user.Id == scenario.CustomerId);
        Assert.Equal(customer.Email, message.RecipientEmail);
        Assert.Equal(customer.DisplayName, message.RecipientName);

        Assert.Contains("T1", message.TemplateDataJson);
        Assert.Contains("Main Hall", message.TemplateDataJson);
        Assert.Contains("Catan", message.TemplateDataJson);
        Assert.DoesNotContain("private note", message.TemplateDataJson);
        Assert.DoesNotContain(customer.Email!, message.TemplateDataJson);

        var snapshot = JsonSerializer.Deserialize<ReservationEmailSnapshot>(
            message.TemplateDataJson,
            EmailNotificationJson.Options);
        Assert.NotNull(snapshot);
        Assert.Equal("Europe/Sofia", snapshot!.TimeZoneId);
        Assert.Equal("BoardGame Café", snapshot.CafeName);
        Assert.Equal(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc), snapshot.StartAtUtc);
        Assert.Equal(new DateTime(2026, 12, 1, 14, 0, 0, DateTimeKind.Utc), snapshot.EndAtUtc);
        Assert.Equal(4, snapshot.PartySize);
        Assert.Equal("Catan", snapshot.GameTitle);
        Assert.True(snapshot.IsCopyGuaranteed);
    }

    [Fact]
    public async Task CreateAsync_InvalidOrRejectedRequest_CreatesNoOutboxMessage()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        var scenario = await _fixture.SeedSingleTableScenarioAsync(includeGameCopy: false);
        await using (var invalidDb = _fixture.CreateDbContext())
        {
            var service = SqlServerBookingTestFixture.CreateBookingService(invalidDb, scenario.CustomerId);
            var invalid = await service.CreateAsync(
                new CreateReservationCommand(
                    scenario.CustomerId,
                    TargetDate.AddHours(14),
                    TargetDate.AddHours(16),
                    PartySize: 0,
                    CafeId: scenario.CafeId),
                CancellationToken.None);
            Assert.True(invalid.IsFailure);
            Assert.Equal(ErrorCodes.ValidationError, invalid.ErrorCode);
        }

        await using (var verifyDb = _fixture.CreateDbContext())
        {
            Assert.Equal(0, await verifyDb.EmailOutboxMessages.CountAsync());
        }

        await using (var firstDb = _fixture.CreateDbContext())
        {
            var first = await SqlServerBookingTestFixture
                .CreateBookingService(firstDb, scenario.CustomerId)
                .CreateAsync(
                    new CreateReservationCommand(
                        scenario.CustomerId,
                        TargetDate.AddHours(14),
                        TargetDate.AddHours(16),
                        PartySize: 4,
                        CafeId: scenario.CafeId),
                    CancellationToken.None);
            Assert.True(first.IsSuccess);
        }

        await using (var conflictDb = _fixture.CreateDbContext())
        {
            var conflict = await SqlServerBookingTestFixture
                .CreateBookingService(conflictDb, scenario.CustomerId)
                .CreateAsync(
                    new CreateReservationCommand(
                        scenario.CustomerId,
                        TargetDate.AddHours(14).AddMinutes(30),
                        TargetDate.AddHours(16).AddMinutes(30),
                        PartySize: 2,
                        CafeId: scenario.CafeId),
                    CancellationToken.None);
            Assert.True(conflict.IsFailure);
            Assert.Equal(ErrorCodes.ReservationConflict, conflict.ErrorCode);
        }

        await using (var verifyDb = _fixture.CreateDbContext())
        {
            Assert.Equal(1, await verifyDb.EmailOutboxMessages.CountAsync());
        }
    }

    [Fact]
    public async Task ChangeStatusAsync_ConfirmAndCancel_CreateMatchingMessagesAndIgnoreRejectedAttempts()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        var scenario = await _fixture.SeedSingleTableScenarioAsync(includeGameCopy: true);
        Guid reservationId;
        await using (var createDb = _fixture.CreateDbContext())
        {
            var created = await SqlServerBookingTestFixture
                .CreateBookingService(createDb, scenario.CustomerId)
                .CreateAsync(
                    new CreateReservationCommand(
                        scenario.CustomerId,
                        TargetDate.AddHours(14),
                        TargetDate.AddHours(16),
                        PartySize: 4,
                        GameId: scenario.GameId,
                        CafeId: scenario.CafeId),
                    CancellationToken.None);
            Assert.True(created.IsSuccess);
            reservationId = created.Value!.Id;
        }

        await using (var confirmDb = _fixture.CreateDbContext())
        {
            var confirmed = await SqlServerBookingTestFixture
                .CreateBookingService(confirmDb, scenario.CustomerId, isStaff: true)
                .ChangeStatusAsync(reservationId, ReservationStatus.Confirmed, CancellationToken.None);
            Assert.True(confirmed.IsSuccess);
        }

        await using (var verifyDb = _fixture.CreateDbContext())
        {
            var rows = await verifyDb.EmailOutboxMessages.Where(m => m.ReservationId == reservationId).ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.Contains(rows, m =>
                m.TemplateKey == "reservation-created" &&
                m.DeduplicationKey == $"reservation:{reservationId}:created:v1");
            Assert.Contains(rows, m =>
                m.TemplateKey == "reservation-confirmed" &&
                m.DeduplicationKey == $"reservation:{reservationId}:confirmed:v1");
            Assert.All(rows, m => Assert.Equal(EmailOutboxStatus.Pending, m.Status));
        }

        await using (var invalidDb = _fixture.CreateDbContext())
        {
            var invalid = await SqlServerBookingTestFixture
                .CreateBookingService(invalidDb, scenario.CustomerId, isStaff: true)
                .ChangeStatusAsync(reservationId, ReservationStatus.Completed, CancellationToken.None);
            Assert.True(invalid.IsFailure);
            Assert.Equal(ErrorCodes.InvalidStateTransition, invalid.ErrorCode);
        }

        await using (var forbiddenDb = _fixture.CreateDbContext())
        {
            var forbidden = await SqlServerBookingTestFixture
                .CreateBookingService(forbiddenDb, Guid.NewGuid())
                .CancelAsync(reservationId, CancellationToken.None);
            Assert.True(forbidden.IsFailure);
            Assert.Equal(ErrorCodes.Forbidden, forbidden.ErrorCode);
        }

        await using (var verifyDb = _fixture.CreateDbContext())
        {
            Assert.Equal(2, await verifyDb.EmailOutboxMessages.CountAsync(m => m.ReservationId == reservationId));
        }

        await using (var cancelDb = _fixture.CreateDbContext())
        {
            var cancelled = await SqlServerBookingTestFixture
                .CreateBookingService(cancelDb, scenario.CustomerId)
                .CancelAsync(reservationId, CancellationToken.None);
            Assert.True(cancelled.IsSuccess);
        }

        await using (var verifyDb = _fixture.CreateDbContext())
        {
            var rows = await verifyDb.EmailOutboxMessages.Where(m => m.ReservationId == reservationId).ToListAsync();
            Assert.Equal(3, rows.Count);
            Assert.Contains(rows, m =>
                m.TemplateKey == "reservation-cancelled" &&
                m.DeduplicationKey == $"reservation:{reservationId}:cancelled:v1");
            Assert.Equal(ReservationStatus.Cancelled, (await verifyDb.Reservations.FindAsync(reservationId))!.Status);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-an-email")]
    public async Task CreateAsync_WithMissingOrInvalidCustomerEmail_PersistsReservationWithoutOutboxOrAddressInLog(
        string? email)
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        var scenario = await _fixture.SeedSingleTableScenarioAsync(includeGameCopy: false);
        await using (var updateDb = _fixture.CreateDbContext())
        {
            var customer = await updateDb.Users.SingleAsync(user => user.Id == scenario.CustomerId);
            customer.Email = email;
            await updateDb.SaveChangesAsync();
        }

        var logger = new RecordingLogger<ReservationEmailOutbox>();
        await using var db = _fixture.CreateDbContext();
        var service = SqlServerBookingTestFixture.CreateBookingService(
            db,
            scenario.CustomerId,
            emailOutboxLogger: logger);

        var result = await service.CreateAsync(
            new CreateReservationCommand(
                scenario.CustomerId,
                TargetDate.AddHours(14),
                TargetDate.AddHours(16),
                PartySize: 4,
                CafeId: scenario.CafeId),
            CancellationToken.None);

        Assert.True(result.IsSuccess, $"{result.ErrorCode}: {result.ErrorMessage}");
        await using var verifyDb = _fixture.CreateDbContext();
        Assert.Equal(1, await verifyDb.Reservations.CountAsync());
        Assert.Equal(0, await verifyDb.EmailOutboxMessages.CountAsync());
        Assert.Contains(logger.Messages, text => text.Contains(result.Value!.Id.ToString()));
        if (!string.IsNullOrWhiteSpace(email))
        {
            Assert.DoesNotContain(logger.Messages, text => text.Contains(email));
        }
    }

    [Fact]
    public async Task ScheduleAsync_SameEventTwice_DoesNotCreateSecondRow()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        var scenario = await _fixture.SeedSingleTableScenarioAsync(includeGameCopy: true);
        ReservationDto reservation;
        await using (var createDb = _fixture.CreateDbContext())
        {
            var created = await SqlServerBookingTestFixture
                .CreateBookingService(createDb, scenario.CustomerId)
                .CreateAsync(
                    new CreateReservationCommand(
                        scenario.CustomerId,
                        TargetDate.AddHours(14),
                        TargetDate.AddHours(16),
                        PartySize: 4,
                        GameId: scenario.GameId,
                        CafeId: scenario.CafeId),
                    CancellationToken.None);
            Assert.True(created.IsSuccess);
            reservation = created.Value!;
        }

        await using (var duplicateDb = _fixture.CreateDbContext())
        {
            var outbox = SqlServerBookingTestFixture.CreateEmailOutbox(duplicateDb);
            var request = new ReservationEmailRequest(
                reservation.Id,
                ReservationEmailEvent.Created,
                scenario.CustomerId,
                reservation.TableId,
                reservation.StartAt,
                reservation.EndAt,
                reservation.PartySize,
                reservation.GameId,
                reservation.IsCopyGuaranteed);
            await outbox.ScheduleAsync(request, CancellationToken.None);
            await duplicateDb.SaveChangesAsync();
        }

        await using var verifyDb = _fixture.CreateDbContext();
        Assert.Equal(1, await verifyDb.EmailOutboxMessages.CountAsync(m => m.ReservationId == reservation.Id));
    }

    [Fact]
    public async Task DeduplicationKey_IsUniqueInDatabase()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        var first = TestEmailData.CreatePending(NowUtc);
        var second = TestEmailData.CreatePending(NowUtc, message => message.DeduplicationKey = first.DeduplicationKey);
        await using var db = _fixture.CreateDbContext();
        db.EmailOutboxMessages.AddRange(first, second);

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task CreateAsync_WhenOutboxInsertFails_RollsBackReservation()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        var scenario = await _fixture.SeedSingleTableScenarioAsync(includeGameCopy: false);
        await CreateFailingOutboxTriggerAsync();
        try
        {
            await using var db = _fixture.CreateDbContext();
            var service = SqlServerBookingTestFixture.CreateBookingService(db, scenario.CustomerId);
            var command = new CreateReservationCommand(
                scenario.CustomerId,
                TargetDate.AddHours(14),
                TargetDate.AddHours(16),
                PartySize: 4,
                CafeId: scenario.CafeId);

            await Assert.ThrowsAsync<DbUpdateException>(
                () => service.CreateAsync(command, CancellationToken.None));
        }
        finally
        {
            await DropFailingOutboxTriggerAsync();
        }

        await using var verifyDb = _fixture.CreateDbContext();
        Assert.Equal(0, await verifyDb.Reservations.CountAsync());
        Assert.Equal(0, await verifyDb.EmailOutboxMessages.CountAsync());
    }

    [Fact]
    public async Task ChangeStatusAsync_WhenOutboxInsertFails_RollsBackStatusChange()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        var scenario = await _fixture.SeedSingleTableScenarioAsync(includeGameCopy: false);
        Guid reservationId;
        await using (var createDb = _fixture.CreateDbContext())
        {
            var created = await SqlServerBookingTestFixture
                .CreateBookingService(createDb, scenario.CustomerId)
                .CreateAsync(
                    new CreateReservationCommand(
                        scenario.CustomerId,
                        TargetDate.AddHours(14),
                        TargetDate.AddHours(16),
                        PartySize: 4,
                        CafeId: scenario.CafeId),
                    CancellationToken.None);
            Assert.True(created.IsSuccess);
            reservationId = created.Value!.Id;
        }

        await CreateFailingOutboxTriggerAsync();
        try
        {
            await using var confirmDb = _fixture.CreateDbContext();
            var service = SqlServerBookingTestFixture.CreateBookingService(
                confirmDb,
                scenario.CustomerId,
                isStaff: true);

            await Assert.ThrowsAsync<DbUpdateException>(
                () => service.ChangeStatusAsync(reservationId, ReservationStatus.Confirmed, CancellationToken.None));
        }
        finally
        {
            await DropFailingOutboxTriggerAsync();
        }

        await using var verifyDb = _fixture.CreateDbContext();
        var reservation = await verifyDb.Reservations.SingleAsync(item => item.Id == reservationId);
        Assert.Equal(ReservationStatus.Pending, reservation.Status);
        var outbox = await verifyDb.EmailOutboxMessages.Where(m => m.ReservationId == reservationId).ToListAsync();
        Assert.Single(outbox);
        Assert.Equal("reservation-created", outbox[0].TemplateKey);
    }

    [Fact]
    public async Task ChangeStatusAsync_TwoConcurrentConfirmations_CreateSingleConfirmedMessage()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        var scenario = await _fixture.SeedSingleTableScenarioAsync(includeGameCopy: false);
        Guid reservationId;
        await using (var createDb = _fixture.CreateDbContext())
        {
            var created = await SqlServerBookingTestFixture
                .CreateBookingService(createDb, scenario.CustomerId)
                .CreateAsync(
                    new CreateReservationCommand(
                        scenario.CustomerId,
                        TargetDate.AddHours(14),
                        TargetDate.AddHours(16),
                        PartySize: 4,
                        CafeId: scenario.CafeId),
                    CancellationToken.None);
            Assert.True(created.IsSuccess);
            reservationId = created.Value!.Id;
        }

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 2)
            .Select(_ => Task.Run(async () =>
            {
                await gate.Task;
                await using var db = _fixture.CreateDbContext();
                var service = SqlServerBookingTestFixture.CreateBookingService(
                    db,
                    scenario.CustomerId,
                    isStaff: true);
                return await service.ChangeStatusAsync(reservationId, ReservationStatus.Confirmed, CancellationToken.None);
            }))
            .ToArray();
        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.Single(results, result => result.IsSuccess);
        await using var verifyDb = _fixture.CreateDbContext();
        var reservation = await verifyDb.Reservations.SingleAsync(item => item.Id == reservationId);
        Assert.Equal(ReservationStatus.Confirmed, reservation.Status);
        var rows = await verifyDb.EmailOutboxMessages.Where(m => m.ReservationId == reservationId).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.Single(rows, m => m.TemplateKey == "reservation-confirmed");
    }

    [Fact]
    public async Task ClaimDueAsync_TwoWorkers_DoNotClaimTheSameMessage()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        var inserted = await InsertPendingAsync();
        await using var firstDb = _fixture.CreateDbContext();
        await using var secondDb = _fixture.CreateDbContext();
        var first = TestEmailData.CreateDispatcher(firstDb, new StubBrevoEmailClient());
        var second = TestEmailData.CreateDispatcher(secondDb, new StubBrevoEmailClient());

        var firstClaimed = await first.ClaimDueAsync(NowUtc, 20, CancellationToken.None);
        var secondClaimed = await second.ClaimDueAsync(NowUtc, 20, CancellationToken.None);

        Assert.Single(firstClaimed);
        Assert.Empty(secondClaimed);
        var stored = await LoadMessageAsync(inserted.Id);
        Assert.Equal(EmailOutboxStatus.Processing, stored.Status);
        Assert.Equal(1, stored.AttemptCount);
        Assert.NotNull(stored.ClaimToken);
        Assert.NotNull(stored.LockedUntil);
    }

    [Fact]
    public async Task ClaimDueAsync_SkipsFutureNotDueExpiredAndExhaustedMessages()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        await InsertPendingAsync(message => message.NextAttemptAt = NowUtc.AddMinutes(1));
        await InsertPendingAsync(message =>
        {
            message.NextAttemptAt = NowUtc.AddMinutes(-1);
            message.ExpiresAt = NowUtc.AddSeconds(-1);
        });
        await InsertPendingAsync(message =>
        {
            message.NextAttemptAt = NowUtc.AddMinutes(-1);
            message.AttemptCount = 5;
        });
        await using var db = _fixture.CreateDbContext();
        var dispatcher = TestEmailData.CreateDispatcher(db, new StubBrevoEmailClient());

        var claimed = await dispatcher.ClaimDueAsync(NowUtc, 20, CancellationToken.None);

        Assert.Empty(claimed);
    }

    [Fact]
    public async Task RecoverExpiredLeasesAsync_RequeuesMessageWithPreservedAttemptCount()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        var inserted = await InsertPendingAsync(message =>
        {
            message.Status = EmailOutboxStatus.Processing;
            message.AttemptCount = 2;
            message.LockedUntil = NowUtc.AddMinutes(-1);
            message.ClaimToken = Guid.NewGuid();
        });
        await using var db = _fixture.CreateDbContext();
        var dispatcher = TestEmailData.CreateDispatcher(db, new StubBrevoEmailClient());

        var recovered = await dispatcher.RecoverExpiredLeasesAsync(NowUtc, CancellationToken.None);

        Assert.Equal(1, recovered);
        var stored = await LoadMessageAsync(inserted.Id);
        Assert.Equal(EmailOutboxStatus.Pending, stored.Status);
        Assert.Equal(2, stored.AttemptCount);
        Assert.Equal(NowUtc, stored.NextAttemptAt);
        Assert.Null(stored.ClaimToken);
        Assert.Null(stored.LockedUntil);

        var claimed = await dispatcher.ClaimDueAsync(NowUtc, 20, CancellationToken.None);
        Assert.Single(claimed);
        Assert.Equal(3, (await LoadMessageAsync(inserted.Id)).AttemptCount);
    }

    [Fact]
    public async Task RecoverExpiredLeasesAsync_ExhaustedOrExpiredLease_MarksFailed()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        var exhausted = await InsertPendingAsync(message =>
        {
            message.Status = EmailOutboxStatus.Processing;
            message.AttemptCount = 5;
            message.LockedUntil = NowUtc.AddMinutes(-1);
            message.ClaimToken = Guid.NewGuid();
        });
        var expired = await InsertPendingAsync(message =>
        {
            message.Status = EmailOutboxStatus.Processing;
            message.AttemptCount = 1;
            message.LockedUntil = NowUtc.AddMinutes(-1);
            message.ClaimToken = Guid.NewGuid();
            message.ExpiresAt = NowUtc.AddMinutes(-1);
        });
        await using var db = _fixture.CreateDbContext();
        var dispatcher = TestEmailData.CreateDispatcher(db, new StubBrevoEmailClient());

        var recovered = await dispatcher.RecoverExpiredLeasesAsync(NowUtc, CancellationToken.None);

        Assert.Equal(2, recovered);
        var storedExhausted = await LoadMessageAsync(exhausted.Id);
        var storedExpired = await LoadMessageAsync(expired.Id);
        Assert.Equal(EmailOutboxStatus.Failed, storedExhausted.Status);
        Assert.Equal(5, storedExhausted.AttemptCount);
        Assert.Equal(EmailOutboxStatus.Failed, storedExpired.Status);
        Assert.Equal(1, storedExpired.AttemptCount);
        Assert.Null(storedExhausted.ClaimToken);
        Assert.Null(storedExpired.ClaimToken);
    }

    [Fact]
    public async Task ProcessBatchAsync_ExpiredMessage_IsFailedWithoutCallingBrevo()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        var inserted = await InsertPendingAsync(message =>
        {
            message.NextAttemptAt = NowUtc.AddMinutes(-1);
            message.ExpiresAt = NowUtc.AddMinutes(-1);
        });
        var client = new StubBrevoEmailClient();
        await using var db = _fixture.CreateDbContext();
        var dispatcher = TestEmailData.CreateDispatcher(db, client, TestEmailOptions.Create(), new FakeTimeProvider(NowOffset));

        var result = await dispatcher.ProcessBatchAsync(CancellationToken.None);

        Assert.Equal(1, result.Expired);
        Assert.Equal(0, result.Claimed);
        Assert.Equal(0, result.Sent);
        Assert.Empty(client.Sent);
        var stored = await LoadMessageAsync(inserted.Id);
        Assert.Equal(EmailOutboxStatus.Failed, stored.Status);
        Assert.Equal(EmailOutboxErrorCodes.Expired, stored.LastErrorCode);
        Assert.Null(stored.SentAt);
    }

    [Fact]
    public async Task ProcessBatchAsync_Success_MarksSentWithBrevoMessageId()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        var inserted = await InsertPendingAsync();
        var client = new StubBrevoEmailClient
        {
            Handler = (_, _) => Task.FromResult(new BrevoEmailResult(BrevoDeliveryOutcome.Success, MessageId: "brevo-123"))
        };
        var time = new FakeTimeProvider(NowOffset);
        await using var db = _fixture.CreateDbContext();
        var dispatcher = TestEmailData.CreateDispatcher(db, client, TestEmailOptions.Create(), time);

        var result = await dispatcher.ProcessBatchAsync(CancellationToken.None);

        Assert.Equal(1, result.Claimed);
        Assert.Equal(1, result.Sent);
        Assert.Equal(0, result.Failed);
        Assert.Single(client.Sent);
        var stored = await LoadMessageAsync(inserted.Id);
        Assert.Equal(EmailOutboxStatus.Sent, stored.Status);
        Assert.Equal("brevo-123", stored.BrevoMessageId);
        Assert.Equal(NowUtc, stored.SentAt);
        Assert.Equal(1, stored.AttemptCount);
        Assert.Null(stored.ClaimToken);
        Assert.Null(stored.LockedUntil);
        Assert.Null(stored.LastErrorCode);
        Assert.Null(stored.LastErrorMessage);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(422)]
    public async Task ProcessBatchAsync_PermanentFailure_MarksFailedWithoutRetry(int statusCode)
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        var inserted = await InsertPendingAsync();
        var client = new StubBrevoEmailClient
        {
            Handler = (_, _) => Task.FromResult(new BrevoEmailResult(
                BrevoDeliveryOutcome.PermanentFailure,
                ErrorCode: $"http-{statusCode}",
                ErrorMessage: "Bad request."))
        };
        var time = new FakeTimeProvider(NowOffset);
        await using var db = _fixture.CreateDbContext();
        var dispatcher = TestEmailData.CreateDispatcher(db, client, TestEmailOptions.Create(), time);

        var result = await dispatcher.ProcessBatchAsync(CancellationToken.None);

        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.Retried);
        var stored = await LoadMessageAsync(inserted.Id);
        Assert.Equal(EmailOutboxStatus.Failed, stored.Status);
        Assert.Equal($"http-{statusCode}", stored.LastErrorCode);
        Assert.Equal(1, stored.AttemptCount);
        Assert.Null(stored.SentAt);

        var second = await dispatcher.ProcessBatchAsync(CancellationToken.None);
        Assert.Equal(0, second.Claimed);
        Assert.Single(client.Sent);
    }

    [Fact]
    public async Task ProcessBatchAsync_TransientFailure_SchedulesExponentialBackoff()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        var inserted = await InsertPendingAsync();
        var client = new StubBrevoEmailClient
        {
            Handler = (_, _) => Task.FromResult(new BrevoEmailResult(
                BrevoDeliveryOutcome.TransientFailure,
                ErrorCode: "http-503",
                ErrorMessage: "Service unavailable."))
        };
        var time = new FakeTimeProvider(NowOffset);
        await using var db = _fixture.CreateDbContext();
        var dispatcher = TestEmailData.CreateDispatcher(db, client, TestEmailOptions.Create(), time);

        var first = await dispatcher.ProcessBatchAsync(CancellationToken.None);

        Assert.Equal(1, first.Retried);
        var stored = await LoadMessageAsync(inserted.Id);
        Assert.Equal(EmailOutboxStatus.Pending, stored.Status);
        Assert.Equal(1, stored.AttemptCount);
        Assert.Equal("http-503", stored.LastErrorCode);
        Assert.InRange((stored.NextAttemptAt - NowUtc).TotalSeconds, 53.9, 66.1);
        Assert.Null(stored.ClaimToken);
        Assert.Null(stored.LockedUntil);

        time.Advance(TimeSpan.FromMinutes(2));
        var secondNow = NowOffset.AddMinutes(2).UtcDateTime;
        var second = await dispatcher.ProcessBatchAsync(CancellationToken.None);

        Assert.Equal(1, second.Retried);
        var storedAgain = await LoadMessageAsync(inserted.Id);
        Assert.Equal(EmailOutboxStatus.Pending, storedAgain.Status);
        Assert.Equal(2, storedAgain.AttemptCount);
        Assert.InRange((storedAgain.NextAttemptAt - secondNow).TotalSeconds, 269.9, 330.1);
        Assert.Equal(2, client.Sent.Count);
    }

    [Fact]
    public async Task ProcessBatchAsync_TooManyRequests_RespectsRetryAfter()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        var inserted = await InsertPendingAsync();
        var client = new StubBrevoEmailClient
        {
            Handler = (_, _) => Task.FromResult(new BrevoEmailResult(
                BrevoDeliveryOutcome.TransientFailure,
                ErrorCode: "http-429",
                ErrorMessage: "Rate limit exceeded.",
                RetryAfter: TimeSpan.FromSeconds(90)))
        };
        await using var db = _fixture.CreateDbContext();
        var dispatcher = TestEmailData.CreateDispatcher(db, client, TestEmailOptions.Create(), new FakeTimeProvider(NowOffset));

        var result = await dispatcher.ProcessBatchAsync(CancellationToken.None);

        Assert.Equal(1, result.Retried);
        var stored = await LoadMessageAsync(inserted.Id);
        Assert.Equal(EmailOutboxStatus.Pending, stored.Status);
        Assert.Equal(NowUtc.AddSeconds(90), stored.NextAttemptAt);
        Assert.Equal("http-429", stored.LastErrorCode);
        Assert.Equal(1, stored.AttemptCount);
    }

    [Fact]
    public async Task ProcessBatchAsync_ExhaustedAttempts_MarksFailedAndStopsRetrying()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        var inserted = await InsertPendingAsync(message => message.AttemptCount = 4);
        var client = new StubBrevoEmailClient
        {
            Handler = (_, _) => Task.FromResult(new BrevoEmailResult(
                BrevoDeliveryOutcome.TransientFailure,
                ErrorCode: "http-503",
                ErrorMessage: "Service unavailable."))
        };
        var time = new FakeTimeProvider(NowOffset);
        await using var db = _fixture.CreateDbContext();
        var dispatcher = TestEmailData.CreateDispatcher(db, client, TestEmailOptions.Create(), time);

        var result = await dispatcher.ProcessBatchAsync(CancellationToken.None);

        Assert.Equal(1, result.Failed);
        Assert.Equal(0, result.Retried);
        var stored = await LoadMessageAsync(inserted.Id);
        Assert.Equal(EmailOutboxStatus.Failed, stored.Status);
        Assert.Equal(5, stored.AttemptCount);
        Assert.Equal("http-503", stored.LastErrorCode);
        Assert.Null(stored.SentAt);

        time.Advance(TimeSpan.FromHours(1));
        var second = await dispatcher.ProcessBatchAsync(CancellationToken.None);
        Assert.Equal(0, second.Claimed);
        Assert.Single(client.Sent);
    }

    [Fact]
    public async Task ProcessBatchAsync_ConfigurationFailure_RestoresAttemptsAndPausesRemainingBatch()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        var first = await InsertPendingAsync();
        var second = await InsertPendingAsync();
        var client = new StubBrevoEmailClient
        {
            Handler = (_, _) => Task.FromResult(new BrevoEmailResult(
                BrevoDeliveryOutcome.ConfigurationFailure,
                ErrorCode: "http-401",
                ErrorMessage: "Invalid API key."))
        };
        var time = new FakeTimeProvider(NowOffset);
        await using var db = _fixture.CreateDbContext();
        var dispatcher = TestEmailData.CreateDispatcher(db, client, TestEmailOptions.Create(), time);

        var result = await dispatcher.ProcessBatchAsync(CancellationToken.None);

        Assert.True(result.ConfigurationFailure);
        Assert.Equal(1, result.ConfigurationFailures);
        Assert.Equal(2, result.Claimed);
        Assert.Equal(0, result.Sent);
        Assert.Single(client.Sent);
        var messages = new[] { await LoadMessageAsync(first.Id), await LoadMessageAsync(second.Id) };
        Assert.All(messages, message =>
        {
            Assert.Equal(EmailOutboxStatus.Pending, message.Status);
            Assert.Equal(0, message.AttemptCount);
            Assert.Null(message.ClaimToken);
            Assert.Null(message.LockedUntil);
            Assert.InRange((message.NextAttemptAt - NowUtc).TotalSeconds, 59.9, 60.1);
        });
        Assert.Single(messages, message => message.LastErrorCode == "http-401");
    }

    [Fact]
    public async Task ProcessBatchAsync_MissingTemplate_MarksFailedWithoutCallingBrevo()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        var inserted = await InsertPendingAsync(message => message.TemplateKey = "reservation-unknown");
        var client = new StubBrevoEmailClient();
        await using var db = _fixture.CreateDbContext();
        var dispatcher = TestEmailData.CreateDispatcher(db, client, TestEmailOptions.Create(), new FakeTimeProvider(NowOffset));

        var result = await dispatcher.ProcessBatchAsync(CancellationToken.None);

        Assert.Equal(1, result.Failed);
        Assert.Empty(client.Sent);
        var stored = await LoadMessageAsync(inserted.Id);
        Assert.Equal(EmailOutboxStatus.Failed, stored.Status);
        Assert.Equal(EmailOutboxErrorCodes.TemplateNotFound, stored.LastErrorCode);
        Assert.Equal(1, stored.AttemptCount);
    }

    [Fact]
    public async Task ProcessBatchAsync_StaleClaimToken_CannotFinalizeMessage()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        var inserted = await InsertPendingAsync();
        var time = new FakeTimeProvider(NowOffset);
        Guid? newClaimToken = null;
        var client = new StubBrevoEmailClient
        {
            Handler = async (_, _) =>
            {
                await using (var expiryDb = _fixture.CreateDbContext())
                {
                    var tracked = await expiryDb.EmailOutboxMessages.SingleAsync(m => m.Id == inserted.Id);
                    tracked.LockedUntil = NowUtc.AddSeconds(-1);
                    await expiryDb.SaveChangesAsync();
                }

                await using var otherDb = _fixture.CreateDbContext();
                var otherDispatcher = TestEmailData.CreateDispatcher(
                    otherDb,
                    new StubBrevoEmailClient(),
                    TestEmailOptions.Create(),
                    time);
                await otherDispatcher.RecoverExpiredLeasesAsync(NowUtc, CancellationToken.None);
                var claimedByOther = await otherDispatcher.ClaimDueAsync(NowUtc, 10, CancellationToken.None);
                newClaimToken = Assert.Single(claimedByOther).ClaimToken;
                return new BrevoEmailResult(BrevoDeliveryOutcome.Success, MessageId: "late-id");
            }
        };
        await using var db = _fixture.CreateDbContext();
        var dispatcher = TestEmailData.CreateDispatcher(db, client, TestEmailOptions.Create(), time);

        var result = await dispatcher.ProcessBatchAsync(CancellationToken.None);

        Assert.Equal(0, result.Sent);
        Assert.NotNull(newClaimToken);
        var stored = await LoadMessageAsync(inserted.Id);
        Assert.Equal(EmailOutboxStatus.Processing, stored.Status);
        Assert.Equal(2, stored.AttemptCount);
        Assert.Equal(newClaimToken, stored.ClaimToken);
        Assert.Null(stored.SentAt);
        Assert.Null(stored.BrevoMessageId);
    }

    [Fact]
    public async Task ProcessBatchAsync_ShutdownCancellation_ReleasesClaimWithoutLosingMessage()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        var inserted = await InsertPendingAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new StubBrevoEmailClient
        {
            Handler = async (_, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new BrevoEmailResult(BrevoDeliveryOutcome.Success, MessageId: "never-sent");
            }
        };
        await using var db = _fixture.CreateDbContext();
        var dispatcher = TestEmailData.CreateDispatcher(db, client, TestEmailOptions.Create(), new FakeTimeProvider(NowOffset));
        using var cts = new CancellationTokenSource();

        var processing = dispatcher.ProcessBatchAsync(cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);
        var stored = await LoadMessageAsync(inserted.Id);
        Assert.Equal(EmailOutboxStatus.Pending, stored.Status);
        Assert.Equal(0, stored.AttemptCount);
        Assert.Null(stored.ClaimToken);
        Assert.Null(stored.LockedUntil);
        Assert.Equal(NowUtc, stored.NextAttemptAt);
    }

    [Fact]
    public async Task CleanupAsync_RemovesOnlyOldSentAndFailedMessages()
    {
        if (!_fixture.IsAvailable)
        {
            return;
        }

        await _fixture.ResetDataAsync();
        var oldSent = TestEmailData.CreatePending(NowUtc, message =>
        {
            message.Status = EmailOutboxStatus.Sent;
            message.AttemptCount = 1;
            message.SentAt = NowUtc.AddDays(-31);
            message.UpdatedAt = NowUtc.AddDays(-31);
        });
        var recentSent = TestEmailData.CreatePending(NowUtc, message =>
        {
            message.Status = EmailOutboxStatus.Sent;
            message.AttemptCount = 1;
            message.SentAt = NowUtc.AddDays(-29);
            message.UpdatedAt = NowUtc.AddDays(-29);
        });
        var oldFailed = TestEmailData.CreatePending(NowUtc, message =>
        {
            message.Status = EmailOutboxStatus.Failed;
            message.AttemptCount = 1;
            message.UpdatedAt = NowUtc.AddDays(-91);
        });
        var recentFailed = TestEmailData.CreatePending(NowUtc, message =>
        {
            message.Status = EmailOutboxStatus.Failed;
            message.AttemptCount = 1;
            message.UpdatedAt = NowUtc.AddDays(-89);
        });
        var oldPending = TestEmailData.CreatePending(NowUtc, message =>
        {
            message.NextAttemptAt = NowUtc.AddMinutes(5);
            message.UpdatedAt = NowUtc.AddDays(-200);
        });
        var oldProcessing = TestEmailData.CreatePending(NowUtc, message =>
        {
            message.Status = EmailOutboxStatus.Processing;
            message.AttemptCount = 1;
            message.LockedUntil = NowUtc.AddHours(1);
            message.ClaimToken = Guid.NewGuid();
            message.UpdatedAt = NowUtc.AddDays(-200);
        });

        await using (var seedDb = _fixture.CreateDbContext())
        {
            seedDb.EmailOutboxMessages.AddRange(oldSent, recentSent, oldFailed, recentFailed, oldPending, oldProcessing);
            await seedDb.SaveChangesAsync();
        }

        await using var db = _fixture.CreateDbContext();
        var dispatcher = TestEmailData.CreateDispatcher(db, new StubBrevoEmailClient(), TestEmailOptions.Create(), new FakeTimeProvider(NowOffset));
        var removed = await dispatcher.CleanupAsync(NowUtc, CancellationToken.None);

        Assert.Equal(2, removed);
        await using var verifyDb = _fixture.CreateDbContext();
        var remaining = await verifyDb.EmailOutboxMessages.Select(m => m.Id).ToListAsync();
        Assert.Equal(4, remaining.Count);
        Assert.Contains(recentSent.Id, remaining);
        Assert.Contains(recentFailed.Id, remaining);
        Assert.Contains(oldPending.Id, remaining);
        Assert.Contains(oldProcessing.Id, remaining);
        Assert.DoesNotContain(oldSent.Id, remaining);
        Assert.DoesNotContain(oldFailed.Id, remaining);
    }

    private async Task<EmailOutboxMessage> InsertPendingAsync(Action<EmailOutboxMessage>? configure = null)
    {
        var message = TestEmailData.CreatePending(NowUtc, configure);
        await using var db = _fixture.CreateDbContext();
        db.EmailOutboxMessages.Add(message);
        await db.SaveChangesAsync();
        return message;
    }

    private async Task<EmailOutboxMessage> LoadMessageAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.EmailOutboxMessages.AsNoTracking().SingleAsync(message => message.Id == id);
    }

    private async Task CreateFailingOutboxTriggerAsync()
    {
        await using var db = _fixture.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE OR ALTER TRIGGER dbo.TR_EmailOutboxMessages_TestFailInsert
            ON dbo.EmailOutboxMessages
            AFTER INSERT
            AS
            BEGIN
                ;THROW 51000, 'Simulated outbox insert failure.', 1;
            END
            """);
    }

    private async Task DropFailingOutboxTriggerAsync()
    {
        await using var db = _fixture.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(
            "DROP TRIGGER IF EXISTS dbo.TR_EmailOutboxMessages_TestFailInsert");
    }
}
