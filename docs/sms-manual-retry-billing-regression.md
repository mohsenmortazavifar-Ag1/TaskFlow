# SMS ambiguous submission and manual retry regression checks

Target branch: `feature/sms-manual-retry-billing`

These checks are read-only unless explicitly stated. They describe the expected behavior of the current Worker implementation and must be run against a non-production test tenant before deployment.

## Approved state policy

- `SubmissionState=4` means the provider outcome is unknown. It is not proof of acceptance or delivery.
- If the message has an active wallet reservation, `SmsWalletReconciliationService` captures that reservation under the approved billing policy.
- Capture is idempotent by the reservation/action idempotency key. A restart between the MasterRepair capture and the TaskFlow state update must not debit the wallet twice.
- The original SMS remains `SubmissionState=4`; its `ProviderMessageId` and `AcceptedAt` remain null when ParsGreen did not confirm acceptance.
- A `SendSms` job for a message whose submission state is not 0 is a hard no-send. Do not reset the original ambiguous message to Pending.
- A manual retry, if offered by the product, creates a new logical `SmsMessage`, a new `SendSms` Job, and a new wallet reservation. It must not reuse the original SMS message ID or reservation.
- Tenant history may retain the legacy `Status=Pending` storage value for compatibility, but `EventType=WalletCapturedAmbiguous` must be rendered as «نتیجه ارسال نامشخص», not «در انتظار ارسال». `SentAt` and `ProviderMessageId` stay null.

## Explicit manual retry API

Internal caller (for example, the authenticated Repair server) may call `POST /api/sms/manual-retry` with the TaskFlow API key. The endpoint does not reset or reuse the original SMS row.

Request:

```json
{
  "sourceSmsMessageId": 87,
  "requestKey": "repair-action-unique-guid",
  "confirmAmbiguous": true
}
```

- `requestKey` must be unique for one explicit user action and must be reused if that HTTP request is retried.
- For `SubmissionState=4`, `confirmAmbiguous=true` is mandatory because the original may still be delivered.
- Provider-rejected messages and provider-confirmed undelivered messages can be retried without the ambiguity acknowledgement.
- The source wallet must be finalized (`WalletState IN (2,3,5)`) and its TenantDatabaseId must exist.
- The endpoint creates a new SmsMessage, a new SendSms Job, and a new idempotency key in one SQL transaction. New pricing and wallet reservation are calculated by the Worker at dispatch time.
- Repeating the same request key returns the already-created logical SMS rather than creating another one.
- This is an internal API protected by `TASKFLOW_API_KEY`; do not expose the TaskFlow API key to a browser or mobile client. The Repair backend must authenticate the user and obtain their explicit confirmation before calling it.

## Verification queries

Run in the TaskFlow database. Replace the ID when testing another message.

```sql
DECLARE @SmsMessageId BIGINT = 87;

SELECT SmsMessageId, TenantId, JobId, Status,
       SubmissionState, SubmissionStartedAt, AcceptedAt,
       ProviderMessageId, DeliveryState, LastError,
       WalletReservationId, WalletTransactionId, WalletState,
       WalletReservedAt, WalletFinalizedAt, BillingStatus,
       BillingRetryCount, BillingRetryAfter
FROM dbo.SmsMessages
WHERE SmsMessageId = @SmsMessageId;

SELECT SmsWalletTransactionId, SmsWalletId, TenantId,
       TaskFlowSmsMessageId, ReservationId, TransactionType,
       PaidBalanceDeltaToman, BonusBalanceDeltaToman,
       PaidReservedDeltaToman, BonusReservedDeltaToman,
       AmountToman, IdempotencyKey, CreatedAt
FROM Repair_Master.dbo.SmsWalletTransactions
WHERE TaskFlowSmsMessageId = @SmsMessageId
ORDER BY SmsWalletTransactionId;

SELECT SmsLogId, EventType, Description, TenantSyncedAt,
       TenantSyncNextAttemptAt, TenantSyncLastError, CreatedAt
FROM dbo.SmsLogs
WHERE SmsMessageId = @SmsMessageId
ORDER BY SmsLogId;

SELECT JobId, JobType, Status, AttemptCount, MaxAttempts,
       IdempotencyKey, StartedAt, CompletedAt, LastError
FROM dbo.Jobs
WHERE JobId = (SELECT JobId FROM dbo.SmsMessages WHERE SmsMessageId = @SmsMessageId);
```

For the Tenant database, verify the one-row-per-message mirror:

```sql
SELECT SmsLogId, TaskFlowSmsMessageId, TaskFlowSmsLogId,
       Status, EventType, ProviderMessageId, SentAt, ErrorMessage
FROM notification.SmsLogs
WHERE TaskFlowSmsMessageId = 87;
```

## Expected test cases

| Scenario | Expected result |
|---|---|
| Provider timeout after dispatch | Submission becomes 4; no automatic provider resend |
| Worker restart after MasterRepair capture but before TaskFlow update | Next reconciliation returns the same capture transaction; no second debit |
| Two reconciliation workers process the same reservation | At most one effective Capture transaction; TaskFlow reaches WalletState 2 |
| SendSms job is replayed for SubmissionState 4 | Handler exits before calling ParsGreen |
| Manual retry is requested for ambiguous SMS | New SmsMessage + Job + Reservation; original record remains unchanged |
| Confirmed provider rejection | Original reservation is released; a later explicit retry may use a new reservation |
| Insufficient balance before dispatch | Submission remains 0; only this pre-dispatch state is eligible for automatic balance retry |
| Tenant log synchronization repeats | One Tenant SMS history row remains; ambiguous event is not presented as sent/delivered |

## Deployment boundary

Do not deploy the Worker until central TaskFlow migrations 012 and 013 and the matching Repair_Master wallet finalization migration are applied. Tenant databases must have the SMS history migrations through 010. The GitHub repository does not run SQL migrations against production databases automatically.
