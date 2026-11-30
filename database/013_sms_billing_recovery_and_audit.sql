/*
  SMS billing recovery and provider-cost evidence fields.
  Target: TaskFlow central database. Existing migrations are intentionally unchanged.
*/
IF DB_NAME() <> N'TaskFlow'
    THROW 50071, 'Run this migration in the TaskFlow database.', 1;
GO

IF COL_LENGTH(N'dbo.SmsMessages', N'BillingRetryCount') IS NULL
    ALTER TABLE dbo.SmsMessages ADD BillingRetryCount SMALLINT NOT NULL
        CONSTRAINT DF_SmsMessages_BillingRetryCount DEFAULT(0) WITH VALUES;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'BillingRetryAfter') IS NULL
    ALTER TABLE dbo.SmsMessages ADD BillingRetryAfter DATETIME2(3) NULL;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'ActualProviderCostSource') IS NULL
    ALTER TABLE dbo.SmsMessages ADD ActualProviderCostSource NVARCHAR(50) NULL;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'ActualProviderCostReference') IS NULL
    ALTER TABLE dbo.SmsMessages ADD ActualProviderCostReference NVARCHAR(200) NULL;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'ActualProviderCostRecordedAt') IS NULL
    ALTER TABLE dbo.SmsMessages ADD ActualProviderCostRecordedAt DATETIME2(3) NULL;
GO
IF NOT EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'dbo.SmsMessages')
      AND name = N'CK_SmsMessages_BillingRetryCount'
)
    ALTER TABLE dbo.SmsMessages WITH CHECK
        ADD CONSTRAINT CK_SmsMessages_BillingRetryCount
        CHECK(BillingRetryCount BETWEEN 0 AND 10);
GO
IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.SmsMessages')
      AND name = N'IX_SmsMessages_InsufficientBalanceRetry'
)
    CREATE INDEX IX_SmsMessages_InsufficientBalanceRetry
        ON dbo.SmsMessages(BillingStatus, BillingRetryAfter, SmsMessageId)
        INCLUDE(TenantId, TenantChargeToman, BillingRetryCount, SubmissionState, WalletState)
        WHERE BillingStatus = 3 AND SubmissionState = 0;
GO
/* ActualProviderCostToman is populated only from a provider statement/invoice import.
   No amount is inferred from tenant tariffs or from delivery status. */
