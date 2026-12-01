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
        string Description, int? ProviderStatus, byte SubmissionState, byte DeliveryState,
        DateTime? AcceptedAt, DateTime? DeliveredAt, string? LastError);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Tenant SMS log synchronization started.");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await SyncBatchAsync(stoppingToken); }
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
                l.Description, m.ProviderDeliveryStatus, m.SubmissionState, m.DeliveryState,
                m.AcceptedAt, m.DeliveredAt, m.LastError
            FROM dbo.SmsLogs l
            INNER JOIN dbo.SmsMessages m ON m.SmsMessageId = l.SmsMessageId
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
                    reader.GetByte(11), reader.GetByte(12),
                    reader.IsDBNull(13) ? null : reader.GetDateTime(13),
                    reader.IsDBNull(14) ? null : reader.GetDateTime(14),
                    reader.IsDBNull(15) ? null : reader.GetString(15)));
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
                    var status = MapTenantStatus(log.SubmissionState, log.DeliveryState, log.EventType);
                    var errorMessage = IsErrorEvent(log.EventType) ? log.Description :
                        (log.SubmissionState == 4 || log.DeliveryState is 4 or 5 ? log.LastError : null);
                    var sentAt = log.AcceptedAt;

                    await using (var upsert = new SqlCommand("""
                        DECLARE @CanMarkSynced bit = 1;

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
                            ProviderStatus = @ProviderStatus
                        WHERE TaskFlowSmsMessageId = @SmsMessageId
                          AND Status NOT IN (N'RetryRequested', N'RetryProcessing');

                        IF @@ROWCOUNT = 0
                        BEGIN
                            IF EXISTS
                            (
                                SELECT 1 FROM notification.SmsLogs
                                WHERE TaskFlowSmsMessageId = @SmsMessageId
                                  AND Status IN (N'RetryRequested', N'RetryProcessing')
                            )
                                SET @CanMarkSynced = 0;
                            ELSE IF NOT EXISTS
                            (
                                SELECT 1 FROM notification.SmsLogs
                                WHERE TaskFlowSmsMessageId = @SmsMessageId
                            )
                                INSERT notification.SmsLogs
                                    (Mobile, Message, Status, ProviderMessageId, ErrorMessage, SentAt,
                                     TaskFlowSmsMessageId, TaskFlowSmsLogId, EventType, ProviderCode, ProviderStatus)
                                VALUES
                                    (@Mobile, @Message, @Status, @ProviderMessageId, @ErrorMessage, @SentAt,
                                     @SmsMessageId, @SmsLogId, @EventType, @ProviderCode, @ProviderStatus);
                        END;

                        SELECT @CanMarkSynced;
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
                        var canMarkSynced = Convert.ToBoolean(await upsert.ExecuteScalarAsync(ct));
                        if (!canMarkSynced)
                        {
                            await using var deferConnection = await jobs.OpenConnectionAsync(ct);
                            await using var defer = new SqlCommand("""
                                UPDATE dbo.SmsLogs
                                SET TenantSyncNextAttemptAt = DATEADD(SECOND, 10, SYSUTCDATETIME())
                                WHERE SmsLogId = @SmsLogId AND TenantSyncedAt IS NULL;
                                """, deferConnection);
                            defer.Parameters.Add("@SmsLogId", SqlDbType.BigInt).Value = log.SmsLogId;
                            await defer.ExecuteNonQueryAsync(ct);
                            continue;
                        }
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

    private static string MapTenantStatus(byte submissionState, byte deliveryState, string eventType)
    {
        if (submissionState == 1) return "Sending";
        if (submissionState == 4) return "Pending";
        if (submissionState == 3 || eventType is "ProviderRejected" or "InsufficientBalance" or "WalletReservationFailed" or "ReminderCancelled" or "JobFailed")
            return "Failed";
        if (submissionState != 2) return "Pending";
        return deliveryState switch
        {
            2 => "Delivered",
            3 => "Failed",
            0 or 1 or 4 or 5 => "Sent",
            _ => "Sent"
        };
    }

    private static bool IsErrorEvent(string eventType) => eventType is
        "ProviderRejected" or "SubmissionUnknown" or "Undelivered" or
        "DeliveryUnknown" or "DeliveryUnconfirmed" or "DeliveryCheckUnconfirmed" or
        "ReminderCancelled" or "InsufficientBalance" or "WalletReservationFailed" or "WalletReleased" or "WalletNeedsReview" or "JobFailed" or
        "ManualSubmissionConfirmedRejected";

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
