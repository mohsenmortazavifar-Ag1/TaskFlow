import { timingSafeEqual } from "node:crypto";

export function hasValidApiKey(req: Request): boolean {
  const expected = process.env.TASKFLOW_API_KEY?.trim();
  const supplied = req.headers.get("x-taskflow-api-key")?.trim();

  if (!expected || !supplied) return false;

  const expectedBytes = Buffer.from(expected, "utf8");
  const suppliedBytes = Buffer.from(supplied, "utf8");

  return expectedBytes.length === suppliedBytes.length
    && timingSafeEqual(expectedBytes, suppliedBytes);
}
