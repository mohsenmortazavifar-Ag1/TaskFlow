using System.Data;
using Microsoft.Data.SqlClient;
using TaskFlow.Worker.Data;
using TaskFlow.Worker.Models;

namespace TaskFlow.Worker.Services;

/// <summary>
/// Consumes manual retry requests written to the existing tenant notification.SmsLogs table.
/// No schema migration or new central job is required: the original SmsMessage and Job are reused.
/// </summary>
public sealed class SmsManualRetryInboxService(
    TenantRegistryRepository registry,
    TenantSqlConnectionFactory tenantConnections,
    TenantDatabaseLock tenantLock,
    JobRepository jobs,
    WorkerHeartbeatService heartbeat,
    ILogger<SmsManualRetryInboxService> logger) : BackgroundService
{
    private const string RequestEvent = "ManualRetryRequested";
    private const string QueuedEvent = "ManualRetryQueued";
    private const int BatchSize = 25;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("SMS manual retry inbox service started.");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var tenants = await registry.GetActiveDatabasesAsync(stoppingToken);
                await Parallel.ForEachAsync(tenants, new ParallelOptions
                {
                    MaxDegreeOfParallelism = 4,
                    CancellationToken = stoppingToken
                }, async (tenant, ct) => await ProcessTenantAsync(tenant, ct));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "SMS manual retry polling cycle failed."); }

            try { await timer.WaitForNextTickAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task ProcessTenantAsync(TenantDatabase tenant, CancellationToken ct)
    {
        try
        {
            await using var tenantConnection = await tenantConnections.OpenAsync(tenant, ct);
            await using var lease = await tenantLock.AcquireAsync(
                tenantConnection, tenant.TenantDatabaseId, heartbeat.WorkerId, ct);

            var requests = new List<(long SmsLogId, long SmsMessageId)>();
            await using (var claim = new SqlCommand("""
                ;WITH requests AS
                (
                    SELECT TOP (@BatchSize) *
                    FROM notification.SmsLogs WITH (UPDLOCK, READPAST, ROWLOCK)
                    WHERE EventType = @RequestEvent
                      AND Status IN (N'RetryRequested', N'RetryProcessing')
                      AND TaskFlowSmsMessageId IS NOT NULL
                    ORDER BY CreatedAt, SmsLogId
                )
                UPDATE requests
                   SET Status = N'RetryProcessing'
                OUTPUT INSERTED.SmsLogId, INSERTED.TaskFlowSmsMessageId;
                """, tenantConnection))
            {
                claim.Parameters.Add("@BatchSize", SqlDbType.Int).Value = BatchSize;
                claim.Parameters.Add("@RequestEvent", SqlDbType.NVarChar, 50).Value = RequestEvent;
                await using var reader = await claim.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    requests.Add((reader.GetInt64(0), reader.GetInt64(1)));
            }

            foreach (var request in requests)
            {
                ct.ThrowIfCancellationRequested();
                var result = await RequeueCentralMessageAsync(
                    tenant, request.SmsLogId, request.SmsMessageId, ct);

                if (result == RequeueResult.WaitingForCurrentAttempt)
                    continue;

                await using var updateTenant = new SqlCommand("""
                    UPDATE notification.SmsLogs
                    SET Status = @Status,
                        EventType = @EventType,
                        ErrorMessage = @ErrorMessage,
                        SentAt = CASE WHEN @AlreadySubmitted = 1 THEN SentAt ELSE NULL END,
                        ProviderMessageId = CASE WHEN @AlreadySubmitted = 1 THEN ProviderMessageId ELSE NULL END
                    WHERE SmsLogId = @SmsLogId
                      AND EventType = @RequestEvent
                      AND Status = N'RetryProcessing';
                    """, tenantConnection);
                updateTenant.Parameters.Add("@SmsLogId", SqlDbType.BigInt).Value = request.SmsLogId;
                updateTenant.Parameters.Add("@RequestEvent", SqlDbType.NVarChar, 50).Value = RequestEvent;
                updateTenant.Parameters.Add("@AlreadySubmitted", SqlDbType.Bit).Value = result == RequeueResult.AlreadySubmitted;
                var wasQueued = result is RequeueResult.Queued or RequeueResult.AlreadySubmitted;
                updateTenant.Parameters.Add("@Status", SqlDbType.NVarChar, 30).Value =
                    wasQueued ? "Pending" : "Failed";
                updateTenant.Parameters.Add("@EventType", SqlDbType.NVarChar, 50).Value =
                    wasQueued ? QueuedEvent : "ManualRetryRejected";
                updateTenant.Parameters.Add("@ErrorMessage", SqlDbType.NVarChar, 2000).Value =
                    wasQueued ? DBNull.Value :
                    "ارسال مجدد انجام نشد؛ وضعیت پیامک برای جلوگیری از ارسال تکراری قابل بازیابی نیست.";
                await updateTenant.ExecuteNonQueryAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Could not process manual SMS retry requests for TenantDatabaseId {TenantDatabaseId}.",
                tenant.TenantDatabaseId);
        }
    }

    private enum RequeueResult { Queued, WaitingForCurrentAttempt, AlreadySubmitted, Rejected }

    private async Task<RequeueResult> RequeueCentralMessageAsync(
        TenantDatabase tenant, long tenantSmsLogId, long smsMessageId, CancellationToken ct)
    {
        await using var connection = await jobs.OpenConnectionAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            byte submissionState;
            byte walletState;
            byte jobStatus;
            byte jobAttemptCount;
            byte jobMaxAttempts;
            long actualTenantId;
            long actualTenantDatabaseId;
            bool hasProviderMessageId;
            bool hasAcceptedAt;

            await using (var read = new SqlCommand("""
                SELECT m.TenantId, m.TenantDatabaseId, m.SubmissionState, m.WalletState,
                       m.ProviderMessageId, m.AcceptedAt,
                       j.Status, j.AttemptCount, j.MaxAttempts
                FROM dbo.SmsMessages m WITH (UPDLOCK, HOLDLOCK)
                INNER JOIN dbo.Jobs j WITH (UPDLOCK, HOLDLOCK) ON j.JobId = m.JobId
                WHERE m.SmsMessageId = @SmsMessageId
                  AND m.TenantId = @TenantId
                  AND m.TenantDatabaseId = @TenantDatabaseId
                  AND j.JobType = N'SendSms';
                """, connection, transaction))
            {
                read.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = smsMessageId;
                read.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenant.TenantId;
                read.Parameters.Add("@TenantDatabaseId", SqlDbType.BigInt).Value = tenant.TenantDatabaseId;
                await using var reader = await read.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                if (!await reader.ReadAsync(ct))
                {
                    await transaction.CommitAsync(ct);
                    return RequeueResult.Rejected;
                }

                actualTenantId = reader.GetInt64(0);
                actualTenantDatabaseId = reader.GetInt64(1);
                submissionState = reader.GetByte(2);
                walletState = reader.GetByte(3);
                hasProviderMessageId = !reader.IsDBNull(4) &&
                    !string.IsNullOrWhiteSpace(reader.GetString(4));
                hasAcceptedAt = !reader.IsDBNull(5);
                jobStatus = reader.GetByte(6);
                jobAttemptCount = reader.GetByte(7);
                jobMaxAttempts = reader.GetByte(8);
            }

            if (actualTenantId != tenant.TenantId || actualTenantDatabaseId != tenant.TenantDatabaseId ||
                jobStatus is not (0 or 1 or 2 or 3 or 4))
            {
                await transaction.CommitAsync(ct);
                return RequeueResult.Rejected;
            }

            // If the original attempt completed while this request was waiting, keep the
            // row pending until its already-created central acceptance event is synchronized.
            if (hasProviderMessageId || hasAcceptedAt || submissionState == 2)
            {
                await transaction.CommitAsync(ct);
                return RequeueResult.AlreadySubmitted;
            }

            if (submissionState is not (0 or 3) || submissionState == 4 ||
                walletState is 2 or 4 || (jobStatus == 4 && jobAttemptCount == byte.MaxValue))
            {
                await transaction.CommitAsync(ct);
                return RequeueResult.Rejected;
            }

            // A live job must finish its current lease. The request remains in RetryProcessing
            // and will be checked again on the next polling cycle.
            if (jobStatus == 1)
            {
                await transaction.CommitAsync(ct);
                return RequeueResult.WaitingForCurrentAttempt;
            }

            await using (var resetMessage = new SqlCommand("""
                UPDATE dbo.SmsMessages
                SET Status = 0,
                    SubmissionState = 0,
                    SubmissionStartedAt = NULL,
                    ProviderMessageId = NULL,
                    AcceptedAt = NULL,
                    DeliveryState = 0,
                    NextDeliveryCheckAt = NULL,
                    LastDeliveryCheckAt = NULL,
                    LastError = NULL,
                    BillingStatus = CASE WHEN BillingStatus = 3 THEN 1 ELSE BillingStatus END,
                    BillingRetryAfter = NULL,
                    WalletLastError = CASE WHEN WalletState IN (0,3,5) THEN NULL ELSE WalletLastError END
                WHERE SmsMessageId = @SmsMessageId
                  AND TenantId = @TenantId
                  AND TenantDatabaseId = @TenantDatabaseId
                  AND SubmissionState IN (0,3)
                  AND ProviderMessageId IS NULL
                  AND AcceptedAt IS NULL
                  AND WalletState NOT IN (2,4);
                """, connection, transaction))
            {
                resetMessage.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = smsMessageId;
                resetMessage.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenant.TenantId;
                resetMessage.Parameters.Add("@TenantDatabaseId", SqlDbType.BigInt).Value = tenant.TenantDatabaseId;
                if (await resetMessage.ExecuteNonQueryAsync(ct) != 1)
                {
                    await transaction.CommitAsync(ct);
                    return RequeueResult.Rejected;
                }
            }

            await using (var resetJob = new SqlCommand("""
                UPDATE dbo.Jobs
                SET Status = 0,
                    MaxAttempts = CASE WHEN Status = 4 THEN AttemptCount + 1 ELSE MaxAttempts END,
                    NextAttemptAt = NULL,
                    ScheduledAt = SYSUTCDATETIME(),
                    LockedBy = NULL,
                    LockedUntil = NULL,
                    CompletedAt = NULL,
                    LastError = NULL
                WHERE JobId =
                    (SELECT JobId FROM dbo.SmsMessages WHERE SmsMessageId = @SmsMessageId AND TenantId = @TenantId)
                  AND Status IN (0,2,3,4);
                IF @@ROWCOUNT <> 1
                    THROW 51091, 'SMS job could not be returned to the queue.', 1;
                """, connection, transaction))
            {
                resetJob.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = smsMessageId;
                resetJob.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenant.TenantId;
                await resetJob.ExecuteNonQueryAsync(ct);
            }

            await using (var audit = new SqlCommand("""
                INSERT dbo.SmsLogs(SmsMessageId, ProviderCode, EventType, Description)
                SELECT SmsMessageId, ProviderCode, N'ManualRetryQueued',
                       CONCAT(N'Manual retry queued from tenant log ', @TenantSmsLogId,
                              N'. Previous job attempts=', @PreviousAttempts,
                              N'/', @MaxAttempts, N'.')
                FROM dbo.SmsMessages
                WHERE SmsMessageId = @SmsMessageId AND TenantId = @TenantId;
                """, connection, transaction))
            {
                audit.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = smsMessageId;
                audit.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenant.TenantId;
                audit.Parameters.Add("@TenantSmsLogId", SqlDbType.BigInt).Value = tenantSmsLogId;
                audit.Parameters.Add("@PreviousAttempts", SqlDbType.TinyInt).Value = jobAttemptCount;
                audit.Parameters.Add("@MaxAttempts", SqlDbType.TinyInt).Value = jobMaxAttempts;
                await audit.ExecuteNonQueryAsync(ct);
            }

            await transaction.CommitAsync(ct);
            logger.LogInformation(
                "Manual retry returned existing SMS {SmsMessageId} and Job to the queue for tenant {TenantId}.",
                smsMessageId, tenant.TenantId);
            return RequeueResult.Queued;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
}
