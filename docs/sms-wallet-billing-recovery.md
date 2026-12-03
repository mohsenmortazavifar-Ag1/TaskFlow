# SMS Wallet Billing Recovery

## Insufficient balance

- A failed wallet reservation leaves the logical SMS in `SubmissionState=0`, `WalletState=0`, and `BillingStatus=3`.
- The SendSms handler schedules the next eligibility check five minutes later.
- `SmsInsufficientBalanceRetryService` polls the TaskFlow database every 30 seconds.
- It checks available paid + bonus credit in Repair_Master, then claims the message with SQL row locks.
- The service creates a new `SendSms` Job and updates the message's JobId in one SQL transaction. The payload retains the original `smsMessageId`; the Job idempotency key is `sms-wallet-retry:{SmsMessageId}:{RetryNumber}`.
- Requeue is capped at 10 attempts. A retry that still has insufficient credit is scheduled again. Provider-accepted, provider-rejected, or ambiguous submissions are not eligible for this low-balance retry flow.
- Apply `database/013_sms_billing_recovery_and_audit.sql` after migration 012 before deploying this Worker version.
- Before deploying the Worker version that passes the optional wallet transaction description, execute managerProject's `database/master-migrations/20261201_sms_wallet_ambiguous_capture.sql` against Repair_Master.

## Ambiguous provider submissions

- Every message with `SubmissionState=4` is automatically captured by
  `SmsWalletReconciliationService` under the approved billing policy. No provider-console
  lookup or manual acceptance decision is required.
- Capture finalizes the existing reservation in Repair_Master and records
  `WalletCapturedAmbiguous` in central and tenant SMS history.
- The tenant SMS status remains `Pending` and the UI labels it
  "نتیجه ارسال نامشخص". Wallet capture is a billing decision only; it is not evidence
  that the provider accepted or delivered the SMS.
- The original `SubmissionState=4` is never reset and is never automatically resent.
  A user-initiated retry requires explicit confirmation and creates a new SMS message,
  Job, and independent wallet reservation.
- If the wallet capture fails, the reservation remains `WalletState=4` and the Worker
  retries reconciliation after five minutes. Idempotency in the master wallet procedure
  makes recovery safe if the capture succeeded but the TaskFlow state update was interrupted.

The `GET /api/sms/reconciliation/needs-review` endpoint remains an internal diagnostic
view for reservations that have not yet been reconciled. It is not a provider lookup
or a prerequisite for the normal billing flow.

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
