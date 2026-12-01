import { NextResponse } from "next/server";
import { z } from "zod";
import { hasValidApiKey } from "@/lib/auth";
import { getPool, sql } from "@/lib/db";

export const runtime = "nodejs";
export const dynamic = "force-dynamic";

const requestSchema = z.object({
  sourceSmsMessageId: z.number().int().positive(),
  requestKey: z.string().min(8).max(120),
  confirmAmbiguous: z.boolean().default(false),
});

type SourceMessage = {
  SmsMessageId: number;
  TenantId: number;
  TenantDatabaseId: number | null;
  Mobile: string;
  Message: string;
  ProviderCode: string | null;
  SubmissionState: number;
  DeliveryState: number;
  WalletState: number;
};

export async function POST(request: Request) {
  if (!hasValidApiKey(request)) {
    return NextResponse.json({ error: "Unauthorized" }, { status: 401 });
  }

  const parsed = requestSchema.safeParse(await request.json().catch(() => null));
  if (!parsed.success) {
    return NextResponse.json(
      { error: "ورودی نامعتبر است.", details: parsed.error.flatten() },
      { status: 400 },
    );
  }

  const { sourceSmsMessageId, requestKey, confirmAmbiguous } = parsed.data;

  try {
    const pool = await getPool();
    const transaction = new sql.Transaction(pool);
    await transaction.begin(sql.ISOLATION_LEVEL.SERIALIZABLE);

    try {
      const sourceResult = await new sql.Request(transaction)
        .input("SmsMessageId", sql.BigInt, sourceSmsMessageId)
        .query<SourceMessage>(`
          SELECT SmsMessageId, TenantId, TenantDatabaseId, Mobile, Message,
                 ProviderCode, SubmissionState, DeliveryState, WalletState
          FROM dbo.SmsMessages WITH (UPDLOCK, HOLDLOCK)
          WHERE SmsMessageId = @SmsMessageId;
        `);

      const source = sourceResult.recordset[0];
      if (!source) {
        await transaction.rollback();
        return NextResponse.json({ error: "پیامک مبدا پیدا نشد." }, { status: 404 });
      }

      if (source.TenantDatabaseId === null) {
        await transaction.rollback();
        return NextResponse.json(
          { error: "شناسه دیتابیس مالک پیامک مشخص نیست؛ امکان ایجاد پیامک جدید وجود ندارد." },
          { status: 409 },
        );
      }

      const isAmbiguous = source.SubmissionState === 4;
      const isProviderRejected = source.SubmissionState === 3;
      const isConfirmedUndelivered = source.SubmissionState === 2 && source.DeliveryState === 3;
      const walletFinalized = [2, 3, 5].includes(source.WalletState);

      if (isAmbiguous && !confirmAmbiguous) {
        await transaction.rollback();
        return NextResponse.json(
          { error: "نتیجه ارسال پیامک نامشخص است. برای ایجاد پیامک جدید، تأیید صریح ریسک ارسال تکراری الزامی است." },
          { status: 409 },
        );
      }

      if ((!isAmbiguous && !isProviderRejected && !isConfirmedUndelivered) || !walletFinalized) {
        await transaction.rollback();
        return NextResponse.json(
          { error: "این پیامک در وضعیت قابل تکرار دستی نیست یا وضعیت مالی آن هنوز نهایی نشده است." },
          { status: 409 },
        );
      }

      const idempotencyKey = `manual-retry:${sourceSmsMessageId}:${requestKey}`;
      const existing = await new sql.Request(transaction)
        .input("TenantId", sql.BigInt, source.TenantId)
        .input("IdempotencyKey", sql.NVarChar(200), idempotencyKey)
        .query<{ SmsMessageId: number; JobId: number | null }>(`
          SELECT SmsMessageId, JobId
          FROM dbo.SmsMessages
          WHERE TenantId = @TenantId AND IdempotencyKey = @IdempotencyKey;
        `);

      if (existing.recordset[0]) {
        await transaction.commit();
        return NextResponse.json({ data: existing.recordset[0], reused: true }, { status: 200 });
      }

      const insertedMessage = await new sql.Request(transaction)
        .input("TenantId", sql.BigInt, source.TenantId)
        .input("TenantDatabaseId", sql.BigInt, source.TenantDatabaseId)
        .input("Mobile", sql.NVarChar(20), source.Mobile)
        .input("Message", sql.NVarChar(2000), source.Message)
        .input("ProviderCode", sql.NVarChar(50), source.ProviderCode)
        .input("IdempotencyKey", sql.NVarChar(200), idempotencyKey)
        .query<{ SmsMessageId: number }>(`
          INSERT dbo.SmsMessages
            (TenantId, TenantDatabaseId, Mobile, Message, ProviderCode, IdempotencyKey)
          OUTPUT INSERTED.SmsMessageId
          VALUES
            (@TenantId, @TenantDatabaseId, @Mobile, @Message, @ProviderCode, @IdempotencyKey);
        `);

      const newSmsMessageId = insertedMessage.recordset[0]?.SmsMessageId;
      if (!newSmsMessageId) throw new Error("New SMS message ID was not returned.");

      const jobResult = await new sql.Request(transaction)
        .input("TenantId", sql.BigInt, source.TenantId)
        .input("SmsMessageId", sql.BigInt, newSmsMessageId)
        .input("IdempotencyKey", sql.NVarChar(200), `send-sms-manual-retry:${newSmsMessageId}`)
        .query<{ JobId: number }>(`
          INSERT dbo.Jobs
            (TenantId, QueueName, JobType, Payload, Priority, Status,
             ScheduledAt, NextAttemptAt, IdempotencyKey, CreatedAt)
          OUTPUT INSERTED.JobId
          VALUES
            (@TenantId, N'sms', N'SendSms',
             CONCAT(N'{"smsMessageId":', CONVERT(NVARCHAR(20), @SmsMessageId), N'}'),
             10, 0, SYSUTCDATETIME(), SYSUTCDATETIME(),
             @IdempotencyKey, SYSUTCDATETIME());
        `);

      const newJobId = jobResult.recordset[0]?.JobId;
      if (!newJobId) throw new Error("New SMS Job ID was not returned.");

      await new sql.Request(transaction)
        .input("SmsMessageId", sql.BigInt, newSmsMessageId)
        .input("JobId", sql.BigInt, newJobId)
        .query(`
          UPDATE dbo.SmsMessages
          SET JobId = @JobId
          WHERE SmsMessageId = @SmsMessageId;
        `);

      const eventDescription = isAmbiguous
        ? `Manual retry explicitly confirmed for ambiguous source SMS ${sourceSmsMessageId}; a new logical SMS was created. Possible duplicate delivery was acknowledged.`
        : `Manual retry created as a new logical SMS from source SMS ${sourceSmsMessageId}.`;

      await new sql.Request(transaction)
        .input("SmsMessageId", sql.BigInt, newSmsMessageId)
        .input("ProviderCode", sql.NVarChar(50), source.ProviderCode)
        .input("Description", sql.NVarChar(1000), eventDescription)
        .query(`
          INSERT dbo.SmsLogs(SmsMessageId, ProviderCode, EventType, Description)
          VALUES(@SmsMessageId, @ProviderCode, N'ManualRetryQueued', @Description);
        `);

      await transaction.commit();
      return NextResponse.json({
        data: { sourceSmsMessageId, smsMessageId: newSmsMessageId, jobId: newJobId },
        reused: false,
      }, { status: 201 });
    } catch (error) {
      await transaction.rollback().catch(() => undefined);
      throw error;
    }
  } catch (error) {
    console.error("POST /api/sms/manual-retry failed", error);
    return NextResponse.json({ error: "ثبت درخواست ارسال مجدد پیامک انجام نشد." }, { status: 500 });
  }
}
