/*
  Bounded automatic retries for ambiguous SMS provider submissions.
  Apply to the central TaskFlow database after migration 013.
*/
IF DB_NAME() <> N'TaskFlow'
    THROW 50074, 'Run this migration in the TaskFlow database.', 1;
GO

IF COL_LENGTH(N'dbo.SmsMessages', N'SubmissionRetryCount') IS NULL
    ALTER TABLE dbo.SmsMessages ADD SubmissionRetryCount SMALLINT NOT NULL
        CONSTRAINT DF_SmsMessages_SubmissionRetryCount DEFAULT(0) WITH VALUES;
GO

IF COL_LENGTH(N'dbo.SmsMessages', N'SubmissionRetryAfter') IS NULL
    ALTER TABLE dbo.SmsMessages ADD SubmissionRetryAfter DATETIME2(3) NULL;
GO

IF NOT EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'dbo.SmsMessages')
      AND name = N'CK_SmsMessages_SubmissionRetryCount'
)
    ALTER TABLE dbo.SmsMessages WITH CHECK
        ADD CONSTRAINT CK_SmsMessages_SubmissionRetryCount
        CHECK(SubmissionRetryCount BETWEEN 0 AND 3);
GO

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.SmsMessages')
      AND name = N'IX_SmsMessages_AmbiguousSubmissionRetry'
)
    CREATE INDEX IX_SmsMessages_AmbiguousSubmissionRetry
        ON dbo.SmsMessages(SubmissionState, SubmissionRetryAfter, SmsMessageId)
        INCLUDE(TenantId, WalletState, WalletReservationId, JobId, ProviderMessageId, SubmissionRetryCount)
        WHERE SubmissionState = 4 AND ProviderMessageId IS NULL;
GO

-- Existing ambiguous submissions get the first bounded retry window.
-- No message is reset or resent by this migration itself.
UPDATE dbo.SmsMessages
SET SubmissionRetryAfter = DATEADD(MINUTE, 2, SYSUTCDATETIME())
WHERE SubmissionState = 4
  AND ProviderMessageId IS NULL
  AND SubmissionRetryCount = 0
  AND SubmissionRetryAfter IS NULL;
GO

/*
  SubmissionRetryCount counts additional submissions already queued:
  0 = original request was ambiguous; next eligible action is retry 1 after 2 minutes
  1 = retry 1 was attempted; retry 2 after 10 minutes if ambiguous again
  2 = retry 2 was attempted; retry 3 after 30 minutes if ambiguous again
  3 = all three additional retries were attempted; manager review required
*/
