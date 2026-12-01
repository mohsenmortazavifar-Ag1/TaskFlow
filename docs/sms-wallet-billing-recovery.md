# SMS Wallet Billing Recovery

## Insufficient balance

- A failed wallet reservation leaves the logical SMS in `SubmissionState=0`, `WalletState=0`, and `BillingStatus=3`.
- The SendSms handler schedules the next eligibility check five minutes later.
- `SmsInsufficientBalanceRetryService` polls the TaskFlow database every 30 seconds.
- It checks available paid + bonus credit in Repair_Master, then claims the message with SQL row locks.
- The service creates a new `SendSms` Job and updates the message's JobId in one SQL transaction. The payload retains the original `smsMessageId`; the Job idempotency key is `sms-wallet-retry:{SmsMessageId}:{RetryNumber}`.
- Requeue is capped at 10 attempts. A retry that still has insufficient credit is scheduled again. Provider-accepted, provider-rejected, or ambiguous submissions are not eligible for this low-balance retry flow.
- Apply `database/013_sms_billing_recovery_and_audit.sql` after migration 012 before deploying this Worker version.

## Ambiguous provider submissions

The approved operational policy captures the wallet reservation for every message with
`SubmissionState=4` without requiring a provider-console lookup. The SMS submission state
remains ambiguous (`Pending` in tenant history with an explicit "result unknown" event);
capturing the wallet reservation is a billing decision and must never be represented as
proof that the provider accepted or delivered the SMS. Automatic resend remains blocked.
A user-initiated retry, after explicit warning/confirmation, creates a new SMS attempt and
a separate wallet reservation.

These internal API endpoints require the TaskFlow API key:

- `GET /api/sms/reconciliation/needs-review?page=1&pageSize=50`
- `POST /api/sms/reconciliation/{smsMessageId}`

POST body example:

```json
{
  "decision": "ConfirmAccepted",
  "providerMessageId": "provider-request-id",
  "evidence": "ParsGreen support confirmed request ID ... in ticket ..."
}
```

Allowed decisions are `ConfirmAccepted` and `ConfirmRejected`. Evidence is mandatory. The endpoint accepts only a message whose submission and wallet states are both `NeedsReview` and whose reservation exists. It records an event in central `dbo.SmsLogs`; the existing wallet reconciliation service then captures or releases the held reservation. It never re-sends the message.

The current API is an internal operational endpoint; it is not exposed as an unauthenticated web page. An operator console should call it from a system-admin authenticated managerProject backend, not directly from a browser with a TaskFlow API key.

## Actual provider cost

ParsGreen's current SendSms and CheckDelivery integration does not provide a verified per-message charge in the response. Do not derive actual provider cost from tenant tariffs, message segments, or account credit balance.

After reconciling an official provider statement/invoice, an authorized internal process may call:

- `POST /api/sms/reconciliation/provider-costs`

Body:

```json
{
  "smsMessageId": "12345",
  "actualProviderCostToman": "180",
  "source": "ParsGreenStatement",
  "reference": "statement-2026-11-30-row-102"
}
```

The import is single-write per SMS, stores the evidence reference in append-only `dbo.SmsProviderCostImports`, and updates `ActualProviderCostToman`. A conflicting second import returns HTTP 409. The reference is audit metadata; it does not replace retaining the original provider statement in the organization's financial records.
