using System.Data;
using Microsoft.Data.SqlClient;
using TaskFlow.Worker.Configuration;
using TaskFlow.Worker.Data;

namespace TaskFlow.Worker.Services;

/// <summary>
/// Mirrors each logical SMS as one row in the owning tenant database.
/// Central event rows are consumed idempotently; later events update the same tenant row.
/// </summary>
public sealed class TenantSmsLogSyncService(
    JobRepository jobs,
    TenantRegistryRepository registry,
    TenantSqlConnectionFactory tenantConnections,
    TenantDatabaseLock tenantLock,
    WorkerHeartbeatService heartbeat,
    ILogger<TenantSmsLogSyncService> logger) : BackgroundService
{
    private sealed record PendingLog(long SmsLogId, long SmsMessageId, long TenantId, long TenantDatabaseId,
        string Mobile, string Message, string EventType, string? ProviderCode, string? ProviderMessageId,
        string Description, int? ProviderStatus, byte SubmissionState, short SubmissionRetryCount,
        byte DeliveryState, byte WalletState, Guid? WalletReservationId, long? TenantChargeToman,
        byte BillingStatus, short BillingRetryCount, string? WalletLastError,
        DateTime? AcceptedAt, DateTime? DeliveredAt, string? LastError, byte? JobStatus);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Tenant SMS log synchronization started.");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CreateTerminalJobFailureEventsAsync(stoppingToken);
                await SyncBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Tenant SMS log synchronization cycle failed."); }
            try { await timer.WaitForNextTickAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task SyncBatchAsync(CancellationToken ct)
    {
        var pending = new List<PendingLog>();
        await using (var central = await jobs.OpenConnectionAsync(ct))
        await using (var command = new SqlCommand("""
            SELECT TOP (250)
                l.SmsLogId, m.SmsMessageId, m.TenantId, m.TenantDatabaseId,
                m.Mobile, m.Message, l.EventType, l.ProviderCode, m.ProviderMessageId,
                l.Description, m.ProviderDeliveryStatus, m.SubmissionState, m.SubmissionRetryCount,
                m.DeliveryState, m.WalletState, m.WalletReservationId, m.TenantChargeToman,
                m.BillingStatus, m.BillingRetryCount, m.WalletLastError,
                m.AcceptedAt, m.DeliveredAt, m.LastError, j.Status
            FROM dbo.SmsLogs l
            INNER JOIN dbo.SmsMessages m ON m.SmsMessageId = l.SmsMessageId
            LEFT JOIN dbo.Jobs j ON j.JobId = m.JobId
            WHERE l.TenantSyncedAt IS NULL
              AND (l.TenantSyncNextAttemptAt IS NULL OR l.TenantSyncNextAttemptAt <= SYSUTCDATETIME())
              AND m.TenantDatabaseId IS NOT NULL
            ORDER BY l.SmsLogId;
            """, central))
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                pending.Add(new PendingLog(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
                    reader.GetInt64(3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? "" : reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetInt32(10),
                    reader.GetByte(11), reader.GetInt16(12), reader.GetByte(13),
                    reader.GetByte(14), reader.IsDBNull(15) ? null : reader.GetGuid(15),
                    reader.IsDBNull(16) ? null : reader.GetInt64(16),
                    reader.GetByte(17), reader.GetInt16(18),
                    reader.IsDBNull(19) ? null : reader.GetString(19),
                    reader.IsDBNull(20) ? null : reader.GetDateTime(20),
                    reader.IsDBNull(21) ? null : reader.GetDateTime(21),
                    reader.IsDBNull(22) ? null : reader.GetString(22),
                    reader.IsDBNull(23) ? null : reader.GetByte(23)));
        }

        foreach (var group in pending.GroupBy(x => (x.TenantId, x.TenantDatabaseId)))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var tenant = await registry.GetActiveDatabaseAsync(group.Key.TenantId, group.Key.TenantDatabaseId, ct);
                if (tenant is null)
                {
                    await DeferTenantLogsAsync(group.Key.TenantDatabaseId, 5,
                        "Tenant database is not active in MasterRepair.", ct);
                    logger.LogWarning("Deferred SMS log sync: tenant database {TenantDatabaseId} is not active.", group.Key.TenantDatabaseId);
                    continue;
                }

                await using var tenantConnection = await tenantConnections.OpenAsync(tenant, ct);
                await using var lease = await tenantLock.AcquireAsync(
                    tenantConnection, tenant.TenantDatabaseId, heartbeat.WorkerId, ct);

                foreach (var log in group)
                {
                    var status = MapTenantStatus(log.SubmissionState, log.SubmissionRetryCount, log.EventType, log.JobStatus);
                    var retryEligible = CanManuallyRetry(log);
                    var errorMessage = IsErrorEvent(log.EventType) ? log.Description :
                        (log.SubmissionState == 4 || log.DeliveryState is 4 or 5 ? log.LastError : null);
                    var sentAt = log.AcceptedAt;

                    await using (var upsert = new SqlCommand("""
                        UPDATE notification.SmsLogs WITH (UPDLOCK, SERIALIZABLE)
                        SET Mobile = @Mobile,
                            Message = @Message,
                            Status = @Status,
                            ProviderMessageId = @ProviderMessageId,
                            ErrorMessage = @ErrorMessage,
                            SentAt = @SentAt,
                            TaskFlowSmsLogId = @SmsLogId,
                            EventType = @EventType,
                            ProviderCode = @ProviderCode,
                            ProviderStatus = @ProviderStatus,
                            TaskFlowRetryEligible = @RetryEligible,
                            TaskFlowRetryChargeToman = @RetryChargeToman,
                            TaskFlowRetryWalletState = @RetryWalletState
                        WHERE TaskFlowSmsMessageId = @SmsMessageId;

                        IF @@ROWCOUNT = 0
                            INSERT notification.SmsLogs
                                (Mobile, Message, Status, ProviderMessageId, ErrorMessage, SentAt,
                                 TaskFlowSmsMessageId, TaskFlowSmsLogId, EventType, ProviderCode, ProviderStatus,
                                 TaskFlowRetryEligible, TaskFlowRetryChargeToman, TaskFlowRetryWalletState)
                            VALUES
                                (@Mobile, @Message, @Status, @ProviderMessageId, @ErrorMessage, @SentAt,
                                 @SmsMessageId, @SmsLogId, @EventType, @ProviderCode, @ProviderStatus,
                                 @RetryEligible, @RetryChargeToman, @RetryWalletState);
                        """, tenantConnection))
                    {
                        upsert.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = log.SmsMessageId;
                        upsert.Parameters.Add("@SmsLogId", SqlDbType.BigInt).Value = log.SmsLogId;
                        upsert.Parameters.Add("@EventType", SqlDbType.NVarChar, 50).Value = log.EventType;
                        upsert.Parameters.Add("@Status", SqlDbType.NVarChar, 50).Value = status;
                        upsert.Parameters.Add("@Mobile", SqlDbType.NVarChar, 20).Value = log.Mobile;
                        upsert.Parameters.Add("@Message", SqlDbType.NVarChar, 2000).Value = log.Message;
                        upsert.Parameters.Add("@ProviderMessageId", SqlDbType.NVarChar, 300).Value = (object?)log.ProviderMessageId ?? DBNull.Value;
                        upsert.Parameters.Add("@ErrorMessage", SqlDbType.NVarChar, 2000).Value = (object?)errorMessage ?? DBNull.Value;
                        upsert.Parameters.Add("@SentAt", SqlDbType.DateTime2).Value = (object?)sentAt ?? DBNull.Value;
                        upsert.Parameters.Add("@ProviderCode", SqlDbType.NVarChar, 100).Value = (object?)log.ProviderCode ?? DBNull.Value;
                        upsert.Parameters.Add("@ProviderStatus", SqlDbType.Int).Value = (object?)log.ProviderStatus ?? DBNull.Value;
                        upsert.Parameters.Add("@RetryEligible", SqlDbType.Bit).Value = retryEligible;
                        upsert.Parameters.Add("@RetryChargeToman", SqlDbType.BigInt).Value = (object?)log.TenantChargeToman ?? DBNull.Value;
                        upsert.Parameters.Add("@RetryWalletState", SqlDbType.TinyInt).Value = log.WalletState;
                        await upsert.ExecuteNonQueryAsync(ct);
                    }

                    await using var centralMarkConnection = await jobs.OpenConnectionAsync(ct);
                    await using var mark = new SqlCommand("""
                        UPDATE dbo.SmsLogs
                        SET TenantSyncedAt = SYSUTCDATETIME(),
                            TenantSyncNextAttemptAt = NULL,
                            TenantSyncLastError = NULL
                        WHERE SmsLogId = @SmsLogId AND TenantSyncedAt IS NULL;
                        """, centralMarkConnection);
                    mark.Parameters.Add("@SmsLogId", SqlDbType.BigInt).Value = log.SmsLogId;
                    await mark.ExecuteNonQueryAsync(ct);
                }
                logger.LogInformation("Synchronized {Count} central SMS event(s) into logical SMS rows in TenantDatabaseId {TenantDatabaseId}.",
                    group.Count(), group.Key.TenantDatabaseId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                try
                {
                    await DeferTenantLogsAsync(group.Key.TenantDatabaseId, 1, ex.Message, ct);
                }
                catch (Exception deferError)
                {
                    logger.LogError(deferError,
                        "Could not defer failed SMS log sync rows for TenantDatabaseId {TenantDatabaseId}.",
                        group.Key.TenantDatabaseId);
                }
                logger.LogError(ex, "SMS log synchronization failed for TenantDatabaseId {TenantDatabaseId}; rows were deferred for retry.",
                    group.Key.TenantDatabaseId);
            }
        }
    }

    private static string MapTenantStatus(byte submissionState, short submissionRetryCount, string eventType, byte? jobStatus)
    {
        if (submissionState == 4) return submissionRetryCount >= 3 ? "Failed" : "Pending";
        if (submissionState == 3 || jobStatus == 4 ||
            eventType is "ProviderRejected" or "InsufficientBalance" or "WalletReservationFailed" or "ReminderCancelled" or "WorkerJobFailed")
            return "Failed";
        if (submissionState != 2) return "Pending";

        // A successful ParsGreen SendSms response is the final success signal.
        // Do not infer customer handset delivery from CheckDelivery.
        return "Sent";
    }

    private static bool CanManuallyRetry(PendingLog log)
    {
        if (!string.IsNullOrWhiteSpace(log.ProviderMessageId) || log.WalletState == 4)
            return false;

        // Ambiguous submissions retain their original wallet reservation.
        if (log.SubmissionState == 4)
            return log.SubmissionRetryCount >= 3 &&
                   log.WalletState == 1 &&
                   log.WalletReservationId.HasValue;

        // A definitive provider rejection releases the old reservation.
        if (log.SubmissionState == 3)
            return log.WalletState == 3;

        // Insufficient-credit retries are automatic up to ten times.
        var insufficientCreditExhausted = log.SubmissionState == 0 &&
            log.BillingStatus == 3 &&
            log.BillingRetryCount >= 10 &&
            log.WalletState == 0 &&
            log.WalletLastError == "InsufficientBalance";

        // Other worker failures become retryable only after the central job reaches Dead/Failed.
        var genericJobExhausted = log.SubmissionState == 0 &&
            log.JobStatus == 4 &&
            log.WalletState is 0 or 1 or 3 or 5 &&
            (log.WalletState != 1 || log.WalletReservationId.HasValue);

        return insufficientCreditExhausted || genericJobExhausted;
    }

    private static bool IsErrorEvent(string eventType) => eventType is
        "ProviderRejected" or "SubmissionUnknown" or "Undelivered" or
        "DeliveryUnknown" or "DeliveryUnconfirmed" or "DeliveryCheckUnconfirmed" or
        "ReminderCancelled" or "InsufficientBalance" or "WalletReleased" or "WalletNeedsReview" or
        "ManualSubmissionConfirmedRejected" or "WalletReservationFailed" or "WorkerJobFailed";

    private async Task CreateTerminalJobFailureEventsAsync(CancellationToken ct)
    {
        await using var connection = await jobs.OpenConnectionAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, ct);
        try
        {
            await using var command = new SqlCommand("""
                INSERT dbo.SmsLogs
                    (SmsMessageId, ProviderCode, ProviderMessageId, EventType, Description)
                SELECT m.SmsMessageId, m.ProviderCode, m.ProviderMessageId, N'WorkerJobFailed',
                       CONCAT(N'Worker JobId=', j.JobId, N' exhausted ', j.AttemptCount,
                              N' attempts. ', LEFT(COALESCE(j.LastError, N'No job error was recorded.'), 700))
                FROM dbo.SmsMessages m
                INNER JOIN dbo.Jobs j ON j.JobId = m.JobId
                WHERE j.JobType = N'SendSms'
                  AND j.Status = 4
                  AND m.SubmissionState = 0
                  AND m.ProviderMessageId IS NULL
                  AND m.AcceptedAt IS NULL
                  AND m.WalletState IN (0, 1, 3, 5)
                  AND (m.WalletState <> 1 OR m.WalletReservationId IS NOT NULL)
                  AND NOT EXISTS
                  (
                      SELECT 1
                      FROM dbo.SmsLogs l WITH (UPDLOCK, HOLDLOCK)
                      WHERE l.SmsMessageId = m.SmsMessageId
                        AND l.EventType = N'WorkerJobFailed'
                        AND l.Description LIKE CONCAT(N'Worker JobId=', j.JobId, N' %')
                  );
                """, connection, transaction);
            var count = await command.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
            if (count > 0)
                logger.LogWarning("Projected {Count} exhausted SendSms jobs as terminal tenant-visible failures.", count);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task DeferTenantLogsAsync(long tenantDatabaseId, int delayMinutes, string error, CancellationToken ct)
    {
        await using var connection = await jobs.OpenConnectionAsync(ct);
        await using var command = new SqlCommand("""
            UPDATE l
            SET TenantSyncNextAttemptAt = DATEADD(MINUTE, @DelayMinutes, SYSUTCDATETIME()),
                TenantSyncLastError = @Error
            FROM dbo.SmsLogs l
            INNER JOIN dbo.SmsMessages m ON m.SmsMessageId = l.SmsMessageId
            WHERE m.TenantDatabaseId = @TenantDatabaseId
              AND l.TenantSyncedAt IS NULL;
            """, connection);
        command.Parameters.Add("@TenantDatabaseId", SqlDbType.BigInt).Value = tenantDatabaseId;
        command.Parameters.Add("@DelayMinutes", SqlDbType.Int).Value = Math.Clamp(delayMinutes, 1, 60);
        command.Parameters.Add("@Error", SqlDbType.NVarChar, 1000).Value =
            error.Length > 1000 ? error[..1000] : error;
        await command.ExecuteNonQueryAsync(ct);
    }
}
