using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using TaskFlow.Worker.Models;

namespace TaskFlow.Worker.Data;

/// <summary>Transfers tenant outbox events into the central queue with an idempotent key.</summary>
public sealed class CentralJobPublisher(SqlConnectionFactory centralConnections)
{
    public async Task PublishAsync(long tenantId, long tenantDatabaseId, OutboxMessage message, CancellationToken ct)
    {
        if (tenantId != message.TenantId)
            throw new InvalidOperationException("Outbox tenant ID does not match the tenant registry entry.");

        await using var connection = await centralConnections.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);

        try
        {
            var idempotencyKey = message.EventId.ToString("N");
            await using (var exists = new SqlCommand("""
                SELECT JobId
                FROM dbo.Jobs WITH (UPDLOCK, HOLDLOCK)
                WHERE TenantId = @TenantId AND IdempotencyKey = @IdempotencyKey;
                """, connection, transaction))
            {
                exists.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
                exists.Parameters.Add("@IdempotencyKey", SqlDbType.NVarChar, 200).Value = idempotencyKey;
                if (await exists.ExecuteScalarAsync(ct) is not null)
                {
                    await transaction.CommitAsync(ct);
                    return;
                }
            }

            if (string.Equals(message.EventType, "ManualSmsRetryRequested", StringComparison.OrdinalIgnoreCase))
            {
                await PublishManualSmsRetryAsync(connection, transaction, tenantId, tenantDatabaseId,
                    message, idempotencyKey, ct);
                await transaction.CommitAsync(ct);
                return;
            }

            var jobPayload = message.Payload;
            long? smsMessageId = null;
            if (string.Equals(message.JobType, "SendSms", StringComparison.OrdinalIgnoreCase))
            {
                using var json = JsonDocument.Parse(message.Payload);
                var root = json.RootElement;
                if (!root.TryGetProperty("mobile", out var mobileNode) ||
                    !root.TryGetProperty("message", out var messageNode))
                    throw new InvalidOperationException("SendSms outbox payload requires mobile and message fields.");

                var mobile = mobileNode.GetString();
                var text = messageNode.GetString();
                if (string.IsNullOrWhiteSpace(mobile) || string.IsNullOrWhiteSpace(text))
                    throw new InvalidOperationException("SendSms mobile and message must not be empty.");

                var providerCode = root.TryGetProperty("providerCode", out var providerNode)
                    ? providerNode.GetString() : null;

                await using var insertSms = new SqlCommand("""
                    INSERT INTO dbo.SmsMessages(TenantId, TenantDatabaseId, Mobile, Message, ProviderCode, Status, IdempotencyKey)
                    OUTPUT INSERTED.SmsMessageId
                    VALUES(@TenantId, @TenantDatabaseId, @Mobile, @Message, @ProviderCode, 0, @IdempotencyKey);
                    """, connection, transaction);
                insertSms.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
                insertSms.Parameters.Add("@TenantDatabaseId", SqlDbType.BigInt).Value = tenantDatabaseId;
                insertSms.Parameters.Add("@Mobile", SqlDbType.NVarChar, 20).Value = mobile;
                insertSms.Parameters.Add("@Message", SqlDbType.NVarChar, 2000).Value = text;
                insertSms.Parameters.Add("@ProviderCode", SqlDbType.NVarChar, 50).Value =
                    (object?)providerCode ?? DBNull.Value;
                insertSms.Parameters.Add("@IdempotencyKey", SqlDbType.NVarChar, 200).Value = idempotencyKey;
                smsMessageId = Convert.ToInt64(await insertSms.ExecuteScalarAsync(ct));
                jobPayload = JsonSerializer.Serialize(new { smsMessageId = smsMessageId.Value, tenantDatabaseId });
            }

            await using var insertJob = new SqlCommand("""
                INSERT INTO dbo.Jobs
                    (TenantId, QueueName, JobType, Payload, Priority, ScheduledAt, IdempotencyKey)
                OUTPUT INSERTED.JobId
                VALUES
                    (@TenantId, @QueueName, @JobType, @Payload, @Priority, SYSUTCDATETIME(), @IdempotencyKey);
                """, connection, transaction);
            insertJob.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
            insertJob.Parameters.Add("@QueueName", SqlDbType.NVarChar, 50).Value = message.QueueName;
            insertJob.Parameters.Add("@JobType", SqlDbType.NVarChar, 100).Value = message.JobType;
            insertJob.Parameters.Add("@Payload", SqlDbType.NVarChar, -1).Value = jobPayload;
            insertJob.Parameters.Add("@Priority", SqlDbType.TinyInt).Value = message.Priority;
            insertJob.Parameters.Add("@IdempotencyKey", SqlDbType.NVarChar, 200).Value = idempotencyKey;
            var jobId = Convert.ToInt64(await insertJob.ExecuteScalarAsync(ct));

            if (smsMessageId.HasValue)
            {
                await using var link = new SqlCommand(
                    "UPDATE dbo.SmsMessages SET JobId = @JobId WHERE SmsMessageId = @SmsMessageId;",
                    connection, transaction);
                link.Parameters.Add("@JobId", SqlDbType.BigInt).Value = jobId;
                link.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = smsMessageId.Value;
                await link.ExecuteNonQueryAsync(ct);
            }

            await transaction.CommitAsync(ct);
        }
        catch
        {
            try { await transaction.RollbackAsync(CancellationToken.None); } catch { }
            throw;
        }
    }

    private static bool AssignInvalidSourceId(out long value)
    {
        value = 0;
        return false;
    }

    private static async Task PublishManualSmsRetryAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        long tenantId,
        long tenantDatabaseId,
        OutboxMessage message,
        string eventId,
        CancellationToken ct)
    {
        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        if (!root.TryGetProperty("sourceSmsMessageId", out var sourceNode))
            throw new InvalidOperationException("Manual SMS retry payload requires a positive sourceSmsMessageId.");

        long sourceSmsMessageId;
        var validSourceId = sourceNode.ValueKind switch
        {
            JsonValueKind.String => long.TryParse(sourceNode.GetString(), NumberStyles.None,
                CultureInfo.InvariantCulture, out sourceSmsMessageId),
            JsonValueKind.Number => sourceNode.TryGetInt64(out sourceSmsMessageId),
            _ => AssignInvalidSourceId(out sourceSmsMessageId)
        };
        if (!validSourceId || sourceSmsMessageId <= 0)
            throw new InvalidOperationException("Manual SMS retry payload requires a positive Int64 sourceSmsMessageId.");

        var confirmAmbiguous = root.TryGetProperty("confirmAmbiguous", out var confirmNode) &&
            confirmNode.ValueKind == JsonValueKind.True;

        string mobile;
        string text;
        string? providerCode;
        byte submissionState;
        byte deliveryState;
        byte walletState;
        byte billingStatus;
        string? walletLastError;
        long sourceTenantDatabaseId;

        await using (var source = new SqlCommand("""
            SELECT Mobile, Message, ProviderCode, SubmissionState, DeliveryState,
                   WalletState, BillingStatus, WalletLastError, TenantDatabaseId
            FROM dbo.SmsMessages WITH (UPDLOCK, HOLDLOCK)
            WHERE SmsMessageId = @SmsMessageId AND TenantId = @TenantId;
            """, connection, transaction))
        {
            source.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = sourceSmsMessageId;
            source.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
            await using var reader = await source.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                throw new InvalidOperationException($"Source SMS {sourceSmsMessageId} was not found for tenant {tenantId}.");

            mobile = reader.GetString(0);
            text = reader.GetString(1);
            providerCode = reader.IsDBNull(2) ? null : reader.GetString(2);
            submissionState = reader.GetByte(3);
            deliveryState = reader.GetByte(4);
            walletState = reader.GetByte(5);
            billingStatus = reader.GetByte(6);
            walletLastError = reader.IsDBNull(7) ? null : reader.GetString(7);
            sourceTenantDatabaseId = reader.IsDBNull(8) ? 0 : reader.GetInt64(8);
        }

        if (sourceTenantDatabaseId != tenantDatabaseId)
            throw new InvalidOperationException("Source SMS belongs to a different tenant database.");

        var ambiguous = submissionState == 4;
        var providerRejected = submissionState == 3;
        var confirmedUndelivered = submissionState == 2 && deliveryState == 3;
        var insufficientBalance = submissionState == 0 && billingStatus == 3 && walletState == 0 &&
            walletLastError?.StartsWith("InsufficientBalance", StringComparison.OrdinalIgnoreCase) == true;
        if (ambiguous && !confirmAmbiguous)
            throw new InvalidOperationException("Ambiguous SMS retry requires explicit confirmation.");
        if ((!ambiguous && !providerRejected && !confirmedUndelivered && !insufficientBalance) ||
            (!insufficientBalance && walletState is not (2 or 3 or 5)))
            throw new InvalidOperationException("Source SMS is not eligible for manual retry or wallet finalization is incomplete.");

        var sourceDescription = ambiguous
            ? $"Operator confirmed manual retry for ambiguous source SMS {sourceSmsMessageId}; possible duplicate delivery was acknowledged."
            : insufficientBalance
                ? $"Operator requested manual retry for insufficient-balance source SMS {sourceSmsMessageId}."
                : $"Manual retry requested for source SMS {sourceSmsMessageId}.";
        await using (var sourceLog = new SqlCommand("""
            INSERT dbo.SmsLogs(SmsMessageId, ProviderCode, EventType, Description)
            VALUES(@SmsMessageId, @ProviderCode, N'ManualRetryQueued', @Description);
            """, connection, transaction))
        {
            sourceLog.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = sourceSmsMessageId;
            sourceLog.Parameters.Add("@ProviderCode", SqlDbType.NVarChar, 100).Value = (object?)providerCode ?? DBNull.Value;
            sourceLog.Parameters.Add("@Description", SqlDbType.NVarChar, 1000).Value = sourceDescription;
            await sourceLog.ExecuteNonQueryAsync(ct);
        }

        var newSmsIdempotencyKey = $"manual-retry:{sourceSmsMessageId}:{eventId}";
        long newSmsMessageId;
        await using (var insertSms = new SqlCommand("""
            INSERT dbo.SmsMessages
                (TenantId, TenantDatabaseId, Mobile, Message, ProviderCode, Status, IdempotencyKey)
            OUTPUT INSERTED.SmsMessageId
            VALUES
                (@TenantId, @TenantDatabaseId, @Mobile, @Message, @ProviderCode, 0, @IdempotencyKey);
            """, connection, transaction))
        {
            insertSms.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
            insertSms.Parameters.Add("@TenantDatabaseId", SqlDbType.BigInt).Value = tenantDatabaseId;
            insertSms.Parameters.Add("@Mobile", SqlDbType.NVarChar, 20).Value = mobile;
            insertSms.Parameters.Add("@Message", SqlDbType.NVarChar, 2000).Value = text;
            insertSms.Parameters.Add("@ProviderCode", SqlDbType.NVarChar, 50).Value = (object?)providerCode ?? DBNull.Value;
            insertSms.Parameters.Add("@IdempotencyKey", SqlDbType.NVarChar, 200).Value = newSmsIdempotencyKey;
            newSmsMessageId = Convert.ToInt64(await insertSms.ExecuteScalarAsync(ct));
        }

        var jobPayload = JsonSerializer.Serialize(new { smsMessageId = newSmsMessageId, tenantDatabaseId });
        long jobId;
        await using (var insertJob = new SqlCommand("""
            INSERT dbo.Jobs
                (TenantId, QueueName, JobType, Payload, Priority, ScheduledAt, IdempotencyKey)
            OUTPUT INSERTED.JobId
            VALUES
                (@TenantId, N'sms', N'SendSms', @Payload, 10, SYSUTCDATETIME(), @IdempotencyKey);
            """, connection, transaction))
        {
            insertJob.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
            insertJob.Parameters.Add("@Payload", SqlDbType.NVarChar, -1).Value = jobPayload;
            insertJob.Parameters.Add("@IdempotencyKey", SqlDbType.NVarChar, 200).Value = eventId;
            jobId = Convert.ToInt64(await insertJob.ExecuteScalarAsync(ct));
        }

        await using (var link = new SqlCommand(
            "UPDATE dbo.SmsMessages SET JobId = @JobId WHERE SmsMessageId = @SmsMessageId;",
            connection, transaction))
        {
            link.Parameters.Add("@JobId", SqlDbType.BigInt).Value = jobId;
            link.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = newSmsMessageId;
            await link.ExecuteNonQueryAsync(ct);
        }

        var description = ambiguous
            ? $"Manual retry of ambiguous source SMS {sourceSmsMessageId}; operator explicitly acknowledged possible duplicate delivery."
            : $"Manual retry created from source SMS {sourceSmsMessageId}.";
        await using var log = new SqlCommand("""
            INSERT dbo.SmsLogs(SmsMessageId, ProviderCode, EventType, Description)
            VALUES(@SmsMessageId, @ProviderCode, N'ManualRetryQueued', @Description);
            """, connection, transaction);
        log.Parameters.Add("@SmsMessageId", SqlDbType.BigInt).Value = newSmsMessageId;
        log.Parameters.Add("@ProviderCode", SqlDbType.NVarChar, 100).Value = (object?)providerCode ?? DBNull.Value;
        log.Parameters.Add("@Description", SqlDbType.NVarChar, 1000).Value = description;
        await log.ExecuteNonQueryAsync(ct);
    }
}
