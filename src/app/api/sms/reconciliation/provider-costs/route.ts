import { NextResponse } from "next/server";
import { getPool, sql } from "@/lib/db";
import { hasValidApiKey } from "@/lib/auth";

export const runtime = "nodejs";
export const dynamic = "force-dynamic";

export async function POST(request: Request) {
  if (!hasValidApiKey(request)) return NextResponse.json({ error: "Unauthorized" }, { status: 401 });
  const body = await request.json().catch(() => null) as
    | { smsMessageId?: unknown; actualProviderCostToman?: unknown; source?: unknown; reference?: unknown }
    | null;
  const id = typeof body?.smsMessageId === "string" ? body.smsMessageId :
    typeof body?.smsMessageId === "number" && Number.isSafeInteger(body.smsMessageId) ? String(body.smsMessageId) : "";
  const amount = typeof body?.actualProviderCostToman === "string" ? body.actualProviderCostToman :
    typeof body?.actualProviderCostToman === "number" && Number.isSafeInteger(body.actualProviderCostToman)
      ? String(body.actualProviderCostToman) : "";
  const source = typeof body?.source === "string" ? body.source.trim() : "";
  const reference = typeof body?.reference === "string" ? body.reference.trim() : "";
  if (!/^[1-9]\d{0,18}$/.test(id) || !/^(0|[1-9]\d{0,14})$/.test(amount) ||
      !["ParsGreenStatement", "ParsGreenInvoice", "ProviderSettlement"].includes(source) ||
      reference.length < 3 || reference.length > 200) {
    return NextResponse.json({ error: "A valid SMS id, non-negative amount, provider source and statement reference are required." }, { status: 400 });
  }

  const pool = await getPool();
  const transaction = new sql.Transaction(pool);
  await transaction.begin(sql.ISOLATION_LEVEL.SERIALIZABLE);
  try {
    const existing = await new sql.Request(transaction)
      .input("smsMessageId", sql.BigInt, id)
      .query("SELECT ActualProviderCostToman, ActualProviderCostSource, ActualProviderCostReference FROM dbo.SmsMessages WITH (UPDLOCK, HOLDLOCK) WHERE SmsMessageId=@smsMessageId;");
    const row = existing.recordset[0];
    if (!row) {
      await transaction.rollback();
      return NextResponse.json({ error: "SMS message not found." }, { status: 404 });
    }
    if (row.ActualProviderCostToman !== null && row.ActualProviderCostToman !== undefined) {
      const same = String(row.ActualProviderCostToman) === amount &&
        row.ActualProviderCostSource === source && row.ActualProviderCostReference === reference;
      await transaction.rollback();
      return same
        ? NextResponse.json({ smsMessageId: id, duplicate: true })
        : NextResponse.json({ error: "A different provider cost has already been recorded; use a reviewed adjustment process." }, { status: 409 });
    }

    await new sql.Request(transaction)
      .input("smsMessageId", sql.BigInt, id)
      .input("amount", sql.BigInt, amount)
      .input("source", sql.NVarChar(50), source)
      .input("reference", sql.NVarChar(200), reference)
      .query(`
        UPDATE dbo.SmsMessages
        SET ActualProviderCostToman=@amount,
            ActualProviderCostSource=@source,
            ActualProviderCostReference=@reference,
            ActualProviderCostRecordedAt=SYSUTCDATETIME()
        WHERE SmsMessageId=@smsMessageId AND ActualProviderCostToman IS NULL;

        INSERT dbo.SmsLogs(SmsMessageId, ProviderCode, EventType, Description)
        SELECT SmsMessageId, ProviderCode, N'ActualProviderCostImported',
               CONCAT(N'Actual provider cost imported from ', @source, N'; reference: ', @reference,
                      N'; amount (Toman): ', CONVERT(NVARCHAR(30), @amount))
        FROM dbo.SmsMessages WHERE SmsMessageId=@smsMessageId;
      `);
    await transaction.commit();
    return NextResponse.json({ smsMessageId: id, actualProviderCostToman: amount, source, reference });
  } catch (error) {
    try { await transaction.rollback(); } catch { /* transaction already closed */ }
    console.error("POST SMS provider cost import failed", error);
    return NextResponse.json({ error: "Could not import provider cost." }, { status: 503 });
  }
}
