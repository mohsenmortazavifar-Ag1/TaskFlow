using System.Data;
using Microsoft.Data.SqlClient;
using TaskFlow.Worker.Data;

namespace TaskFlow.Worker.Services;

/// <summary>
/// Requeues messages stopped by insufficient SMS credit after the tenant wallet
/// has enough available funds. The logical SMS is reused; each queue attempt gets
/// a new Job and a deterministic, unique idempotency key.
/// </summary>
public sealed class SmsInsufficientBalanceRetryService(
    JobRepository jobs,
    SmsWalletRepository wallet,
    ILogger<SmsInsufficientBalanceRetryService> logger) : BackgroundService
{
    private const int MaxRetries = 10;
    private const int BatchSize = 50;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Insufficient SMS balance retry service started.");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try { await RequeueEligibleAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Insufficient SMS balance retry cycle failed."); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RequeueEligibleAsync(CancellationToken ct)
    {
        var candidates = new List<(long SmsMessageId, long TenantId, long AmountToman)>();
        await using (var connection = await jobs.OpenConnectionAsync(ct))
        await using (var command = new SqlCommand("""
            SELECT TOP (@BatchSize) SmsMessageId, TenantId, TenantChargeToman
            FROM dbo.SmsMessages
            WHERE BillingStatus = 3
              AND SubmissionState = 0
              AND WalletState = 0
              AND WalletLastError = N'InsufficientBalance'
              AND TenantChargeToman > 0
              AND BillingRetryCount < @MaxRetries
              AND BillingRetryAfter <= SYSUTCDATETIME()
            ORDER BY BillingRetryAfter, SmsMessageId;
            """, connection))
        {
            command.Parameters.Add("@BatchSize", SqlDbType.Int).Value = BatchSize;
            command.Parameters.Add("@MaxRetries", SqlDbType.SmallInt).Value = MaxRetries;
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                candidates.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
        }

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            long available;
            try { available = await wallet.GetAvailableBalanceAsync(candidate.TenantId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not read SMS wallet balance for tenant {TenantId}.", candidate.TenantId);
                continue;
            }

            if (available < candidate.AmountToman) continue;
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
                SELECT BillingRetryCount, TenantChargeToman,
                       CONCAT(N'{"smsMessageId":', CONVERT(NVARCHAR(20), SmsMessageId), N'}') AS Payload
                FROM dbo.SmsMessages WITH (UPDLOCK, HOLDLOCK)
                WHERE SmsMessageId = @SmsMessageId
                  AND TenantId = @TenantId
                  AND BillingStatus = 3
                  AND SubmissionState = 0
                  AND WalletState = 0
                  AND WalletLastError = N'InsufficientBalance'
                  AND TenantChargeToman > 0
                  AND BillingRetryCount < @MaxRetries
                  AND BillingRetryAfter <= SYSUTCDATETIME();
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
                payload = reader.GetString(2);
            }

            var nextRetry = retryCount + 1;
            var idempotencyKey = $"sms-wallet-retry:{smsMessageId}:{nextRetry}";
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
                    BillingStatus = 1,
                    BillingRetryCount = @RetryCount,
                    BillingRetryAfter = NULL,
                    WalletLastError = NULL
                WHERE SmsMessageId = @SmsMessageId
                  AND TenantId = @TenantId
                  AND BillingStatus = 3
                  AND SubmissionState = 0
                  AND WalletState = 0;
                IF @@ROWCOUNT <> 1 THROW 51070, 'SMS billing retry state changed unexpectedly.', 1;
                """, connection, transaction);
            update.Parameters.Add("@JobId", SqlDbType.BigInt).Value = newJobId;
            update.Parameters.Add("@RetryCount", SqlDbType.SmallInt).Value = nextRetry;
            update.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = smsMessageId;
            update.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
            await update.ExecuteNonQueryAsync(ct);

            await using var audit = new SqlCommand("""
                INSERT dbo.SmsLogs(SmsMessageId, ProviderCode, EventType, Description)
                SELECT SmsMessageId, ProviderCode, N'BillingRetryQueued',
                       CONCAT(N'Requeued after available SMS wallet credit was detected. Retry ',
                              @RetryCount, N'/', @MaxRetries, N'; JobId=', @JobId, N'.')
                FROM dbo.SmsMessages
                WHERE SmsMessageId=@SmsMessageId AND TenantId=@TenantId;
                """, connection, transaction);
            audit.Parameters.Add("@RetryCount", SqlDbType.SmallInt).Value = nextRetry;
            audit.Parameters.Add("@MaxRetries", SqlDbType.SmallInt).Value = MaxRetries;
            audit.Parameters.Add("@JobId", SqlDbType.BigInt).Value = newJobId;
            audit.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = smsMessageId;
            audit.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
            await audit.ExecuteNonQueryAsync(ct);

            await transaction.CommitAsync(ct);
            logger.LogInformation(
                "Requeued SMS {SmsMessageId} as Job {JobId} after wallet credit became available (retry {RetryCount}/{MaxRetries}).",
                smsMessageId, newJobId, nextRetry, MaxRetries);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
}
