using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using TaskFlow.Worker.Configuration;
using TaskFlow.Worker.Services;

namespace TaskFlow.Worker.Data;

public sealed record SmsWalletReservationResult(
    bool Success,
    Guid ReservationId,
    long? WalletTransactionId,
    string? ErrorCode);

public sealed class SmsWalletRepository(IOptions<TenantRegistryOptions> options)
{
    private string ConnectionString =>
        !string.IsNullOrWhiteSpace(options.Value.ConnectionString)
            ? options.Value.ConnectionString
            : throw new InvalidOperationException("TenantRegistry:ConnectionString is required for SMS wallet access.");

    public async Task<long> GetAvailableBalanceAsync(long tenantId, CancellationToken ct)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("""
            SELECT CASE WHEN IsEnabled = 1
                THEN (PaidBalanceToman - PaidReservedToman) + (BonusBalanceToman - BonusReservedToman)
                ELSE 0 END
            FROM dbo.SmsWallets
            WHERE TenantId = @TenantId;
            """, connection);
        command.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
        var value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull ? 0 : Convert.ToInt64(value);
    }

    public async Task<SmsPricingProfile> GetActivePricingProfileAsync(CancellationToken ct)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("""
            SELECT TOP (1) Version,
                   Gsm7SingleSegmentLimit, Gsm7MultiSegmentLimit,
                   Ucs2SingleSegmentLimit, Ucs2MultiSegmentLimit,
                   Gsm7ExtensionCharacters
            FROM dbo.SmsPricingProfiles
            WHERE IsActive = 1;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("No active SMS pricing profile is configured in Repair_Master.");
        return new SmsPricingProfile(
            reader.GetString(0), reader.GetInt16(1), reader.GetInt16(2),
            reader.GetInt16(3), reader.GetInt16(4), reader.GetString(5));
    }

    public async Task<(SmsPricingProfile Profile, string PricingVersion, long PricePerSegmentToman)>
        GetPricingAsync(long tenantId, string encoding, string profileVersion, CancellationToken ct)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("""
            SELECT TOP (1)
                p.Version AS ProfileVersion,
                p.Gsm7SingleSegmentLimit, p.Gsm7MultiSegmentLimit,
                p.Ucs2SingleSegmentLimit, p.Ucs2MultiSegmentLimit,
                p.Gsm7ExtensionCharacters,
                COALESCE(tp.PricePerSegmentToman, bp.PricePerSegmentToman) AS PricePerSegmentToman,
                COALESCE(tp.Version, bp.Version) AS PricingVersion
            FROM dbo.SmsPricingProfiles p
            OUTER APPLY
            (
                SELECT TOP (1) t.PricePerSegmentToman, t.Version
                FROM dbo.SmsTenantTariffs t
                WHERE t.TenantId = @TenantId AND t.Encoding = @Encoding
                  AND t.ValidFrom <= SYSUTCDATETIME()
                  AND (t.ValidTo IS NULL OR t.ValidTo > SYSUTCDATETIME())
                ORDER BY t.ValidFrom DESC, t.SmsTenantTariffId DESC
            ) tp
            OUTER APPLY
            (
                SELECT TOP (1) b.PricePerSegmentToman, b.Version
                FROM dbo.SmsBaseTariffs b
                WHERE b.Encoding = @Encoding
                  AND b.ValidFrom <= SYSUTCDATETIME()
                  AND (b.ValidTo IS NULL OR b.ValidTo > SYSUTCDATETIME())
                ORDER BY b.ValidFrom DESC, b.SmsBaseTariffId DESC
            ) bp
            WHERE p.Version = @ProfileVersion;
            """, connection);
        command.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
        command.Parameters.Add("@Encoding", SqlDbType.NVarChar, 10).Value = encoding;
        command.Parameters.Add("@ProfileVersion", SqlDbType.NVarChar, 50).Value = profileVersion;

        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("No active SMS pricing profile is configured in Repair_Master.");
        if (reader.IsDBNull(6) || reader.IsDBNull(7))
            throw new InvalidOperationException($"No active {encoding} SMS tariff is configured for tenant {tenantId}.");

        var profile = new SmsPricingProfile(
            reader.GetString(0),
            reader.GetInt16(1),
            reader.GetInt16(2),
            reader.GetInt16(3),
            reader.GetInt16(4),
            reader.GetString(5));
        return (profile, reader.GetString(7), reader.GetInt64(6));
    }

    public async Task<SmsWalletReservationResult> ReserveAsync(
        long tenantId, long smsMessageId, Guid reservationId, long amountToman, CancellationToken ct)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("dbo.usp_SmsWallet_Reserve", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = 30
        };
        command.Parameters.Add("@TenantId", SqlDbType.BigInt).Value = tenantId;
        command.Parameters.Add("@TaskFlowSmsMessageId", SqlDbType.BigInt).Value = smsMessageId;
        command.Parameters.Add("@ReservationId", SqlDbType.UniqueIdentifier).Value = reservationId;
        command.Parameters.Add("@AmountToman", SqlDbType.BigInt).Value = amountToman;
        command.Parameters.Add("@IdempotencyKey", SqlDbType.NVarChar, 200).Value =
            $"sms-reserve:{reservationId:N}";
        command.Parameters.Add("@CreatedByUserId", SqlDbType.BigInt).Value = DBNull.Value;

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("SMS wallet reservation procedure returned no result.");
        return new SmsWalletReservationResult(
            reader.GetBoolean(0),
            reservationId,
            reader.IsDBNull(1) ? null : reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    public async Task<long> FinalizeAsync(Guid reservationId, bool capture, CancellationToken ct, string? description = null)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("dbo.usp_SmsWallet_FinalizeReservation", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = 30
        };
        var action = capture ? "Capture" : "Release";
        command.Parameters.Add("@ReservationId", SqlDbType.UniqueIdentifier).Value = reservationId;
        command.Parameters.Add("@Action", SqlDbType.NVarChar, 10).Value = action;
        command.Parameters.Add("@IdempotencyKey", SqlDbType.NVarChar, 200).Value =
            $"sms-{action.ToLowerInvariant()}:{reservationId:N}";
        command.Parameters.Add("@Description", SqlDbType.NVarChar, 500).Value =
            (object?)description ?? DBNull.Value;

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || !reader.GetBoolean(0) || reader.IsDBNull(1))
            throw new InvalidOperationException($"SMS wallet {action.ToLowerInvariant()} did not complete.");
        return reader.GetInt64(1);
    }
}
