using System.Data;
using Microsoft.Data.SqlClient;
using TaskFlow.Worker.Data;

namespace TaskFlow.Worker.Services;

/// <summary>
/// Captures provider-confirmed delivered messages, captures ambiguous submissions
/// under the approved billing policy, and releases only definitively rejected or undelivered submissions.
/// Finalization procedures are idempotent.
/// </summary>
public sealed class SmsWalletReconciliationService(
    JobRepository jobs,
    SmsWalletRepository wallet,
    ILogger<SmsWalletReconciliationService> logger) : BackgroundService
{
    private sealed record PendingFinalization(
        long SmsMessageId, long TenantId, Guid ReservationId, byte SubmissionState, byte DeliveryState);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("SMS wallet reconciliation service started.");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await ReconcileBatchAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "SMS wallet reconciliation cycle failed."); }

            try { await timer.WaitForNextTickAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private async Task ReconcileBatchAsync(CancellationToken ct)
    {
        var pending = new List<PendingFinalization>();
        await using (var connection = await jobs.OpenConnectionAsync(ct))
        await using (var command = new SqlCommand("""
            SELECT TOP (100) SmsMessageId, TenantId, WalletReservationId, SubmissionState, DeliveryState
            FROM dbo.SmsMessages
            WHERE WalletState IN (1,4)
              AND (
                    SubmissionState = 3
                    OR (SubmissionState = 2 AND DeliveryState IN (2,3))
                    OR SubmissionState = 4
                  )
              AND WalletReservationId IS NOT NULL
              AND (WalletNextRetryAt IS NULL OR WalletNextRetryAt <= SYSUTCDATETIME())
            ORDER BY COALESCE(WalletReservedAt, CreatedAt), SmsMessageId;
            """, connection))
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                pending.Add(new PendingFinalization(
                    reader.GetInt64(0), reader.GetInt64(1), reader.GetGuid(2), reader.GetByte(3), reader.GetByte(4)));
        }

        foreach (var item in pending)
        {
            ct.ThrowIfCancellationRequested();
            var ambiguous = item.SubmissionState == 4;
            var capture = ambiguous || (item.SubmissionState == 2 && item.DeliveryState == 2);
            var description = ambiguous
                ? "Capture reserved SMS credit under the approved ambiguous-submission billing policy. Provider acceptance remains unknown."
                : capture
                    ? "Capture reserved SMS credit after provider-confirmed delivery."
                    : "Release reserved SMS credit after definitive provider rejection or undelivered result.";

            try
            {
                var transactionId = await wallet.FinalizeAsync(
                    item.ReservationId, capture, ct, ambiguous ? description : null);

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
                          AND DeliveryState = @DeliveryState
                          AND WalletState IN (1,4);
                        """, connection, transaction);
                    update.Parameters.Add("@WalletState", SqlDbType.TinyInt).Value = capture ? (byte)2 : (byte)3;
                    update.Parameters.Add("@WalletTransactionId", SqlDbType.BigInt).Value = transactionId;
                    update.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = item.SmsMessageId;
                    update.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = item.TenantId;
                    update.Parameters.Add("@ReservationId", SqlDbType.UniqueIdentifier).Value = item.ReservationId;
                    update.Parameters.Add("@SubmissionState", SqlDbType.TinyInt).Value = item.SubmissionState;
                    update.Parameters.Add("@DeliveryState", SqlDbType.TinyInt).Value = item.DeliveryState;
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
              AND DeliveryState = @DeliveryState
              AND WalletState IN (1,4);
            """, connection);
        command.Parameters.Add("@Error", SqlDbType.NVarChar, 1000).Value =
            error.Length > 1000 ? error[..1000] : error;
        command.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = item.SmsMessageId;
        command.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = item.TenantId;
        command.Parameters.Add("@ReservationId", SqlDbType.UniqueIdentifier).Value = item.ReservationId;
        command.Parameters.Add("@SubmissionState", SqlDbType.TinyInt).Value = item.SubmissionState;
        command.Parameters.Add("@DeliveryState", SqlDbType.TinyInt).Value = item.DeliveryState;
        await command.ExecuteNonQueryAsync(ct);
    }
}
