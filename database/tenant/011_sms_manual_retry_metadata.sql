/*
  Adds TaskFlow manual-retry metadata to each tenant's logical SMS history.
  Apply to every tenant database after 010_one_row_per_sms_message.sql.
*/
IF OBJECT_ID(N'notification.SmsLogs', N'U') IS NULL
    THROW 50111, 'notification.SmsLogs does not exist. Apply SMS log migrations first.', 1;
GO

IF COL_LENGTH(N'notification.SmsLogs', N'TaskFlowRetryEligible') IS NULL
BEGIN
    ALTER TABLE notification.SmsLogs ADD TaskFlowRetryEligible BIT NOT NULL
        CONSTRAINT DF_TenantSmsLogs_TaskFlowRetryEligible DEFAULT(0) WITH VALUES;
END;
GO

IF COL_LENGTH(N'notification.SmsLogs', N'TaskFlowRetryChargeToman') IS NULL
    ALTER TABLE notification.SmsLogs ADD TaskFlowRetryChargeToman BIGINT NULL;
GO

IF COL_LENGTH(N'notification.SmsLogs', N'TaskFlowRetryWalletState') IS NULL
    ALTER TABLE notification.SmsLogs ADD TaskFlowRetryWalletState TINYINT NULL;
GO
