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

## Tenant-outbox manual retry flow

Manual retry is initiated only by Repair and persisted in the owning tenant database. Repair does not call a TaskFlow HTTP endpoint and never receives or stores the TaskFlow API key.

1. An authenticated Repair operator requests a retry. For an ambiguous source event, Repair requires an explicit confirmation that the original may still be delivered and a duplicate SMS may be received.
2. Repair writes a `ManualSmsRetryRequested` event to `notification.OutboxMessages` in the tenant database. The payload contains only the source TaskFlow SMS ID and the explicit confirmation flag; the original message content is not trusted from the browser.
3. TaskFlow Worker claims the tenant outbox row using the existing tenant lock and outbox lease. It validates the source message against the central TaskFlow record, verifies the owning TenantDatabaseId, checks that the original wallet state is finalized, and enforces the ambiguous confirmation.
4. In one central SQL transaction, Worker creates a new logical SmsMessage, a new SendSms Job, and a ManualRetryQueued audit event. The outbox EventId is the central Job idempotency key, so a Worker restart after central commit cannot create a second retry.
5. The existing SendSmsHandler calculates a fresh price snapshot, reserves wallet credit, and performs the provider submission. The original SMS row and its financial reservation are never reset or reused.
6. TenantSmsLogSyncService mirrors the new SMS and the source retry-queued audit event back to the tenant history.

The source message is eligible only when it is provider-rejected, provider-confirmed undelivered, or ambiguous with explicit operator confirmation. Its wallet must already be finalized (`WalletState IN (2,3,5)`). A source message in ambiguous state remains ambiguous; it is never reported as accepted or delivered merely because its wallet reservation was captured.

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
