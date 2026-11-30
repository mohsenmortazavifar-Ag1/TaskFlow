/*
  SMS billing execution snapshot and wallet reservation state.
  Target: TaskFlow central database.
  dbo.SmsMessages remains the operational source for message usage metadata.
  Financial balances and immutable wallet transactions live in Repair_Master.
*/
IF DB_NAME() <> N'TaskFlow'
    THROW 50031, 'Run this migration in the TaskFlow database.', 1;
GO

IF COL_LENGTH(N'dbo.SmsMessages', N'Encoding') IS NULL
    ALTER TABLE dbo.SmsMessages ADD Encoding NVARCHAR(10) NULL;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'CharacterCount') IS NULL
    ALTER TABLE dbo.SmsMessages ADD CharacterCount INT NULL;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'EncodedUnitCount') IS NULL
    ALTER TABLE dbo.SmsMessages ADD EncodedUnitCount INT NULL;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'TenantChargeToman') IS NULL
    ALTER TABLE dbo.SmsMessages ADD TenantChargeToman BIGINT NULL;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'EstimatedProviderCostToman') IS NULL
    ALTER TABLE dbo.SmsMessages ADD EstimatedProviderCostToman BIGINT NULL;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'ActualProviderCostToman') IS NULL
    ALTER TABLE dbo.SmsMessages ADD ActualProviderCostToman BIGINT NULL;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'PricingProfileVersion') IS NULL
    ALTER TABLE dbo.SmsMessages ADD PricingProfileVersion NVARCHAR(50) NULL;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'WalletReservationId') IS NULL
    ALTER TABLE dbo.SmsMessages ADD WalletReservationId UNIQUEIDENTIFIER NULL;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'WalletTransactionId') IS NULL
    ALTER TABLE dbo.SmsMessages ADD WalletTransactionId BIGINT NULL;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'WalletState') IS NULL
BEGIN
    ALTER TABLE dbo.SmsMessages ADD WalletState TINYINT NOT NULL
        CONSTRAINT DF_SmsMessages_WalletState DEFAULT(0) WITH VALUES;
END;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'WalletReservedAt') IS NULL
    ALTER TABLE dbo.SmsMessages ADD WalletReservedAt DATETIME2(3) NULL;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'WalletFinalizedAt') IS NULL
    ALTER TABLE dbo.SmsMessages ADD WalletFinalizedAt DATETIME2(3) NULL;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'WalletLastError') IS NULL
    ALTER TABLE dbo.SmsMessages ADD WalletLastError NVARCHAR(1000) NULL;
GO
IF COL_LENGTH(N'dbo.SmsMessages', N'WalletNextRetryAt') IS NULL
    ALTER TABLE dbo.SmsMessages ADD WalletNextRetryAt DATETIME2(3) NULL;
GO

IF NOT EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'dbo.SmsMessages')
      AND name = N'CK_SmsMessages_Encoding'
)
    ALTER TABLE dbo.SmsMessages WITH CHECK
        ADD CONSTRAINT CK_SmsMessages_Encoding
        CHECK(Encoding IS NULL OR Encoding IN(N'GSM7',N'UCS2'));
GO

IF NOT EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'dbo.SmsMessages')
      AND name = N'CK_SmsMessages_WalletState'
)
    ALTER TABLE dbo.SmsMessages WITH CHECK
        ADD CONSTRAINT CK_SmsMessages_WalletState CHECK(WalletState BETWEEN 0 AND 5);
GO

IF NOT EXISTS
(
    SELECT 1 FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'dbo.SmsMessages')
      AND name = N'CK_SmsMessages_BillingAmounts'
)
    ALTER TABLE dbo.SmsMessages WITH CHECK
        ADD CONSTRAINT CK_SmsMessages_BillingAmounts
        CHECK
        (
            (TenantChargeToman IS NULL OR TenantChargeToman >= 0)
            AND (EstimatedProviderCostToman IS NULL OR EstimatedProviderCostToman >= 0)
            AND (ActualProviderCostToman IS NULL OR ActualProviderCostToman >= 0)
            AND (CharacterCount IS NULL OR CharacterCount >= 0)
            AND (EncodedUnitCount IS NULL OR EncodedUnitCount >= 0)
            AND (SegmentCount IS NULL OR SegmentCount >= 0)
        );
GO

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.SmsMessages')
      AND name = N'IX_SmsMessages_WalletRecovery'
)
    CREATE INDEX IX_SmsMessages_WalletRecovery
        ON dbo.SmsMessages(WalletState, WalletNextRetryAt, CreatedAt, SmsMessageId)
        INCLUDE(TenantId, TenantDatabaseId, WalletReservationId, TenantChargeToman, WalletTransactionId)
        WHERE WalletState IN(1,4);
GO

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.SmsMessages')
      AND name = N'IX_SmsMessages_Tenant_Billing'
)
    CREATE INDEX IX_SmsMessages_Tenant_Billing
        ON dbo.SmsMessages(TenantId, CreatedAt DESC, SmsMessageId DESC)
        INCLUDE(Encoding, CharacterCount, SegmentCount, TenantChargeToman, WalletState);
GO

/*
  WalletState:
  0=NotReserved, 1=Reserved, 2=Captured, 3=Released,
  4=NeedsReview (remote result ambiguous), 5=Exempt.
  WalletTransactionId references Repair_Master.dbo.SmsWalletTransactions
  and intentionally has no cross-database foreign key.
*/
