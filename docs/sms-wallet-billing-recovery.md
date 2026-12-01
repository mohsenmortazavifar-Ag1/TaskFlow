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

- An unknown submission with no `ProviderMessageId` is retried automatically up to **three additional times**. The delays are 2 minutes, 10 minutes, and 30 minutes after each ambiguous result.
- The retry service claims each due message under SQL row locks and creates its next `SendSms` job in the same transaction that increments `SubmissionRetryCount`; two Worker instances cannot enqueue the same retry.
- The wallet reservation remains held during all retries. It is captured only after provider acceptance is persisted, and released only after a definitive provider rejection.
- After the third additional attempt is also ambiguous, no further retry is queued. The message appears in the manager-review queue and its wallet reservation remains held pending a manual decision.
- This policy intentionally accepts the risk of duplicate SMS because ParsGreen does not provide a documented idempotency guarantee.
- Apply `database/014_sms_ambiguous_submission_retries.sql` after migration 013 before deploying this Worker version.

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

## Tenant-requested manual resend

- After three additional ambiguous submission retries are exhausted, the tenant SMS history projection marks the logical SMS as failed and sets `TaskFlowRetryEligible=1` only while its original wallet reservation is still held.
- Definitive provider rejection becomes manually retryable after the reservation has been released. Insufficient-credit messages become manually retryable only after the configured ten automatic balance retries are exhausted.
- The authenticated `POST /api/sms/retry` endpoint validates the tenant/message pair, locks the message row, creates one new `SendSms` job, resets the automatic retry counters, and writes a `ManualRetryQueued` audit event in one SQL transaction.
- For an ambiguous result, the existing reservation is reused. For a definitive rejection or insufficient balance, the Worker creates a fresh reservation when it handles the queued job; if funds are no longer available, the send is stopped by the normal wallet reservation check.
- Manual retry eligibility and the estimated charge are synchronized to each tenant's `notification.SmsLogs` row. Apply tenant migration `011_sms_manual_retry_metadata.sql` (and managerProject provisioning migration V31) before deploying this Worker version.
- Repair calls the TaskFlow API using `TASKFLOW_API_URL` and `TASKFLOW_API_KEY`; the TaskFlow API key must be shared only through server-side environment configuration. Repair rechecks the wallet balance before accepting a manual resend when no reservation is held.

## Successful SMS submission

- A send is successful only when the ParsGreen SendSms response has both `R_Success=true` and `SuccessCount=1`.
- On that response, TaskFlow persists `SubmissionState=2`, records the optional provider request ID when present, and captures the SMS wallet reservation.
- `ProviderMessageId` is optional for success. It is not used to determine whether the send succeeded.
- `CheckDeliveryAsync`, the delivery polling service, and CheckDelivery configuration are removed. A successful provider submission is displayed to the tenant as `Sent`; the application does not claim that the message reached the recipient's handset.
- Apply `database/015_sms_submission_success_status.sql` after migration 014. It also emits synchronization events so existing accepted SMS rows in tenant history are changed to `Sent`.

## Actual provider cost

ParsGreen's SendSms integration does not provide a verified per-message charge in the response. Do not derive actual provider cost from tenant tariffs, message segments, or account credit balance.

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
