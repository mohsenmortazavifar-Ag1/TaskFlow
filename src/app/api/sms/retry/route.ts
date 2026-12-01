import { randomUUID } from "node:crypto";
import { NextResponse } from "next/server";
import { z } from "zod";
import { hasValidApiKey } from "@/lib/auth";
import { getPool, sql } from "@/lib/db";

export const runtime = "nodejs";
export const dynamic = "force-dynamic";

const schema = z.object({
  tenantId: z.number().int().positive(),
  smsMessageId: z.number().int().positive(),
});

export async function POST(request: Request) {
  if (!hasValidApiKey(request)) {
    return NextResponse.json({ error: "Unauthorized" }, { status: 401 });
  }

  const parsed = schema.safeParse(await request.json().catch(() => null));
  if (!parsed.success) {
    return NextResponse.json({ error: "درخواست ارسال مجدد معتبر نیست." }, { status: 400 });
  }

  const { tenantId, smsMessageId } = parsed.data;
  const pool = await getPool();
  const transaction = new sql.Transaction(pool);

  try {
    await transaction.begin(sql.ISOLATION_LEVEL.SERIALIZABLE);

    const read = await new sql.Request(transaction)
      .input("TenantId", sql.BigInt, tenantId)
      .input("SmsMessageId", sql.BigInt, smsMessageId)
      .query(`
        SELECT m.SmsMessageId, m.TenantId, m.TenantDatabaseId, m.SubmissionState,
               m.SubmissionRetryCount, m.ProviderMessageId, m.AcceptedAt,
               m.WalletState, m.WalletReservationId, m.BillingStatus, m.BillingRetryCount,
               m.WalletLastError, m.TenantChargeToman, j.Status AS JobStatus
        FROM dbo.SmsMessages m WITH (UPDLOCK, HOLDLOCK)
        LEFT JOIN dbo.Jobs j ON j.JobId = m.JobId
        WHERE m.SmsMessageId = @SmsMessageId AND m.TenantId = @TenantId;
      `);

    const sms = read.recordset[0];
    if (!sms) {
      await transaction.rollback();
      return NextResponse.json({ error: "پیامک موردنظر پیدا نشد." }, { status: 404 });
    }

    const noProviderAcceptance = !sms.ProviderMessageId && !sms.AcceptedAt;
    const ambiguousExhausted =
      sms.SubmissionState === 4 &&
      sms.SubmissionRetryCount >= 3 &&
      sms.WalletState === 1 &&
      Boolean(sms.WalletReservationId) &&
      noProviderAcceptance;
    const providerRejected =
      sms.SubmissionState === 3 &&
      sms.WalletState === 3 &&
      noProviderAcceptance;
    const insufficientCreditExhausted =
      sms.SubmissionState === 0 &&
      sms.BillingStatus === 3 &&
      sms.BillingRetryCount >= 10 &&
      sms.WalletState === 0 &&
      sms.WalletLastError === "InsufficientBalance" &&
      noProviderAcceptance;
    const genericJobExhausted =
      sms.SubmissionState === 0 &&
      sms.JobStatus === 4 &&
      [0, 1, 3, 5].includes(sms.WalletState) &&
      (sms.WalletState !== 1 || Boolean(sms.WalletReservationId)) &&
      noProviderAcceptance;

    if (!ambiguousExhausted && !providerRejected && !insufficientCreditExhausted && !genericJobExhausted) {
      await transaction.rollback();
      return NextResponse.json({
        error: "این پیامک در وضعیت قابل ارسال مجدد نیست یا هنوز تلاش‌های خودکار آن تمام نشده است.",
      }, { status: 409 });
    }

    if (!sms.TenantDatabaseId) {
      await transaction.rollback();
      return NextResponse.json({ error: "پایگاه داده کسب‌وکار برای این پیامک مشخص نیست." }, { status: 409 });
    }

    const idempotencyKey = `sms-manual-retry:${smsMessageId}:${randomUUID()}`;
    const payload = JSON.stringify({ smsMessageId });

    const inserted = await new sql.Request(transaction)
      .input("TenantId", sql.BigInt, tenantId)
      .input("Payload", sql.NVarChar(sql.MAX), payload)
      .input("IdempotencyKey", sql.NVarChar(200), idempotencyKey)
      .query(`
        INSERT dbo.Jobs
          (TenantId, QueueName, JobType, Payload, Priority, Status,
           ScheduledAt, NextAttemptAt, IdempotencyKey, CreatedAt)
        OUTPUT INSERTED.JobId
        VALUES
          (@TenantId, N'sms', N'SendSms', @Payload, 10, 0,
           SYSUTCDATETIME(), SYSUTCDATETIME(), @IdempotencyKey, SYSUTCDATETIME());
      `);

    const jobId = Number(inserted.recordset[0].JobId);

    await new sql.Request(transaction)
      .input("TenantId", sql.BigInt, tenantId)
      .input("SmsMessageId", sql.BigInt, smsMessageId)
      .input("JobId", sql.BigInt, jobId)
      .query(`
        UPDATE dbo.SmsMessages
        SET JobId = @JobId,
            SubmissionState = 0,
            SubmissionStartedAt = NULL,
            SubmissionRetryCount = 0,
            SubmissionRetryAfter = NULL,
            DeliveryState = 0,
            NextDeliveryCheckAt = NULL,
            LastError = NULL,
            BillingStatus = CASE WHEN BillingStatus = 3 THEN 1 ELSE BillingStatus END,
            BillingRetryCount = CASE WHEN BillingStatus = 3 THEN 0 ELSE BillingRetryCount END,
            BillingRetryAfter = NULL,
            WalletLastError = NULL,
            WalletNextRetryAt = NULL
        WHERE SmsMessageId = @SmsMessageId
          AND TenantId = @TenantId;
      `);

    await new sql.Request(transaction)
      .input("TenantId", sql.BigInt, tenantId)
      .input("SmsMessageId", sql.BigInt, smsMessageId)
      .input("JobId", sql.BigInt, jobId)
      .query(`
        INSERT dbo.SmsLogs(SmsMessageId, ProviderCode, EventType, Description)
        SELECT SmsMessageId, ProviderCode, N'ManualRetryQueued',
               CONCAT(N'Tenant user requested manual resend. New JobId=', @JobId, N'.')
        FROM dbo.SmsMessages
        WHERE SmsMessageId = @SmsMessageId AND TenantId = @TenantId;
      `);

    await transaction.commit();
    return NextResponse.json({
      success: true,
      jobId,
      message: "درخواست ارسال مجدد در صف قرار گرفت.",
    }, { status: 202, headers: { "Cache-Control": "no-store" } });
  } catch (error) {
    try { await transaction.rollback(); } catch { /* transaction may already be closed */ }
    console.error("POST SMS manual retry failed", error);
    return NextResponse.json({ error: "ثبت درخواست ارسال مجدد با خطا مواجه شد." }, { status: 500 });
  }
}
