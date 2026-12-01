using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using TaskFlow.Worker.Configuration;
using TaskFlow.Worker.Data;
using TaskFlow.Worker.Models;
using TaskFlow.Worker.Services;

namespace TaskFlow.Worker.Handlers;

/// <summary>
/// Sends SMS messages through a durable submission claim. Ambiguous provider outcomes
/// are retried by SmsAmbiguousSubmissionRetryService with a bounded retry policy.
/// </summary>
public sealed class SendSmsHandler(
    JobRepository jobs,
    SmsWalletRepository wallet,
    TenantRegistryRepository tenantRegistry,
    TenantSqlConnectionFactory tenantConnections,
    TenantDatabaseLock tenantLock,
    ISmsGateway gateway,
    IOptions<SmsDeliveryOptions> deliveryOptions,
    IOptions<SmsBillingOptions> billingOptions,
    ILogger<SendSmsHandler> logger) : IJobHandler
{
    public string JobType => "SendSms";

    public async Task HandleAsync(ClaimedJob job, CancellationToken cancellationToken)
    {
        using var payload = JsonDocument.Parse(job.Payload);
        if (!payload.RootElement.TryGetProperty("smsMessageId", out var idElement) ||
            !idElement.TryGetInt64(out var smsMessageId) || smsMessageId <= 0)
            throw new InvalidOperationException("SendSms payload must contain a positive smsMessageId.");

        long? reminderOccurrenceId = null;
        if (payload.RootElement.TryGetProperty("reminderOccurrenceId", out var occurrenceNode))
        {
            if (!occurrenceNode.TryGetInt64(out var parsedOccurrenceId) || parsedOccurrenceId <= 0)
                throw new InvalidOperationException("SendSms reminderOccurrenceId must be a positive integer when supplied.");
            reminderOccurrenceId = parsedOccurrenceId;
        }

        var tenantId = job.TenantId
            ?? throw new InvalidOperationException("SMS jobs require TenantId.");

        await using var connection = await jobs.OpenConnectionAsync(cancellationToken);

        long tenantDatabaseId;
        await using (var tenantIdCommand = new SqlCommand("""
            SELECT TenantDatabaseId FROM dbo.SmsMessages
            WHERE SmsMessageId = @SmsMessageId AND TenantId = @TenantId;
            """, connection))
        {
            tenantIdCommand.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = smsMessageId;
            tenantIdCommand.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
            var value = await tenantIdCommand.ExecuteScalarAsync(cancellationToken);
            if (value is null || value is DBNull)
                throw new InvalidOperationException($"SMS {smsMessageId} has no owning TenantDatabaseId. Apply migration 009 and republish the job.");
            tenantDatabaseId = Convert.ToInt64(value);
        }

        var tenant = await tenantRegistry.GetActiveDatabaseAsync(tenantId, tenantDatabaseId, cancellationToken)
            ?? throw new InvalidOperationException($"Active TenantDatabaseId {tenantDatabaseId} was not found for TenantId {tenantId}.");
        await using var tenantConnection = await tenantConnections.OpenAsync(tenant, cancellationToken);
        await using var tenantLease = await tenantLock.AcquireAsync(
            tenantConnection, tenantDatabaseId, $"job:{job.JobId}", cancellationToken);

        // A reminder can be cancelled after its ExecuteReminder job created the SMS job.
        // Recheck the schedule immediately before claiming the SMS for provider submission.
        if (reminderOccurrenceId.HasValue)
        {
            await using var reminderCheck = new SqlCommand("""
                SELECT CASE WHEN EXISTS
                (
                    SELECT 1
                    FROM notification.ReminderOccurrences o
                    INNER JOIN notification.ReminderSchedules s
                        ON s.ReminderScheduleId = o.ReminderScheduleId
                    WHERE o.ReminderOccurrenceId = @OccurrenceId
                      AND o.Status = 2
                      AND o.ScheduleVersion = s.ScheduleVersion
                      AND s.IsEnabled = 1
                ) THEN 1 ELSE 0 END;
                """, tenantConnection);
            reminderCheck.Parameters.Add("@OccurrenceId", SqlDbType.BigInt).Value = reminderOccurrenceId.Value;
            if (Convert.ToInt32(await reminderCheck.ExecuteScalarAsync(cancellationToken)) != 1)
            {
                await MarkReminderSmsCancelledAsync(
                    connection, smsMessageId, tenantId, reminderOccurrenceId.Value, cancellationToken);
                logger.LogInformation(
                    "Skipping SMS message {SmsMessageId}: reminder occurrence {OccurrenceId} was cancelled or superseded before submission.",
                    smsMessageId, reminderOccurrenceId.Value);
                return;
            }
        }

        await using var read = new SqlCommand("""
            SELECT m.SmsMessageId, m.TenantId, m.Mobile, m.Message,
                   s.ProviderCode, s.SenderNumber, s.IsEnabled, m.SubmissionState,
                   m.WalletState, m.WalletReservationId, m.TenantChargeToman
            FROM dbo.SmsMessages AS m
            LEFT JOIN dbo.TenantSmsSettings AS s ON s.TenantId = m.TenantId
            WHERE m.SmsMessageId = @SmsMessageId AND m.TenantId = @TenantId;
            """, connection);
        read.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = smsMessageId;
        read.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;

        SmsMessage sms;
        bool enabled;
        byte submissionState;
        byte walletState;
        Guid? walletReservationId;
        long? tenantChargeToman;
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException(
                    $"SMS message {smsMessageId} was not found for tenant {tenantId}.");

            sms = new SmsMessage(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5));
            enabled = !reader.IsDBNull(6) && reader.GetBoolean(6);
            submissionState = reader.GetByte(7);
            walletState = reader.GetByte(8);
            walletReservationId = reader.IsDBNull(9) ? null : reader.GetGuid(9);
            tenantChargeToman = reader.IsDBNull(10) ? null : reader.GetInt64(10);
        }

        // Any non-pending state is a hard no-resend guard. Sending/Unknown requires
        // reconciliation; Accepted is handled only by the delivery checker.
        if (submissionState != 0)
        {
            logger.LogWarning(
                "Skipping SendSms job {JobId}: SmsMessage {SmsMessageId} has SubmissionState {State}; no provider request will be repeated.",
                job.JobId, smsMessageId, submissionState);
            return;
        }

        if (!enabled)
            throw new InvalidOperationException(
                $"SMS is disabled or not configured for tenant {sms.TenantId}.");

        // Validate local configuration before reserving tenant credit.
        gateway.Validate(sms);

        Guid? activeReservationId = walletReservationId;
        if (walletState == 3)
        {
            // A confirmed provider rejection released the prior hold. If an operator
            // explicitly requeues this logical message, it gets a fresh reservation ID.
            var nextReservationId = Guid.NewGuid();
            await using var resetReleased = new SqlCommand("""
                UPDATE dbo.SmsMessages
                SET WalletState = 0,
                    WalletReservationId = @NewReservationId,
                    WalletTransactionId = NULL,
                    WalletReservedAt = NULL,
                    WalletFinalizedAt = NULL,
                    WalletNextRetryAt = NULL,
                    WalletLastError = NULL
                WHERE SmsMessageId = @SmsMessageId
                  AND TenantId = @TenantId
                  AND SubmissionState = 0
                  AND WalletState = 3;
                """, connection);
            resetReleased.Parameters.Add("@NewReservationId", SqlDbType.UniqueIdentifier).Value = nextReservationId;
            resetReleased.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = sms.SmsMessageId;
            resetReleased.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = sms.TenantId;
            if (await resetReleased.ExecuteNonQueryAsync(cancellationToken) == 1)
            {
                walletState = 0;
                walletReservationId = nextReservationId;
                activeReservationId = nextReservationId;
            }
            else
            {
                logger.LogWarning("SMS {SmsMessageId} was not re-reserved because its state changed.", sms.SmsMessageId);
                return;
            }
        }

        if (walletState is 2 or 4)
        {
            logger.LogWarning(
                "Skipping SMS message {SmsMessageId}: wallet state {WalletState} is terminal or requires reconciliation.",
                sms.SmsMessageId, walletState);
            return;
        }

        if (billingOptions.Value.Enabled || walletState != 0 || walletReservationId.HasValue || tenantChargeToman.HasValue)
        {
        if (walletState != 5) // 5 = explicitly exempt/free message.
        {
            if (walletState == 1 &&
                (!walletReservationId.HasValue || !tenantChargeToman.HasValue))
                throw new InvalidOperationException(
                    $"SMS {sms.SmsMessageId} has a reserved wallet state without its billing snapshot.");

            if (!tenantChargeToman.HasValue || !walletReservationId.HasValue)
            {
                var activeProfile = await wallet.GetActivePricingProfileAsync(cancellationToken);
                var encoding = SmsPricingCalculator.DetectEncoding(sms.Message, activeProfile.Gsm7ExtensionCharacters);
                var tariff = await wallet.GetPricingAsync(sms.TenantId, encoding, activeProfile.ProfileVersion, cancellationToken);
                var snapshot = SmsPricingCalculator.Calculate(
                    sms.Message, tariff.Profile, tariff.PricingVersion, tariff.PricePerSegmentToman);
                var reservationId = Guid.NewGuid();

                await using var savePricing = new SqlCommand("""
                    UPDATE dbo.SmsMessages
                    SET Encoding = @Encoding,
                        CharacterCount = @CharacterCount,
                        EncodedUnitCount = @EncodedUnitCount,
                        SegmentCount = @SegmentCount,
                        TenantChargeToman = @TenantChargeToman,
                        PricingVersion = @PricingVersion,
                        PricingProfileVersion = @PricingProfileVersion,
                        WalletReservationId = @WalletReservationId,
                        BillingStatus = 1,
                        WalletState = 0,
                        WalletLastError = NULL
                    WHERE SmsMessageId = @SmsMessageId
                      AND TenantId = @TenantId
                      AND WalletState = 0
                      AND TenantChargeToman IS NULL;
                    """, connection);
                savePricing.Parameters.Add("@Encoding", SqlDbType.NVarChar, 10).Value = snapshot.Encoding;
                savePricing.Parameters.Add("@CharacterCount", SqlDbType.Int).Value = snapshot.CharacterCount;
                savePricing.Parameters.Add("@EncodedUnitCount", SqlDbType.Int).Value = snapshot.EncodedUnitCount;
                savePricing.Parameters.Add("@SegmentCount", SqlDbType.Int).Value = snapshot.SegmentCount;
                savePricing.Parameters.Add("@TenantChargeToman", SqlDbType.BigInt).Value = snapshot.TenantChargeToman;
                savePricing.Parameters.Add("@PricingVersion", SqlDbType.NVarChar, 50).Value = snapshot.PricingVersion;
                savePricing.Parameters.Add("@PricingProfileVersion", SqlDbType.NVarChar, 50).Value = snapshot.PricingProfileVersion;
                savePricing.Parameters.Add("@WalletReservationId", SqlDbType.UniqueIdentifier).Value = reservationId;
                savePricing.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = sms.SmsMessageId;
                savePricing.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = sms.TenantId;
                var saved = await savePricing.ExecuteNonQueryAsync(cancellationToken);

                if (saved == 1)
                {
                    tenantChargeToman = snapshot.TenantChargeToman;
                    walletReservationId = reservationId;
                    activeReservationId = reservationId;
                    walletState = 0;
                }
                else
                {
                    // A parallel worker may have persisted the immutable snapshot first.
                    await using var reload = new SqlCommand("""
                        SELECT WalletReservationId, TenantChargeToman, WalletState
                        FROM dbo.SmsMessages
                        WHERE SmsMessageId = @SmsMessageId AND TenantId = @TenantId;
                        """, connection);
                    reload.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = sms.SmsMessageId;
                    reload.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = sms.TenantId;
                    await using var reader = await reload.ExecuteReaderAsync(cancellationToken);
                    if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(0) || reader.IsDBNull(1))
                        throw new InvalidOperationException("The SMS pricing snapshot could not be persisted or recovered.");
                    walletReservationId = reader.GetGuid(0);
                    tenantChargeToman = reader.GetInt64(1);
                    walletState = reader.GetByte(2);
                    activeReservationId = walletReservationId;
                }
            }

            if (tenantChargeToman.Value == 0)
            {
                await MarkWalletStateAsync(connection, sms, 5, null, null,
                    "Message is exempt because its configured tariff is zero.", cancellationToken);
                walletState = 5;
            }
            else
            {
                var reservation = await wallet.ReserveAsync(
                    sms.TenantId, sms.SmsMessageId, walletReservationId!.Value,
                    tenantChargeToman.Value, cancellationToken);
                if (!reservation.Success)
                {
                    var error = reservation.ErrorCode ?? "WalletReservationFailed";
                    var isInsufficientBalance = error.StartsWith("InsufficientBalance", StringComparison.OrdinalIgnoreCase);
                    var eventType = isInsufficientBalance ? "InsufficientBalance" : "WalletReservationFailed";
                    var userDescription = isInsufficientBalance
                        ? "اعتبار کیف پول پیامک کافی نیست. لطفاً کیف پول پیامک را شارژ کنید. پس از تأیید شارژ و کافی‌شدن موجودی، پیامک به‌صورت خودکار برای ارسال مجدد در صف قرار می‌گیرد."
                        : "رزرو اعتبار کیف پول پیامک انجام نشد. لطفاً موجودی کیف پول و وضعیت آن را بررسی کنید یا با پشتیبانی تماس بگیرید.";
                    await using var failBilling = new SqlCommand("""
                        UPDATE dbo.SmsMessages
                        SET BillingStatus = 3,
                            BillingRetryAfter = DATEADD(SECOND, 30, SYSUTCDATETIME()),
                            WalletLastError = @Error
                        WHERE SmsMessageId = @SmsMessageId AND TenantId = @TenantId;
                        INSERT dbo.SmsLogs(SmsMessageId, ProviderCode, EventType, Description)
                        VALUES(@SmsMessageId, @ProviderCode, @EventType, @Description);
                        """, connection);
                    failBilling.Parameters.Add("@Error", SqlDbType.NVarChar, 1000).Value = error;
                    failBilling.Parameters.Add("@EventType", SqlDbType.NVarChar, 50).Value = eventType;
                    failBilling.Parameters.Add("@Description", SqlDbType.NVarChar, 1000).Value = userDescription;
                    failBilling.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = sms.SmsMessageId;
                    failBilling.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = sms.TenantId;
                    failBilling.Parameters.Add("@ProviderCode", SqlDbType.NVarChar, 100).Value =
                        (object?)sms.ProviderCode ?? DBNull.Value;
                    await failBilling.ExecuteNonQueryAsync(cancellationToken);
                    logger.LogWarning(
                        "SMS message {SmsMessageId} was not sent because wallet reservation failed: {ErrorCode}.",
                        sms.SmsMessageId, error);
                    return;
                }

                activeReservationId = reservation.ReservationId;
                await using var markReserved = new SqlCommand("""
                    UPDATE dbo.SmsMessages
                    SET WalletState = 1,
                        WalletTransactionId = @WalletTransactionId,
                        WalletReservedAt = COALESCE(WalletReservedAt, SYSUTCDATETIME()),
                        WalletLastError = NULL
                    WHERE SmsMessageId = @SmsMessageId
                      AND TenantId = @TenantId
                      AND WalletReservationId = @WalletReservationId
                      AND WalletState IN (0,1);
                    """, connection);
                markReserved.Parameters.Add("@WalletTransactionId", SqlDbType.BigInt).Value =
                    (object?)reservation.WalletTransactionId ?? DBNull.Value;
                markReserved.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = sms.SmsMessageId;
                markReserved.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = sms.TenantId;
                markReserved.Parameters.Add("@WalletReservationId", SqlDbType.UniqueIdentifier).Value = reservation.ReservationId;
                if (await markReserved.ExecuteNonQueryAsync(cancellationToken) != 1)
                    throw new InvalidOperationException("SMS wallet reservation could not be linked to the TaskFlow message.");
                walletState = 1;
            }
        }
        }

        await using (var claim = new SqlCommand("""
            UPDATE dbo.SmsMessages
            SET SubmissionState = 1,
                SubmissionStartedAt = SYSUTCDATETIME(),
                LastError = NULL
            WHERE SmsMessageId = @SmsMessageId
              AND TenantId = @TenantId
              AND SubmissionState = 0;
            """, connection))
        {
            claim.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = sms.SmsMessageId;
            claim.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = sms.TenantId;
            claim.Parameters.Add("@ReminderOccurrenceId", SqlDbType.BigInt).Value =
                (object?)reminderOccurrenceId ?? DBNull.Value;
            if (await claim.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                if (reminderOccurrenceId.HasValue)
                    await MarkReminderSmsCancelledAsync(
                        connection, smsMessageId, tenantId, reminderOccurrenceId.Value, cancellationToken);
                logger.LogInformation(
                    "Skipping SMS message {SmsMessageId}: it could not be claimed, or its reminder was cancelled.",
                    smsMessageId);
                return;
            }
        }

        SmsSendResult result;
        try
        {
            result = await gateway.SendAsync(
                sms,
                job.IdempotencyKey ?? $"taskflow-sms-{sms.SmsMessageId}",
                cancellationToken);
        }
        catch (SmsGatewayConfigurationException)
        {
            await ResetToPendingAsync(connection, sms, cancellationToken);
            throw;
        }
        catch (SmsProviderRejectedException ex)
        {
            await PersistSubmissionFailureAsync(connection, sms, 3, "ProviderRejected", ex.Message);
            if (activeReservationId.HasValue)
            {
                try
                {
                    var transactionId = await wallet.FinalizeAsync(activeReservationId.Value, false, CancellationToken.None);
                    await MarkWalletStateAsync(connection, sms, 3, transactionId, ex.Message, ex.Message, CancellationToken.None);
                }
                catch (Exception walletError)
                {
                    logger.LogError(walletError, "Could not release SMS wallet reservation {ReservationId}; reconciliation is required.", activeReservationId);
                }
            }
            logger.LogWarning(ex, "ParsGreen rejected SMS message {SmsMessageId}.", sms.SmsMessageId);
            return;
        }
        catch (SmsSubmissionOutcomeUnknownException ex)
        {
            await PersistSubmissionFailureAsync(connection, sms, 4, "SubmissionUnknown", ex.Message);
            if (activeReservationId.HasValue)
                await MarkWalletStateAsync(connection, sms, 1, null, ex.Message,
                    "Wallet reservation remains held while bounded submission retries are pending.",
                    CancellationToken.None);
            logger.LogWarning(ex,
                "SMS message {SmsMessageId} has an ambiguous provider outcome. A bounded automatic retry has been scheduled when eligible.",
                sms.SmsMessageId);
            return;
        }

        var hasProviderId = !string.IsNullOrWhiteSpace(result.ProviderMessageId);
        var firstCheckDelay = Math.Clamp(deliveryOptions.Value.FirstCheckDelaySeconds, 30, 3600);
        var acceptedDescription = hasProviderId
            ? "ParsGreen accepted the SMS request. Delivery has not yet been confirmed."
            : "ParsGreen accepted the SMS request but returned no ReqID; delivery tracking is unavailable.";

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using var update = new SqlCommand("""
                UPDATE dbo.SmsMessages
                SET Status = 1,
                    SubmissionState = 2,
                    ProviderMessageId = @ProviderMessageId,
                    AcceptedAt = SYSUTCDATETIME(),
                    DeliveryState = CASE WHEN @HasProviderId = 1 THEN 1 ELSE 5 END,
                    NextDeliveryCheckAt = CASE
                        WHEN @HasProviderId = 1 THEN DATEADD(SECOND, @FirstCheckDelaySeconds, SYSUTCDATETIME())
                        ELSE NULL
                    END,
                    LastError = CASE WHEN @HasProviderId = 1 THEN NULL
                        ELSE N'Accepted by ParsGreen, but ReqID was not returned; CheckDelivery cannot be called.' END
                WHERE SmsMessageId = @SmsMessageId
                  AND TenantId = @TenantId
                  AND SubmissionState = 1;

                IF @@ROWCOUNT <> 1
                    THROW 51001, 'SMS submission state changed before acceptance could be persisted.', 1;

                INSERT INTO dbo.SmsLogs
                    (SmsMessageId, ProviderCode, ProviderMessageId, EventType, Description)
                VALUES
                    (@SmsMessageId, @ProviderCode, @ProviderMessageId,
                     N'Accepted', @Description);
                """, connection, transaction);
            update.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = sms.SmsMessageId;
            update.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = sms.TenantId;
            update.Parameters.Add("@ProviderCode", SqlDbType.NVarChar, 100).Value =
                (object?)sms.ProviderCode ?? DBNull.Value;
            update.Parameters.Add("@ProviderMessageId", SqlDbType.NVarChar, 300).Value =
                (object?)result.ProviderMessageId ?? DBNull.Value;
            update.Parameters.Add("@HasProviderId", SqlDbType.Bit).Value = hasProviderId;
            update.Parameters.Add("@FirstCheckDelaySeconds", SqlDbType.Int).Value = firstCheckDelay;
            update.Parameters.Add("@Description", SqlDbType.NVarChar, 1000).Value = acceptedDescription;
            await update.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }

        if (activeReservationId.HasValue && walletState == 1)
        {
            try
            {
                var walletTransactionId = await wallet.FinalizeAsync(
                    activeReservationId.Value, true, CancellationToken.None);
                await MarkWalletStateAsync(connection, sms, 2, walletTransactionId, null,
                    "SMS wallet reservation captured after provider acceptance.", CancellationToken.None);
            }
            catch (Exception walletError)
            {
                await MarkWalletStateAsync(connection, sms, 4, null, walletError.Message,
                    "Provider accepted SMS, but wallet capture needs reconciliation.", CancellationToken.None);
                logger.LogError(walletError,
                    "Provider accepted SMS {SmsMessageId}, but wallet capture failed. Reservation {ReservationId} requires reconciliation.",
                    sms.SmsMessageId, activeReservationId);
            }
        }
    }

    private static async Task MarkWalletStateAsync(
        SqlConnection connection,
        SmsMessage sms,
        byte state,
        long? walletTransactionId,
        string? error,
        string description,
        CancellationToken ct)
    {
        await using var command = new SqlCommand("""
            UPDATE dbo.SmsMessages
            SET WalletState = @WalletState,
                WalletTransactionId = COALESCE(@WalletTransactionId, WalletTransactionId),
                WalletFinalizedAt = CASE WHEN @WalletState IN (2,3) THEN SYSUTCDATETIME() ELSE WalletFinalizedAt END,
                WalletLastError = @Error,
                WalletNextRetryAt = CASE WHEN @WalletState IN (2,3,5) THEN NULL ELSE WalletNextRetryAt END,
                BillingStatus = CASE WHEN @WalletState = 2 THEN 2 WHEN @WalletState = 5 THEN 4 ELSE BillingStatus END
            WHERE SmsMessageId = @SmsMessageId AND TenantId = @TenantId;

            INSERT dbo.SmsLogs(SmsMessageId, ProviderCode, EventType, Description)
            VALUES(@SmsMessageId, @ProviderCode, @EventType, @Description);
            """, connection);
        command.Parameters.Add("@WalletState", SqlDbType.TinyInt).Value = state;
        command.Parameters.Add("@WalletTransactionId", SqlDbType.BigInt).Value =
            (object?)walletTransactionId ?? DBNull.Value;
        command.Parameters.Add("@Error", SqlDbType.NVarChar, 1000).Value =
            (object?)(error is null ? null : error.Length > 1000 ? error[..1000] : error) ?? DBNull.Value;
        command.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = sms.SmsMessageId;
        command.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = sms.TenantId;
        command.Parameters.Add("@ProviderCode", SqlDbType.NVarChar, 100).Value =
            (object?)sms.ProviderCode ?? DBNull.Value;
        command.Parameters.Add("@EventType", SqlDbType.NVarChar, 50).Value = state switch
        {
            2 => "WalletCaptured",
            3 => "WalletReleased",
            4 => "WalletNeedsReview",
            5 => "WalletExempt",
            _ => "WalletStateChanged"
        };
        command.Parameters.Add("@Description", SqlDbType.NVarChar, 1000).Value =
            description.Length > 1000 ? description[..1000] : description;
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task MarkReminderSmsCancelledAsync(
        SqlConnection connection,
        long smsMessageId,
        long tenantId,
        long reminderOccurrenceId,
        CancellationToken cancellationToken)
    {
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            long? cancelledMessageId = null;
            string? providerCode = null;
            await using (var update = new SqlCommand("""
                UPDATE dbo.SmsMessages
                SET LastError = N'Reminder schedule was cancelled before provider submission.'
                OUTPUT INSERTED.SmsMessageId, INSERTED.ProviderCode
                WHERE SmsMessageId = @SmsMessageId
                  AND TenantId = @TenantId
                  AND SubmissionState = 0
                  AND AcceptedAt IS NULL;
                """, connection, transaction))
            {
                update.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = smsMessageId;
                update.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
                await using var reader = await update.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    cancelledMessageId = reader.GetInt64(0);
                    providerCode = reader.IsDBNull(1) ? null : reader.GetString(1);
                }
            }

            if (cancelledMessageId.HasValue)
            {
                await using var log = new SqlCommand("""
                    INSERT INTO dbo.SmsLogs
                        (SmsMessageId, ProviderCode, EventType, Description)
                    VALUES
                        (@SmsMessageId, @ProviderCode, N'ReminderCancelled',
                         @Description);
                    """, connection, transaction);
                log.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = cancelledMessageId.Value;
                log.Parameters.Add("@ProviderCode", SqlDbType.NVarChar, 100).Value =
                    (object?)providerCode ?? DBNull.Value;
                log.Parameters.Add("@Description", SqlDbType.NVarChar, 1000).Value =
                    $"Reminder occurrence {reminderOccurrenceId} was cancelled before SMS submission.";
                await log.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task ResetToPendingAsync(
        SqlConnection connection,
        SmsMessage sms,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("""
            UPDATE dbo.SmsMessages
            SET SubmissionState = 0,
                SubmissionStartedAt = NULL
            WHERE SmsMessageId = @SmsMessageId
              AND TenantId = @TenantId
              AND SubmissionState = 1;
            """, connection);
        command.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = sms.SmsMessageId;
        command.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = sms.TenantId;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task PersistSubmissionFailureAsync(
        SqlConnection connection,
        SmsMessage sms,
        byte state,
        string eventType,
        string error)
    {
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(CancellationToken.None);
        try
        {
            await using var command = new SqlCommand("""
                UPDATE dbo.SmsMessages
                SET SubmissionState = @State,
                    DeliveryState = 5,
                    NextDeliveryCheckAt = NULL,
                    SubmissionRetryAfter = CASE
                        WHEN @State <> 4 OR ProviderMessageId IS NOT NULL THEN NULL
                        WHEN SubmissionRetryCount = 0 THEN DATEADD(MINUTE, 2, SYSUTCDATETIME())
                        WHEN SubmissionRetryCount = 1 THEN DATEADD(MINUTE, 10, SYSUTCDATETIME())
                        WHEN SubmissionRetryCount = 2 THEN DATEADD(MINUTE, 30, SYSUTCDATETIME())
                        ELSE NULL
                    END,
                    LastError = @Error
                WHERE SmsMessageId = @SmsMessageId
                  AND TenantId = @TenantId
                  AND SubmissionState = 1;

                INSERT INTO dbo.SmsLogs
                    (SmsMessageId, ProviderCode, ProviderMessageId, EventType, Description)
                SELECT @SmsMessageId, @ProviderCode, ProviderMessageId, @EventType, @Error
                FROM dbo.SmsMessages
                WHERE SmsMessageId = @SmsMessageId AND TenantId = @TenantId;
                """, connection, transaction);
            command.Parameters.Add("@State", SqlDbType.TinyInt).Value = state;
            command.Parameters.Add("@Error", SqlDbType.NVarChar, 2000).Value =
                error.Length > 2000 ? error[..2000] : error;
            command.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = sms.SmsMessageId;
            command.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = sms.TenantId;
            command.Parameters.Add("@ProviderCode", SqlDbType.NVarChar, 100).Value =
                (object?)sms.ProviderCode ?? DBNull.Value;
            command.Parameters.Add("@EventType", SqlDbType.NVarChar, 50).Value = eventType;
            await command.ExecuteNonQueryAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
}
