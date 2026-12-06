import { NextResponse } from "next/server";
import { z } from "zod";
import { hasValidApiKey } from "@/lib/auth";
import { getPool, sql } from "@/lib/db";

export const runtime = "nodejs";
export const dynamic = "force-dynamic";

const schema = z.object({
  tenantId: z.string().regex(/^[1-9]\\d{0,18}$/),
  senderNumber: z.string().trim().min(1).max(30),
}).strict();

export async function POST(request: Request) {
  if (!hasValidApiKey(request)) {
    return NextResponse.json({ error: "Unauthorized" }, { status: 401 });
  }

  const parsed = schema.safeParse(await request.json().catch(() => null));
  if (!parsed.success) {
    return NextResponse.json(
      { error: "tenantId or senderNumber is invalid.", details: parsed.error.flatten() },
      { status: 400 },
    );
  }

  const { tenantId, senderNumber } = parsed.data;

  try {
    const pool = await getPool();
    const transaction = new sql.Transaction(pool);
    await transaction.begin(sql.ISOLATION_LEVEL.SERIALIZABLE);

    try {
      const existing = await new sql.Request(transaction)
        .input("TenantId", sql.BigInt, tenantId)
        .query(`
          SELECT TenantId, IsEnabled, ProviderCode, SenderNumber, MaxPerMinute, DailyLimit
          FROM dbo.TenantSmsSettings WITH (UPDLOCK, HOLDLOCK)
          WHERE TenantId = @TenantId;
        `);

      if (existing.recordset.length > 0) {
        await transaction.commit();
        const row = existing.recordset[0];
        return NextResponse.json({
          created: false,
          settings: {
            tenantId: String(row.TenantId),
            isEnabled: Boolean(row.IsEnabled),
            providerCode: String(row.ProviderCode),
            senderNumber: row.SenderNumber == null ? null : String(row.SenderNumber),
          },
        }, { status: 200, headers: { "Cache-Control": "no-store" } });
      }

      const inserted = await new sql.Request(transaction)
        .input("TenantId", sql.BigInt, tenantId)
        .input("SenderNumber", sql.NVarChar(30), senderNumber)
        .query(`
          INSERT INTO dbo.TenantSmsSettings
            (TenantId, IsEnabled, ProviderCode, SenderNumber, UpdatedAt)
          OUTPUT INSERTED.TenantId, INSERTED.IsEnabled, INSERTED.ProviderCode,
                 INSERTED.SenderNumber
          VALUES
            (@TenantId, 1, N'ParsGreen', @SenderNumber, SYSUTCDATETIME());
        `);

      await transaction.commit();
      const row = inserted.recordset[0];
      return NextResponse.json({
        created: true,
        settings: {
          tenantId: String(row.TenantId),
          isEnabled: Boolean(row.IsEnabled),
          providerCode: String(row.ProviderCode),
          senderNumber: row.SenderNumber == null ? null : String(row.SenderNumber),
        },
      }, { status: 201, headers: { "Cache-Control": "no-store" } });
    } catch (error) {
      await transaction.rollback().catch(() => undefined);
      throw error;
    }
  } catch (error) {
    console.error("[TenantSmsSettings] Provisioning failed.", {
      tenantId,
      error: error instanceof Error ? error.message : String(error),
    });
    return NextResponse.json(
      { error: "Could not provision SMS settings for this tenant." },
      { status: 503 },
    );
  }
}
