using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using TaskFlow.Worker.Configuration;
using TaskFlow.Worker.Data;

namespace TaskFlow.Worker.Services;

/// <summary>
/// Retries ambiguous provider submissions at most three additional times.
/// Each retry is durably claimed with a SQL transaction so multiple Worker
/// instances cannot enqueue the same logical SMS retry concurrently.
/// </summary>
public sealed class SmsAmbiguousSubmissionRetryService(
    JobRepository jobs,
    IOptions<SmsDeliveryOptions> deliveryOptions,
    ILogger<SmsAmbiguousSubmissionRetryService> logger) : BackgroundService
{
    private const int MaxRetries = 3;
    private const int BatchSize = 50;
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Ambiguous SMS submission retry service started.");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await MarkStaleSubmissionsForRetryAsync(stoppingToken);
                await RequeueEligibleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Ambiguous SMS submission retry cycle failed."); }

            try { await timer.WaitForNextTickAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task MarkStaleSubmissionsForRetryAsync(CancellationToken ct)
    {
        await using var connection = await jobs.OpenConnectionAsync(ct);
        await using var command = new SqlCommand("""
            UPDATE dbo.SmsMessages
            SET SubmissionState = 4,
                DeliveryState = 5,
                NextDeliveryCheckAt = NULL,
                SubmissionRetryAfter = CASE
                    WHEN ProviderMessageId IS NOT NULL THEN NULL
                    WHEN SubmissionRetryCount = 0 THEN DATEADD(MINUTE, 2, SYSUTCDATETIME())
                    WHEN SubmissionRetryCount = 1 THEN DATEADD(MINUTE, 10, SYSUTCDATETIME())
                    WHEN SubmissionRetryCount = 2 THEN DATEADD(MINUTE, 30, SYSUTCDATETIME())
                    ELSE NULL
                END,
                LastError = COALESCE(LastError,
                    N'Worker did not persist the provider response after starting submission; bounded automatic retry is scheduled when eligible.')
            WHERE SubmissionState = 1
              AND SubmissionStartedAt < DATEADD(MINUTE, -@TimeoutMinutes, SYSUTCDATETIME());
            """, connection);
        command.Parameters.Add("@TimeoutMinutes", SqlDbType.Int).Value =
            Math.Clamp(deliveryOptions.Value.SendingTimeoutMinutes, 1, 60);
        var count = await command.ExecuteNonQueryAsync(ct);
        if (count > 0)
            logger.LogWarning(
                "{Count} stale SMS submissions were moved to the ambiguous state for bounded retry.",
                count);
    }

    private async Task RequeueEligibleAsync(CancellationToken ct)
    {
        var candidates = new List<(long SmsMessageId, long TenantId)>();
        await using (var connection = await jobs.OpenConnectionAsync(ct))
        await using (var command = new SqlCommand("""
            SELECT TOP (@BatchSize) SmsMessageId, TenantId
            FROM dbo.SmsMessages
            WHERE SubmissionState = 4
              AND ProviderMessageId IS NULL
              AND SubmissionRetryCount < @MaxRetries
              AND SubmissionRetryAfter IS NOT NULL
              AND SubmissionRetryAfter <= SYSUTCDATETIME()
            ORDER BY SubmissionRetryAfter, SmsMessageId;
            """, connection))
        {
            command.Parameters.Add("@BatchSize", SqlDbType.Int).Value = BatchSize;
            command.Parameters.Add("@MaxRetries", SqlDbType.SmallInt).Value = MaxRetries;
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                candidates.Add((reader.GetInt64(0), reader.GetInt64(1)));
        }

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            await TryRequeueOneAsync(candidate.SmsMessageId, candidate.TenantId, ct);
        }
    }

    private async Task TryRequeueOneAsync(long smsMessageId, long tenantId, CancellationToken ct)
    {
        await using var connection = await jobs.OpenConnectionAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
        try
        {
            await using var read = new SqlCommand("""
                SELECT SubmissionRetryCount,
                       CONCAT(N'{"smsMessageId":', CONVERT(NVARCHAR(20), SmsMessageId), N'}') AS Payload
                FROM dbo.SmsMessages WITH (UPDLOCK, HOLDLOCK)
                WHERE SmsMessageId = @SmsMessageId
                  AND TenantId = @TenantId
                  AND SubmissionState = 4
                  AND ProviderMessageId IS NULL
                  AND SubmissionRetryCount < @MaxRetries
                  AND SubmissionRetryAfter IS NOT NULL
                  AND SubmissionRetryAfter <= SYSUTCDATETIME();
                """, connection, transaction);
            read.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = smsMessageId;
            read.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
            read.Parameters.Add("@MaxRetries", SqlDbType.SmallInt).Value = MaxRetries;

            int retryCount;
            string payload;
            await using (var reader = await read.ExecuteReaderAsync(CommandBehavior.SingleRow, ct))
            {
                if (!await reader.ReadAsync(ct))
                {
                    await transaction.CommitAsync(ct);
                    return;
                }
                retryCount = reader.GetInt16(0);
                payload = reader.GetString(1);
            }

            var nextRetry = retryCount + 1;
            var idempotencyKey = $"sms-ambiguous-retry:{smsMessageId}:{nextRetry}";

            await using var insert = new SqlCommand("""
                INSERT dbo.Jobs
                    (TenantId, QueueName, JobType, Payload, Priority, Status,
                     ScheduledAt, NextAttemptAt, IdempotencyKey, CreatedAt)
                OUTPUT INSERTED.JobId
                VALUES
                    (@TenantId, N'sms', N'SendSms', @Payload, 10, 0,
                     SYSUTCDATETIME(), SYSUTCDATETIME(), @IdempotencyKey, SYSUTCDATETIME());
                """, connection, transaction);
            insert.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
            insert.Parameters.Add("@Payload", SqlDbType.NVarChar, -1).Value = payload;
            insert.Parameters.Add("@IdempotencyKey", SqlDbType.NVarChar, 200).Value = idempotencyKey;
            var newJobId = Convert.ToInt64(await insert.ExecuteScalarAsync(ct));

            await using var update = new SqlCommand("""
                UPDATE dbo.SmsMessages
                SET JobId = @JobId,
                    SubmissionState = 0,
                    SubmissionStartedAt = NULL,
                    SubmissionRetryCount = @RetryCount,
                    SubmissionRetryAfter = NULL,
                    DeliveryState = 0,
                    NextDeliveryCheckAt = NULL,
                    LastError = NULL,
                    WalletState = CASE
                        WHEN WalletState = 4 AND WalletReservationId IS NOT NULL THEN 1
                        WHEN WalletState = 4 THEN 0
                        ELSE WalletState
                    END,
                    WalletLastError = CASE WHEN WalletState = 4 THEN NULL ELSE WalletLastError END,
                    WalletNextRetryAt = CASE WHEN WalletState = 4 THEN NULL ELSE WalletNextRetryAt END
                WHERE SmsMessageId = @SmsMessageId
                  AND TenantId = @TenantId
                  AND SubmissionState = 4
                  AND ProviderMessageId IS NULL
                  AND SubmissionRetryCount = @PreviousRetryCount
                  AND SubmissionRetryAfter <= SYSUTCDATETIME();

                IF @@ROWCOUNT <> 1
                    THROW 51074, 'Ambiguous SMS retry state changed unexpectedly.', 1;
                """, connection, transaction);
            update.Parameters.Add("@JobId", SqlDbType.BigInt).Value = newJobId;
            update.Parameters.Add("@RetryCount", SqlDbType.SmallInt).Value = nextRetry;
            update.Parameters.Add("@PreviousRetryCount", SqlDbType.SmallInt).Value = retryCount;
            update.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = smsMessageId;
            update.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
            await update.ExecuteNonQueryAsync(ct);

            await using var audit = new SqlCommand("""
                INSERT dbo.SmsLogs(SmsMessageId, ProviderCode, ProviderMessageId, EventType, Description)
                SELECT SmsMessageId, ProviderCode, ProviderMessageId, N'SubmissionRetryQueued',
                       CONCAT(N'Provider acceptance was unknown. Automatic retry ',
                              @RetryCount, N'/', @MaxRetries, N' queued as Job ', @JobId, N'.')
                FROM dbo.SmsMessages
                WHERE SmsMessageId = @SmsMessageId AND TenantId = @TenantId;
                """, connection, transaction);
            audit.Parameters.Add("@RetryCount", SqlDbType.SmallInt).Value = nextRetry;
            audit.Parameters.Add("@MaxRetries", SqlDbType.SmallInt).Value = MaxRetries;
            audit.Parameters.Add("@JobId", SqlDbType.BigInt).Value = newJobId;
            audit.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = smsMessageId;
            audit.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
            await audit.ExecuteNonQueryAsync(ct);

            await transaction.CommitAsync(ct);
            logger.LogWarning(
                "Queued ambiguous SMS {SmsMessageId} retry {RetryCount}/{MaxRetries} as Job {JobId}.",
                smsMessageId, nextRetry, MaxRetries, newJobId);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
}
