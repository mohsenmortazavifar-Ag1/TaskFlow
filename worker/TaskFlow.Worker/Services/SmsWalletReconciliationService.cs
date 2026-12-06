using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using TaskFlow.Worker.Data;

namespace TaskFlow.Worker.Services;

/// <summary>
/// Finalizes SMS wallet reservations from the provider submission outcome.
/// ParsGreen acceptance (SubmissionState=2) is success; explicit rejection
/// (SubmissionState=3) releases the hold; ambiguous submission (SubmissionState=4)
/// is captured under the approved billing policy. Finalization is idempotent.
/// </summary>
public sealed class SmsWalletReconciliationService(
    JobRepository jobs,
    SmsWalletRepository wallet,
    ILogger<SmsWalletReconciliationService> logger) : BackgroundService
{
    private const int SendingTimeoutMinutes = 5;

    private sealed record PendingFinalization(
        long SmsMessageId, long TenantId, Guid ReservationId, byte SubmissionState);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("SMS wallet reconciliation service started; delivery checks are not used.");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await MarkStaleSubmissionsUnknownAsync(stoppingToken);
                await ReconcileBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "SMS wallet reconciliation cycle failed."); }

            try { await timer.WaitForNextTickAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task MarkStaleSubmissionsUnknownAsync(CancellationToken ct)
    {
        await using var connection = await jobs.OpenConnectionAsync(ct);
        await using var command = new SqlCommand("""
            DECLARE @Changed TABLE (SmsMessageId BIGINT PRIMARY KEY);

            UPDATE dbo.SmsMessages
            SET SubmissionState = 4,
                DeliveryState = 5,
                NextDeliveryCheckAt = NULL,
                LastError = COALESCE(LastError,
                    N'Worker did not persist the ParsGreen response after dispatch. Provider acceptance is unknown; automatic resend is blocked.')
            OUTPUT inserted.SmsMessageId INTO @Changed(SmsMessageId)
            WHERE SubmissionState = 1
              AND SubmissionStartedAt < DATEADD(MINUTE, -@TimeoutMinutes, SYSUTCDATETIME());

            INSERT dbo.SmsLogs(SmsMessageId, ProviderCode, ProviderMessageId, EventType, Description)
            SELECT m.SmsMessageId, m.ProviderCode, m.ProviderMessageId,
                   N'SubmissionUnknown',
                   N'Worker did not persist the ParsGreen response after dispatch. Provider acceptance is unknown; automatic resend is blocked.'
            FROM dbo.SmsMessages m
            INNER JOIN @Changed c ON c.SmsMessageId = m.SmsMessageId;
            """, connection);
        command.Parameters.Add("@TimeoutMinutes", SqlDbType.Int).Value = SendingTimeoutMinutes;
        var count = await command.ExecuteNonQueryAsync(ct);
        if (count > 0)
            logger.LogError("{Count} stale SMS submissions were moved to Unknown; automatic resend is blocked.", count);
    }

    private async Task ReconcileBatchAsync(CancellationToken ct)
    {
        var pending = new List<PendingFinalization>();
        await using (var connection = await jobs.OpenConnectionAsync(ct))
        await using (var command = new SqlCommand("""
            SELECT TOP (100) SmsMessageId, TenantId, WalletReservationId, SubmissionState
            FROM dbo.SmsMessages
            WHERE WalletState IN (1,4)
              AND SubmissionState IN (2,3,4)
              AND WalletReservationId IS NOT NULL
              AND (WalletNextRetryAt IS NULL OR WalletNextRetryAt <= SYSUTCDATETIME())
            ORDER BY COALESCE(WalletReservedAt, CreatedAt), SmsMessageId;
            """, connection))
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                pending.Add(new PendingFinalization(
                    reader.GetInt64(0), reader.GetInt64(1), reader.GetGuid(2), reader.GetByte(3)));
        }

        foreach (var item in pending)
        {
            ct.ThrowIfCancellationRequested();
            var ambiguous = item.SubmissionState == 4;
            var capture = item.SubmissionState is 2 or 4;
            var description = item.SubmissionState switch
            {
                2 => "SMS wallet reservation captured after ParsGreen returned R_Success=true.",
                3 => "SMS wallet reservation released after ParsGreen returned R_Success=false.",
                _ => "SMS wallet reservation captured under the approved ambiguous-submission billing policy. Provider acceptance remains unknown."
            };

            try
            {
                var transactionId = await wallet.FinalizeAsync(
                    item.ReservationId, capture, ct, description);

                await using var connection = await jobs.OpenConnectionAsync(ct);
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);
                try
                {
                    await using var update = new SqlCommand("""
                        UPDATE dbo.SmsMessages
                        SET WalletState = @WalletState,
                            WalletTransactionId = @WalletTransactionId,
                            WalletFinalizedAt = COALESCE(WalletFinalizedAt, SYSUTCDATETIME()),
                            WalletLastError = NULL,
                            WalletNextRetryAt = NULL,
                            BillingStatus = CASE WHEN @WalletState = 2 THEN 2 ELSE BillingStatus END
                        WHERE SmsMessageId = @SmsMessageId
                          AND TenantId = @TenantId
                          AND WalletReservationId = @ReservationId
                          AND SubmissionState = @SubmissionState
                          AND WalletState IN (1,4);
                        """, connection, transaction);
                    update.Parameters.Add("@WalletState", SqlDbType.TinyInt).Value = capture ? (byte)2 : (byte)3;
                    update.Parameters.Add("@WalletTransactionId", SqlDbType.BigInt).Value = transactionId;
                    update.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = item.SmsMessageId;
                    update.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = item.TenantId;
                    update.Parameters.Add("@ReservationId", SqlDbType.UniqueIdentifier).Value = item.ReservationId;
                    update.Parameters.Add("@SubmissionState", SqlDbType.TinyInt).Value = item.SubmissionState;
                    var changed = await update.ExecuteNonQueryAsync(ct);

                    if (changed > 0 && ambiguous)
                    {
                        await using var log = new SqlCommand("""
                            INSERT dbo.SmsLogs(SmsMessageId, EventType, Description)
                            VALUES(@SmsMessageId, N'WalletCapturedAmbiguous', @Description);
                            """, connection, transaction);
                        log.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = item.SmsMessageId;
                        log.Parameters.Add("@Description", SqlDbType.NVarChar, 1000).Value = description;
                        await log.ExecuteNonQueryAsync(ct);
                    }

                    await transaction.CommitAsync(ct);
                    if (changed > 0)
                        logger.LogInformation(
                            "Reconciled SMS wallet {Action} for message {SmsMessageId}; submission state is {SubmissionState}.",
                            capture ? "capture" : "release", item.SmsMessageId, item.SubmissionState);
                }
                catch
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    throw;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Could not reconcile SMS wallet reservation {ReservationId} for message {SmsMessageId}.",
                    item.ReservationId, item.SmsMessageId);
                await RecordRetryErrorAsync(item, ex.Message, ct);
            }
        }
    }

    private async Task RecordRetryErrorAsync(PendingFinalization item, string error, CancellationToken ct)
    {
        await using var connection = await jobs.OpenConnectionAsync(ct);
        await using var command = new SqlCommand("""
            UPDATE dbo.SmsMessages
            SET WalletState = 4,
                WalletLastError = @Error,
                WalletNextRetryAt = DATEADD(MINUTE, 5, SYSUTCDATETIME())
            WHERE SmsMessageId = @SmsMessageId
              AND TenantId = @TenantId
              AND WalletReservationId = @ReservationId
              AND SubmissionState = @SubmissionState
              AND WalletState IN (1,4);
            """, connection);
        command.Parameters.Add("@Error", SqlDbType.NVarChar, 1000).Value =
            error.Length > 1000 ? error[..1000] : error;
        command.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = item.SmsMessageId;
        command.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = item.TenantId;
        command.Parameters.Add("@ReservationId", SqlDbType.UniqueIdentifier).Value = item.ReservationId;
        command.Parameters.Add("@SubmissionState", SqlDbType.TinyInt).Value = item.SubmissionState;
        await command.ExecuteNonQueryAsync(ct);
    }
}
