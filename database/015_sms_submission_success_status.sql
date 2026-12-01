/*
  Successful SMS means the ParsGreen SendSms API accepted exactly one recipient:
  R_Success = true AND SuccessCount = 1.
  Delivery polling is no longer part of the application workflow.
  Target: central TaskFlow database.
*/
IF DB_NAME() <> N'TaskFlow'
    THROW 50075, 'Run this migration in the TaskFlow database.', 1;
GO

-- Accepted messages are final Sent records; no more delivery checks are scheduled.
UPDATE dbo.SmsMessages
SET DeliveryState = 2,
    NextDeliveryCheckAt = NULL
WHERE SubmissionState = 2
  AND (DeliveryState <> 2 OR NextDeliveryCheckAt IS NOT NULL);
GO

-- Emit one synchronization event per already-accepted SMS so the tenant's
-- notification.SmsLogs row is updated from legacy Delivered/Pending to Sent.
INSERT dbo.SmsLogs
    (SmsMessageId, ProviderCode, ProviderMessageId, EventType, Description)
SELECT
    m.SmsMessageId,
    m.ProviderCode,
    m.ProviderMessageId,
    N'SubmissionConfirmed',
    N'ParsGreen confirmed successful submission (R_Success=true, SuccessCount=1). Delivery checks are not used.'
FROM dbo.SmsMessages m
WHERE m.SubmissionState = 2
  AND NOT EXISTS
  (
      SELECT 1
      FROM dbo.SmsLogs l
      WHERE l.SmsMessageId = m.SmsMessageId
        AND l.EventType = N'SubmissionConfirmed'
  );
GO
