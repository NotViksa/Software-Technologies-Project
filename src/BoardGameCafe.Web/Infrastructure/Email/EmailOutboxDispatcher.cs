using System.Data;
using System.Data.Common;
using BoardGameCafe.Web.Domain.Entities;
using BoardGameCafe.Web.Domain.Enums;
using BoardGameCafe.Web.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BoardGameCafe.Web.Infrastructure.Email;

public sealed record EmailOutboxBatchResult(
    int Expired,
    int Exhausted,
    int Recovered,
    int Claimed,
    int Sent,
    int Retried,
    int Failed,
    int ConfigurationFailures,
    bool ConfigurationFailure);

public sealed class EmailOutboxDispatcher
{
    private const string ClaimSql = """
        ;WITH Due AS (
            SELECT TOP (@batchSize) [Id]
            FROM [EmailOutboxMessages] WITH (ROWLOCK, READPAST, UPDLOCK)
            WHERE [Status] = @pending
              AND [NextAttemptAt] <= @now
              AND [ExpiresAt] > @now
              AND [AttemptCount] < @maxAttempts
            ORDER BY [NextAttemptAt], [CreatedAt], [Id]
        )
        UPDATE [EmailOutboxMessages]
        SET [Status] = @processing,
            [AttemptCount] = [AttemptCount] + 1,
            [ClaimToken] = @claimToken,
            [LockedUntil] = @lockedUntil,
            [UpdatedAt] = @now
        OUTPUT INSERTED.[Id]
        WHERE [Id] IN (SELECT [Id] FROM Due);
        """;

    private readonly AppDbContext _dbContext;
    private readonly IBrevoEmailClient _brevoEmailClient;
    private readonly EmailTemplateRenderer _templateRenderer;
    private readonly EmailOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<EmailOutboxDispatcher> _logger;

    public EmailOutboxDispatcher(
        AppDbContext dbContext,
        IBrevoEmailClient brevoEmailClient,
        EmailTemplateRenderer templateRenderer,
        IOptions<EmailOptions> options,
        TimeProvider timeProvider,
        ILogger<EmailOutboxDispatcher> logger)
    {
        _dbContext = dbContext;
        _brevoEmailClient = brevoEmailClient;
        _templateRenderer = templateRenderer;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<EmailOutboxBatchResult> ProcessBatchAsync(CancellationToken ct)
    {
        var now = NowUtc();
        var expired = await FailExpiredAsync(now, ct);
        var exhausted = await FailExhaustedPendingAsync(now, ct);
        var recovered = await RecoverExpiredLeasesAsync(now, ct);
        var claimed = await ClaimDueAsync(now, _options.Outbox.BatchSize, ct);

        var sent = 0;
        var retried = 0;
        var failed = 0;
        var configurationFailures = 0;

        for (var index = 0; index < claimed.Count; index++)
        {
            var message = claimed[index];
            var claimToken = message.ClaimToken!.Value;
            if (ct.IsCancellationRequested)
            {
                await ReleaseClaimsAsync(claimed.Skip(index), NowUtc(), ct: CancellationToken.None);
                ct.ThrowIfCancellationRequested();
            }

            try
            {
                var leaseNow = NowUtc();
                var renewed = await RenewLeaseAsync(message.Id, claimToken, leaseNow, ct);
                if (renewed == 0)
                {
                    _logger.LogWarning(
                        "Email outbox message {OutboxId} was skipped because its claim lease is no longer held.",
                        message.Id);
                    continue;
                }

                if (message.ExpiresAt <= leaseNow)
                {
                    var expiredAffected = await FinalizeFailedAsync(
                        message.Id,
                        claimToken,
                        EmailOutboxErrorCodes.Expired,
                        "Message expired before it could be delivered.",
                        leaseNow,
                        ct);
                    if (expiredAffected > 0)
                    {
                        failed++;
                        _logger.LogWarning(
                            "Email outbox message {OutboxId} expired before delivery for template {TemplateKey} on attempt {AttemptCount}.",
                            message.Id,
                            message.TemplateKey,
                            message.AttemptCount);
                    }

                    continue;
                }

                RenderedEmail rendered;
                try
                {
                    rendered = _templateRenderer.Render(
                        message.TemplateKey,
                        message.TemplateVersion,
                        message.TemplateDataJson);
                }
                catch (EmailTemplateException ex)
                {
                    var failedAt = NowUtc();
                    var errorCode = EmailDeliveryPolicy.Truncate(ex.Code, 64) ?? EmailOutboxErrorCodes.TemplateRenderFailed;
                    var errorMessage = EmailDeliveryPolicy.SanitizeMessage(ex.Message, _options.Brevo.ApiKey);
                    var failedAffected = await FinalizeFailedAsync(
                        message.Id,
                        claimToken,
                        errorCode,
                        errorMessage,
                        failedAt,
                        ct);
                    if (failedAffected > 0)
                    {
                        failed++;
                        _logger.LogWarning(
                            "Email outbox message {OutboxId} failed permanently because template {TemplateKey} version {TemplateVersion} could not be rendered: {ErrorCode}.",
                            message.Id,
                            message.TemplateKey,
                            message.TemplateVersion,
                            errorCode);
                    }

                    continue;
                }

                BrevoEmailResult result;
                try
                {
                    result = await _brevoEmailClient.SendAsync(
                        new BrevoEmailMessage(
                            message.RecipientEmail,
                            message.RecipientName,
                            rendered.Subject,
                            rendered.HtmlBody,
                            rendered.TextBody),
                        ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    result = new BrevoEmailResult(
                        BrevoDeliveryOutcome.TransientFailure,
                        ErrorCode: EmailOutboxErrorCodes.UnexpectedError,
                        ErrorMessage: $"The email client failed with {ex.GetType().Name}.");
                }

                var after = NowUtc();
                switch (result.Outcome)
                {
                    case BrevoDeliveryOutcome.Success:
                    {
                        var messageId = EmailDeliveryPolicy.Truncate(result.MessageId?.Trim(), 128);
                        var affected = await FinalizeSentAsync(message.Id, claimToken, messageId, after, ct);
                        if (affected > 0)
                        {
                            sent++;
                            _logger.LogInformation(
                                "Email outbox message {OutboxId} was accepted by Brevo for template {TemplateKey} on attempt {AttemptCount}. BrevoMessageId {BrevoMessageId}.",
                                message.Id,
                                message.TemplateKey,
                                message.AttemptCount,
                                messageId);
                        }
                        else
                        {
                            LogStaleClaim(message.Id);
                        }

                        break;
                    }
                    case BrevoDeliveryOutcome.PermanentFailure:
                    {
                        var errorCode = NormalizeErrorCode(result.ErrorCode, "permanent-error");
                        var errorMessage = EmailDeliveryPolicy.SanitizeMessage(result.ErrorMessage, _options.Brevo.ApiKey);
                        var affected = await FinalizeFailedAsync(message.Id, claimToken, errorCode, errorMessage, after, ct);
                        if (affected > 0)
                        {
                            failed++;
                            _logger.LogWarning(
                                "Email outbox message {OutboxId} failed permanently for template {TemplateKey} on attempt {AttemptCount}: {ErrorCode}.",
                                message.Id,
                                message.TemplateKey,
                                message.AttemptCount,
                                errorCode);
                        }
                        else
                        {
                            LogStaleClaim(message.Id);
                        }

                        break;
                    }
                    case BrevoDeliveryOutcome.TransientFailure:
                    {
                        var errorCode = NormalizeErrorCode(result.ErrorCode, "transient-error");
                        var errorMessage = EmailDeliveryPolicy.SanitizeMessage(result.ErrorMessage, _options.Brevo.ApiKey);
                        if (message.AttemptCount >= _options.Outbox.MaxAttempts)
                        {
                            var affected = await FinalizeFailedAsync(
                                message.Id,
                                claimToken,
                                errorCode,
                                errorMessage ?? "Message exhausted its delivery attempts.",
                                after,
                                ct);
                            if (affected > 0)
                            {
                                failed++;
                                _logger.LogWarning(
                                    "Email outbox message {OutboxId} exhausted {AttemptCount} delivery attempts for template {TemplateKey}: {ErrorCode}.",
                                    message.Id,
                                    message.AttemptCount,
                                    message.TemplateKey,
                                    errorCode);
                            }
                            else
                            {
                                LogStaleClaim(message.Id);
                            }
                        }
                        else
                        {
                            var delay = result.RetryAfter.HasValue
                                ? ClampRetryAfter(result.RetryAfter.Value)
                                : EmailDeliveryPolicy.ComputeBackoff(
                                    message.AttemptCount,
                                    _options.Outbox,
                                    Random.Shared.NextDouble());
                            var nextAttemptAt = after.Add(delay);
                            var affected = await ScheduleRetryAsync(
                                message.Id,
                                claimToken,
                                nextAttemptAt,
                                errorCode,
                                errorMessage,
                                after,
                                ct);
                            if (affected > 0)
                            {
                                retried++;
                                _logger.LogWarning(
                                    "Email outbox message {OutboxId} will be retried for template {TemplateKey} after attempt {AttemptCount}: {ErrorCode}.",
                                    message.Id,
                                    message.TemplateKey,
                                    message.AttemptCount,
                                    errorCode);
                            }
                            else
                            {
                                LogStaleClaim(message.Id);
                            }
                        }

                        break;
                    }
                    case BrevoDeliveryOutcome.ConfigurationFailure:
                    {
                        var errorCode = NormalizeErrorCode(result.ErrorCode, EmailOutboxErrorCodes.ConfigurationInvalid);
                        var errorMessage = EmailDeliveryPolicy.SanitizeMessage(result.ErrorMessage, _options.Brevo.ApiKey);
                        var pause = TimeSpan.FromSeconds(Math.Max(1, _options.Outbox.ConfigurationBackoffSeconds));
                        var nextAttemptAt = after.Add(pause);
                        var rolledBack = await RollbackConfigurationFailureAsync(
                            message.Id,
                            claimToken,
                            nextAttemptAt,
                            errorCode,
                            errorMessage,
                            after,
                            ct);
                        if (rolledBack > 0)
                        {
                            configurationFailures++;
                            _logger.LogWarning(
                                "Email outbox worker paused after a configuration failure for message {OutboxId} on template {TemplateKey}: {ErrorCode}.",
                                message.Id,
                                message.TemplateKey,
                                errorCode);
                        }

                        var remaining = claimed.Skip(index + 1).ToList();
                        if (remaining.Count > 0)
                        {
                            await ReleaseRemainingClaimsAsync(remaining, nextAttemptAt, after, ct);
                        }

                        return new EmailOutboxBatchResult(
                            expired,
                            exhausted,
                            recovered,
                            claimed.Count,
                            sent,
                            retried,
                            failed,
                            configurationFailures,
                            true);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                var releaseAt = NowUtc();
                await ReleaseClaimsAsync(claimed.Skip(index), releaseAt, ct: CancellationToken.None);
                throw;
            }
        }

        return new EmailOutboxBatchResult(
            expired,
            exhausted,
            recovered,
            claimed.Count,
            sent,
            retried,
            failed,
            configurationFailures,
            false);
    }

    public async Task<int> CleanupAsync(DateTime nowUtc, CancellationToken ct)
    {
        var sentCutoff = nowUtc.AddDays(-Math.Max(1, _options.Outbox.SentRetentionDays));
        var failedCutoff = nowUtc.AddDays(-Math.Max(1, _options.Outbox.FailedRetentionDays));

        if (_dbContext.Database.IsSqlServer())
        {
            var deletedSent = await _dbContext.EmailOutboxMessages
                .Where(m => m.Status == EmailOutboxStatus.Sent &&
                            m.SentAt != null &&
                            m.SentAt <= sentCutoff)
                .ExecuteDeleteAsync(ct);
            var deletedFailed = await _dbContext.EmailOutboxMessages
                .Where(m => m.Status == EmailOutboxStatus.Failed && m.UpdatedAt <= failedCutoff)
                .ExecuteDeleteAsync(ct);
            return deletedSent + deletedFailed;
        }

        var oldMessages = await _dbContext.EmailOutboxMessages
            .Where(m =>
                (m.Status == EmailOutboxStatus.Sent && m.SentAt != null && m.SentAt <= sentCutoff) ||
                (m.Status == EmailOutboxStatus.Failed && m.UpdatedAt <= failedCutoff))
            .ToListAsync(ct);
        _dbContext.EmailOutboxMessages.RemoveRange(oldMessages);
        if (oldMessages.Count > 0)
        {
            await _dbContext.SaveChangesAsync(ct);
        }

        return oldMessages.Count;
    }

    public async Task<int> FailExpiredAsync(DateTime nowUtc, CancellationToken ct)
    {
        if (_dbContext.Database.IsSqlServer())
        {
            return await _dbContext.EmailOutboxMessages
                .Where(m => m.Status == EmailOutboxStatus.Pending && m.ExpiresAt <= nowUtc)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(m => m.Status, EmailOutboxStatus.Failed)
                        .SetProperty(m => m.UpdatedAt, nowUtc)
                        .SetProperty(m => m.LockedUntil, (DateTime?)null)
                        .SetProperty(m => m.ClaimToken, (Guid?)null)
                        .SetProperty(m => m.LastErrorCode, EmailOutboxErrorCodes.Expired)
                        .SetProperty(m => m.LastErrorMessage, "Message expired before it could be delivered."),
                    ct);
        }

        var messages = await _dbContext.EmailOutboxMessages
            .Where(m => m.Status == EmailOutboxStatus.Pending && m.ExpiresAt <= nowUtc)
            .ToListAsync(ct);
        foreach (var message in messages)
        {
            message.Status = EmailOutboxStatus.Failed;
            message.UpdatedAt = nowUtc;
            message.LockedUntil = null;
            message.ClaimToken = null;
            message.LastErrorCode = EmailOutboxErrorCodes.Expired;
            message.LastErrorMessage = "Message expired before it could be delivered.";
        }

        if (messages.Count > 0)
        {
            await _dbContext.SaveChangesAsync(ct);
        }

        return messages.Count;
    }

    public async Task<int> FailExhaustedPendingAsync(DateTime nowUtc, CancellationToken ct)
    {
        var maxAttempts = _options.Outbox.MaxAttempts;
        if (_dbContext.Database.IsSqlServer())
        {
            return await _dbContext.EmailOutboxMessages
                .Where(m => m.Status == EmailOutboxStatus.Pending && m.AttemptCount >= maxAttempts)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(m => m.Status, EmailOutboxStatus.Failed)
                        .SetProperty(m => m.UpdatedAt, nowUtc)
                        .SetProperty(m => m.LockedUntil, (DateTime?)null)
                        .SetProperty(m => m.ClaimToken, (Guid?)null)
                        .SetProperty(m => m.LastErrorCode, EmailOutboxErrorCodes.AttemptsExhausted)
                        .SetProperty(m => m.LastErrorMessage, "Message exhausted its delivery attempts."),
                    ct);
        }

        var messages = await _dbContext.EmailOutboxMessages
            .Where(m => m.Status == EmailOutboxStatus.Pending && m.AttemptCount >= maxAttempts)
            .ToListAsync(ct);
        foreach (var message in messages)
        {
            message.Status = EmailOutboxStatus.Failed;
            message.UpdatedAt = nowUtc;
            message.LockedUntil = null;
            message.ClaimToken = null;
            message.LastErrorCode = EmailOutboxErrorCodes.AttemptsExhausted;
            message.LastErrorMessage = "Message exhausted its delivery attempts.";
        }

        if (messages.Count > 0)
        {
            await _dbContext.SaveChangesAsync(ct);
        }

        return messages.Count;
    }

    public async Task<int> RecoverExpiredLeasesAsync(DateTime nowUtc, CancellationToken ct)
    {
        var maxAttempts = _options.Outbox.MaxAttempts;
        if (_dbContext.Database.IsSqlServer())
        {
            var failed = await _dbContext.EmailOutboxMessages
                .Where(m =>
                    m.Status == EmailOutboxStatus.Processing &&
                    (m.LockedUntil == null || m.LockedUntil <= nowUtc) &&
                    (m.AttemptCount >= maxAttempts || m.ExpiresAt <= nowUtc))
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(m => m.Status, EmailOutboxStatus.Failed)
                        .SetProperty(m => m.UpdatedAt, nowUtc)
                        .SetProperty(m => m.LockedUntil, (DateTime?)null)
                        .SetProperty(m => m.ClaimToken, (Guid?)null)
                        .SetProperty(m => m.LastErrorCode, m => m.LastErrorCode ?? EmailOutboxErrorCodes.LeaseExpired)
                        .SetProperty(
                            m => m.LastErrorMessage,
                            m => m.LastErrorMessage ?? "Processing lease expired after the attempt budget was exhausted."),
                    ct);
            var requeued = await _dbContext.EmailOutboxMessages
                .Where(m =>
                    m.Status == EmailOutboxStatus.Processing &&
                    (m.LockedUntil == null || m.LockedUntil <= nowUtc) &&
                    m.AttemptCount < maxAttempts &&
                    m.ExpiresAt > nowUtc)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(m => m.Status, EmailOutboxStatus.Pending)
                        .SetProperty(m => m.NextAttemptAt, nowUtc)
                        .SetProperty(m => m.UpdatedAt, nowUtc)
                        .SetProperty(m => m.LockedUntil, (DateTime?)null)
                        .SetProperty(m => m.ClaimToken, (Guid?)null),
                    ct);
            return failed + requeued;
        }

        var messages = await _dbContext.EmailOutboxMessages
            .Where(m =>
                m.Status == EmailOutboxStatus.Processing &&
                (m.LockedUntil == null || m.LockedUntil <= nowUtc))
            .ToListAsync(ct);
        foreach (var message in messages)
        {
            if (message.AttemptCount >= maxAttempts || message.ExpiresAt <= nowUtc)
            {
                message.Status = EmailOutboxStatus.Failed;
                message.LastErrorCode ??= EmailOutboxErrorCodes.LeaseExpired;
                message.LastErrorMessage ??= "Processing lease expired after the attempt budget was exhausted.";
            }
            else
            {
                message.Status = EmailOutboxStatus.Pending;
                message.NextAttemptAt = nowUtc;
            }

            message.UpdatedAt = nowUtc;
            message.LockedUntil = null;
            message.ClaimToken = null;
        }

        if (messages.Count > 0)
        {
            await _dbContext.SaveChangesAsync(ct);
        }

        return messages.Count;
    }

    public async Task<IReadOnlyList<EmailOutboxMessage>> ClaimDueAsync(
        DateTime nowUtc,
        int batchSize,
        CancellationToken ct)
    {
        if (batchSize < 1)
        {
            return [];
        }

        var claimToken = Guid.NewGuid();
        var lockedUntil = nowUtc.AddSeconds(Math.Max(1, _options.Outbox.LeaseSeconds));
        var maxAttempts = _options.Outbox.MaxAttempts;

        if (_dbContext.Database.IsSqlServer())
        {
            var ids = new List<Guid>();
            var connection = _dbContext.Database.GetDbConnection();
            var openedHere = connection.State != ConnectionState.Open;
            if (openedHere)
            {
                await _dbContext.Database.OpenConnectionAsync(ct);
            }

            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = ClaimSql;
                command.CommandType = CommandType.Text;
                if (_dbContext.Database.CurrentTransaction is { } transaction)
                {
                    command.Transaction = transaction.GetDbTransaction();
                }

                AddParameter(command, "@batchSize", DbType.Int32, batchSize);
                AddParameter(command, "@pending", DbType.String, nameof(EmailOutboxStatus.Pending));
                AddParameter(command, "@processing", DbType.String, nameof(EmailOutboxStatus.Processing));
                AddParameter(command, "@now", DbType.DateTime2, nowUtc);
                AddParameter(command, "@maxAttempts", DbType.Int32, maxAttempts);
                AddParameter(command, "@claimToken", DbType.Guid, claimToken);
                AddParameter(command, "@lockedUntil", DbType.DateTime2, lockedUntil);

                await using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    ids.Add(reader.GetGuid(0));
                }
            }
            finally
            {
                if (openedHere)
                {
                    await _dbContext.Database.CloseConnectionAsync();
                }
            }

            if (ids.Count == 0)
            {
                return [];
            }

            return await _dbContext.EmailOutboxMessages
                .AsNoTracking()
                .Where(m => ids.Contains(m.Id))
                .OrderBy(m => m.NextAttemptAt)
                .ThenBy(m => m.CreatedAt)
                .ThenBy(m => m.Id)
                .ToListAsync(ct);
        }

        var due = await _dbContext.EmailOutboxMessages
            .Where(m =>
                m.Status == EmailOutboxStatus.Pending &&
                m.NextAttemptAt <= nowUtc &&
                m.ExpiresAt > nowUtc &&
                m.AttemptCount < maxAttempts)
            .OrderBy(m => m.NextAttemptAt)
            .ThenBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .Take(batchSize)
            .ToListAsync(ct);
        foreach (var message in due)
        {
            message.Status = EmailOutboxStatus.Processing;
            message.AttemptCount++;
            message.ClaimToken = claimToken;
            message.LockedUntil = lockedUntil;
            message.UpdatedAt = nowUtc;
        }

        if (due.Count > 0)
        {
            await _dbContext.SaveChangesAsync(ct);
        }

        return due;
    }

    private async Task<int> RenewLeaseAsync(Guid id, Guid claimToken, DateTime nowUtc, CancellationToken ct)
    {
        var lockedUntil = nowUtc.AddSeconds(Math.Max(1, _options.Outbox.LeaseSeconds));
        if (_dbContext.Database.IsSqlServer())
        {
            return await _dbContext.EmailOutboxMessages
                .Where(m => m.Id == id && m.Status == EmailOutboxStatus.Processing && m.ClaimToken == claimToken)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(m => m.LockedUntil, lockedUntil)
                        .SetProperty(m => m.UpdatedAt, nowUtc),
                    ct);
        }

        return await UpdateOwnedFallbackAsync(
            id,
            claimToken,
            message =>
            {
                message.LockedUntil = lockedUntil;
                message.UpdatedAt = nowUtc;
            },
            ct);
    }

    private async Task<int> FinalizeSentAsync(
        Guid id,
        Guid claimToken,
        string? brevoMessageId,
        DateTime nowUtc,
        CancellationToken ct)
    {
        if (_dbContext.Database.IsSqlServer())
        {
            return await _dbContext.EmailOutboxMessages
                .Where(m => m.Id == id && m.Status == EmailOutboxStatus.Processing && m.ClaimToken == claimToken)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(m => m.Status, EmailOutboxStatus.Sent)
                        .SetProperty(m => m.SentAt, nowUtc)
                        .SetProperty(m => m.UpdatedAt, nowUtc)
                        .SetProperty(m => m.BrevoMessageId, brevoMessageId)
                        .SetProperty(m => m.LastErrorCode, (string?)null)
                        .SetProperty(m => m.LastErrorMessage, (string?)null)
                        .SetProperty(m => m.LockedUntil, (DateTime?)null)
                        .SetProperty(m => m.ClaimToken, (Guid?)null),
                    ct);
        }

        return await UpdateOwnedFallbackAsync(
            id,
            claimToken,
            message =>
            {
                message.Status = EmailOutboxStatus.Sent;
                message.SentAt = nowUtc;
                message.UpdatedAt = nowUtc;
                message.BrevoMessageId = brevoMessageId;
                message.LastErrorCode = null;
                message.LastErrorMessage = null;
                message.LockedUntil = null;
                message.ClaimToken = null;
            },
            ct);
    }

    private async Task<int> FinalizeFailedAsync(
        Guid id,
        Guid claimToken,
        string errorCode,
        string? errorMessage,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var normalizedCode = NormalizeErrorCode(errorCode, "permanent-error");
        var normalizedMessage = EmailDeliveryPolicy.Truncate(errorMessage, 1000);
        if (_dbContext.Database.IsSqlServer())
        {
            return await _dbContext.EmailOutboxMessages
                .Where(m => m.Id == id && m.Status == EmailOutboxStatus.Processing && m.ClaimToken == claimToken)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(m => m.Status, EmailOutboxStatus.Failed)
                        .SetProperty(m => m.UpdatedAt, nowUtc)
                        .SetProperty(m => m.LastErrorCode, normalizedCode)
                        .SetProperty(m => m.LastErrorMessage, normalizedMessage)
                        .SetProperty(m => m.LockedUntil, (DateTime?)null)
                        .SetProperty(m => m.ClaimToken, (Guid?)null),
                    ct);
        }

        return await UpdateOwnedFallbackAsync(
            id,
            claimToken,
            message =>
            {
                message.Status = EmailOutboxStatus.Failed;
                message.UpdatedAt = nowUtc;
                message.LastErrorCode = normalizedCode;
                message.LastErrorMessage = normalizedMessage;
                message.LockedUntil = null;
                message.ClaimToken = null;
            },
            ct);
    }

    private async Task<int> ScheduleRetryAsync(
        Guid id,
        Guid claimToken,
        DateTime nextAttemptAt,
        string errorCode,
        string? errorMessage,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var normalizedCode = NormalizeErrorCode(errorCode, "transient-error");
        var normalizedMessage = EmailDeliveryPolicy.Truncate(errorMessage, 1000);
        if (_dbContext.Database.IsSqlServer())
        {
            return await _dbContext.EmailOutboxMessages
                .Where(m => m.Id == id && m.Status == EmailOutboxStatus.Processing && m.ClaimToken == claimToken)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(m => m.Status, EmailOutboxStatus.Pending)
                        .SetProperty(m => m.NextAttemptAt, nextAttemptAt)
                        .SetProperty(m => m.UpdatedAt, nowUtc)
                        .SetProperty(m => m.LastErrorCode, normalizedCode)
                        .SetProperty(m => m.LastErrorMessage, normalizedMessage)
                        .SetProperty(m => m.LockedUntil, (DateTime?)null)
                        .SetProperty(m => m.ClaimToken, (Guid?)null),
                    ct);
        }

        return await UpdateOwnedFallbackAsync(
            id,
            claimToken,
            message =>
            {
                message.Status = EmailOutboxStatus.Pending;
                message.NextAttemptAt = nextAttemptAt;
                message.UpdatedAt = nowUtc;
                message.LastErrorCode = normalizedCode;
                message.LastErrorMessage = normalizedMessage;
                message.LockedUntil = null;
                message.ClaimToken = null;
            },
            ct);
    }

    private async Task<int> RollbackConfigurationFailureAsync(
        Guid id,
        Guid claimToken,
        DateTime nextAttemptAt,
        string errorCode,
        string? errorMessage,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var normalizedCode = NormalizeErrorCode(errorCode, EmailOutboxErrorCodes.ConfigurationInvalid);
        var normalizedMessage = EmailDeliveryPolicy.Truncate(errorMessage, 1000);
        if (_dbContext.Database.IsSqlServer())
        {
            return await _dbContext.EmailOutboxMessages
                .Where(m => m.Id == id && m.Status == EmailOutboxStatus.Processing && m.ClaimToken == claimToken)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(m => m.Status, EmailOutboxStatus.Pending)
                        .SetProperty(m => m.AttemptCount, m => m.AttemptCount > 0 ? m.AttemptCount - 1 : 0)
                        .SetProperty(m => m.NextAttemptAt, nextAttemptAt)
                        .SetProperty(m => m.UpdatedAt, nowUtc)
                        .SetProperty(m => m.LastErrorCode, normalizedCode)
                        .SetProperty(m => m.LastErrorMessage, normalizedMessage)
                        .SetProperty(m => m.LockedUntil, (DateTime?)null)
                        .SetProperty(m => m.ClaimToken, (Guid?)null),
                    ct);
        }

        return await UpdateOwnedFallbackAsync(
            id,
            claimToken,
            message =>
            {
                message.Status = EmailOutboxStatus.Pending;
                message.AttemptCount = Math.Max(0, message.AttemptCount - 1);
                message.NextAttemptAt = nextAttemptAt;
                message.UpdatedAt = nowUtc;
                message.LastErrorCode = normalizedCode;
                message.LastErrorMessage = normalizedMessage;
                message.LockedUntil = null;
                message.ClaimToken = null;
            },
            ct);
    }

    private async Task<int> ReleaseClaimAsync(
        Guid id,
        Guid claimToken,
        DateTime nextAttemptAt,
        DateTime nowUtc,
        CancellationToken ct)
    {
        if (_dbContext.Database.IsSqlServer())
        {
            return await _dbContext.EmailOutboxMessages
                .Where(m => m.Id == id && m.Status == EmailOutboxStatus.Processing && m.ClaimToken == claimToken)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(m => m.Status, EmailOutboxStatus.Pending)
                        .SetProperty(m => m.AttemptCount, m => m.AttemptCount > 0 ? m.AttemptCount - 1 : 0)
                        .SetProperty(m => m.NextAttemptAt, nextAttemptAt)
                        .SetProperty(m => m.UpdatedAt, nowUtc)
                        .SetProperty(m => m.LockedUntil, (DateTime?)null)
                        .SetProperty(m => m.ClaimToken, (Guid?)null),
                    ct);
        }

        return await UpdateOwnedFallbackAsync(
            id,
            claimToken,
            message =>
            {
                message.Status = EmailOutboxStatus.Pending;
                message.AttemptCount = Math.Max(0, message.AttemptCount - 1);
                message.NextAttemptAt = nextAttemptAt;
                message.UpdatedAt = nowUtc;
                message.LockedUntil = null;
                message.ClaimToken = null;
            },
            ct);
    }

    private async Task ReleaseRemainingClaimsAsync(
        IEnumerable<EmailOutboxMessage> messages,
        DateTime nextAttemptAt,
        DateTime nowUtc,
        CancellationToken ct)
    {
        foreach (var message in messages)
        {
            if (message.ClaimToken.HasValue)
            {
                await ReleaseClaimAsync(message.Id, message.ClaimToken.Value, nextAttemptAt, nowUtc, ct);
            }
        }
    }

    private async Task ReleaseClaimsAsync(
        IEnumerable<EmailOutboxMessage> messages,
        DateTime nowUtc,
        CancellationToken ct)
    {
        foreach (var message in messages)
        {
            if (message.ClaimToken.HasValue)
            {
                await ReleaseClaimAsync(message.Id, message.ClaimToken.Value, nowUtc, nowUtc, ct);
            }
        }
    }

    private async Task<int> UpdateOwnedFallbackAsync(
        Guid id,
        Guid claimToken,
        Action<EmailOutboxMessage> mutate,
        CancellationToken ct)
    {
        var message = await _dbContext.EmailOutboxMessages.FirstOrDefaultAsync(
            m => m.Id == id && m.Status == EmailOutboxStatus.Processing && m.ClaimToken == claimToken,
            ct);
        if (message is null)
        {
            return 0;
        }

        mutate(message);
        await _dbContext.SaveChangesAsync(ct);
        return 1;
    }

    private static void AddParameter(DbCommand command, string name, DbType type, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static string NormalizeErrorCode(string? errorCode, string fallback)
    {
        var value = string.IsNullOrWhiteSpace(errorCode) ? fallback : errorCode.Trim();
        return EmailDeliveryPolicy.Truncate(value, 64) ?? fallback;
    }

    private static TimeSpan ClampRetryAfter(TimeSpan value)
    {
        if (value < TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return value > TimeSpan.FromDays(7) ? TimeSpan.FromDays(7) : value;
    }

    private void LogStaleClaim(Guid outboxId)
    {
        _logger.LogWarning(
            "Email outbox message {OutboxId} was not finalized because its claim lease is no longer held.",
            outboxId);
    }

    private DateTime NowUtc() => _timeProvider.GetUtcNow().UtcDateTime;
}
