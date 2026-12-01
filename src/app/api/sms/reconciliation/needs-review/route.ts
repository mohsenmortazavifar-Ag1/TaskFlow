import { NextResponse } from "next/server";
import { hasValidApiKey } from "@/lib/auth";
import { getPool, sql } from "@/lib/db";

export const runtime = "nodejs";
export const dynamic = "force-dynamic";

export async function GET(request: Request) {
  if (!hasValidApiKey(request)) return NextResponse.json({ error: "Unauthorized" }, { status: 401 });
  const url = new URL(request.url);
  const page = Math.max(1, Number(url.searchParams.get("page") || "1") || 1);
  const pageSize = Math.min(100, Math.max(1, Number(url.searchParams.get("pageSize") || "50") || 50));
  try {
    const pool = await getPool();
    const result = await pool.request()
      .input("offset", sql.Int, (page - 1) * pageSize)
      .input("size", sql.Int, pageSize)
      .query(`
        SELECT SmsMessageId, TenantId, Mobile, Message, ProviderCode, ProviderMessageId,
               SubmissionState, SubmissionRetryCount, SubmissionRetryAfter,
               DeliveryState, WalletState, TenantChargeToman, WalletLastError,
               SubmissionStartedAt, CreatedAt
        FROM dbo.SmsMessages
        WHERE (SubmissionState = 4 AND SubmissionRetryCount >= 3)
           OR (WalletState = 4 AND (SubmissionState <> 4 OR SubmissionRetryCount >= 3))
           OR (WalletState = 1 AND SubmissionState = 2 AND DeliveryState IN (4,5))
        ORDER BY SubmissionStartedAt, SmsMessageId
        OFFSET @offset ROWS FETCH NEXT @size ROWS ONLY;
      `);
    return NextResponse.json({ data: result.recordset, page, pageSize }, {
      headers: { "Cache-Control": "no-store" },
    });
  } catch (error) {
    console.error("GET SMS needs-review queue failed", error);
    return NextResponse.json({ error: "Could not load ambiguous SMS delivery or submission states." }, { status: 503 });
  }
}
