import { NextResponse } from "next/server";
import { getPool, sql } from "@/lib/db";
import { hasValidApiKey } from "@/lib/auth";

export const runtime = "nodejs";
export const dynamic = "force-dynamic";

type Context = { params: Promise<{ smsMessageId: string }> };

export async function POST(request: Request, context: Context) {
  if (!hasValidApiKey(request)) return NextResponse.json({ error: "Unauthorized" }, { status: 401 });
  const { smsMessageId } = await context.params;
  if (!/^[1-9]\d{0,18}$/.test(smsMessageId)) {
    return NextResponse.json({ error: "Invalid SMS message id." }, { status: 400 });
  }

  const body = await request.json().catch(() => null) as
    | { decision?: unknown; evidence?: unknown; providerMessageId?: unknown }
    | null;
  const decision = body?.decision;
  const evidence = typeof body?.evidence === "string" ? body.evidence.trim() : "";
  const providerMessageId = typeof body?.providerMessageId === "string"
    ? body.providerMessageId.trim() : "";
  if (decision !== "ConfirmAccepted" && decision !== "ConfirmRejected") {
    return NextResponse.json({ error: "Decision must be ConfirmAccepted or ConfirmRejected." }, { status: 400 });
  }
  if (evidence.length < 10 || evidence.length > 1000) {
    return NextResponse.json({ error: "Evidence is required (10-1000 characters)." }, { status: 400 });
  }
  if (providerMessageId.length > 150) {
    return NextResponse.json({ error: "Provider message id is too long." }, { status: 400 });
  }
  if (decision === "ConfirmRejected" && providerMessageId) {
    return NextResponse.json({ error: "A rejected submission cannot have a provider message id." }, { status: 400 });
  }

  const pool = await getPool();
  const transaction = new sql.Transaction(pool);
  await transaction.begin(sql.ISOLATION_LEVEL.SERIALIZABLE);
  try {
    const current = await new sql.Request(transaction)
      .input("smsMessageId", sql.BigInt, smsMessageId)
      .query(`
        SELECT SmsMessageId, TenantId, SubmissionState, WalletState, WalletReservationId
        FROM dbo.SmsMessages WITH (UPDLOCK, HOLDLOCK)
        WHERE SmsMessageId = @smsMessageId;
      `);
    const row = current.recordset[0];
    if (!row) {
      await transaction.rollback();
      return NextResponse.json({ error: "SMS message not found." }, { status: 404 });
    }
    if (row.SubmissionState !== 4 || row.WalletState !== 4 || row.WalletReservationId == null) {
      await transaction.rollback();
      return NextResponse.json({ error: "SMS is not in the ambiguous review state." }, { status: 409 });
    }

    const accepted = decision === "ConfirmAccepted";
    await new sql.Request(transaction)
      .input("smsMessageId", sql.BigInt, smsMessageId)
      .input("providerMessageId", sql.NVarChar(150), providerMessageId || null)
      .input("accepted", sql.Bit, accepted)
      .input("evidence", sql.NVarChar(1000), evidence)
      .query(`
        UPDATE dbo.SmsMessages
        SET SubmissionState = CASE WHEN @accepted = 1 THEN 2 ELSE 3 END,
            Status = CASE WHEN @accepted = 1 THEN 1 ELSE Status END,
            ProviderMessageId = CASE WHEN @accepted = 1 THEN @providerMessageId ELSE NULL END,
            AcceptedAt = CASE WHEN @accepted = 1 THEN COALESCE(AcceptedAt, SYSUTCDATETIME()) ELSE AcceptedAt END,
            DeliveryState = CASE WHEN @accepted = 1 AND @providerMessageId IS NOT NULL THEN 1 ELSE 5 END,
            NextDeliveryCheckAt = CASE WHEN @accepted = 1 AND @providerMessageId IS NOT NULL
                THEN DATEADD(SECOND, 60, SYSUTCDATETIME()) ELSE NULL END,
            LastError = NULL
        WHERE SmsMessageId = @smsMessageId AND SubmissionState = 4 AND WalletState = 4;

        INSERT dbo.SmsLogs
            (SmsMessageId, ProviderCode, ProviderMessageId, EventType, Description)
        SELECT SmsMessageId, ProviderCode, @providerMessageId,
               CASE WHEN @accepted = 1 THEN N'ManualSubmissionConfirmedAccepted'
                    ELSE N'ManualSubmissionConfirmedRejected' END,
               @evidence
        FROM dbo.SmsMessages WHERE SmsMessageId = @smsMessageId;
      `);
    await transaction.commit();
    return NextResponse.json({
      smsMessageId,
      decision,
      walletFinalization: accepted ? "capture_pending_reconciliation" : "release_pending_reconciliation",
    }, { headers: { "Cache-Control": "no-store" } });
  } catch (error) {
    try { await transaction.rollback(); } catch { /* transaction already closed */ }
    console.error("POST SMS manual reconciliation failed", error);
    return NextResponse.json({ error: "Could not persist manual SMS reconciliation." }, { status: 503 });
  }
}
