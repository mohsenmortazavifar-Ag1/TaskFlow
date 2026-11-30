import { createHash, timingSafeEqual } from "node:crypto";

function fingerprint(value: string): string {
  return createHash("sha256").update(value, "utf8").digest("hex").slice(0, 12);
}

export function hasValidApiKey(req: Request): boolean {
  const expected = process.env.TASKFLOW_API_KEY?.trim();
  const supplied = req.headers.get("x-taskflow-api-key")?.trim();

  if (!expected || !supplied) {
    console.warn("[TaskFlow API auth] API key missing.", {
      expectedConfigured: Boolean(expected),
      supplied: Boolean(supplied),
    });
    return false;
  }

  const expectedBytes = Buffer.from(expected, "utf8");
  const suppliedBytes = Buffer.from(supplied, "utf8");
  const valid = expectedBytes.length === suppliedBytes.length
    && timingSafeEqual(expectedBytes, suppliedBytes);

  if (!valid) {
    console.warn("[TaskFlow API auth] API key mismatch.", {
      expectedLength: expectedBytes.length,
      suppliedLength: suppliedBytes.length,
      expectedFingerprint: fingerprint(expected),
      suppliedFingerprint: fingerprint(supplied),
    });
  }

  return valid;
}
