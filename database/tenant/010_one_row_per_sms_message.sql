/*
  Tenant SMS history is one row per logical TaskFlow SMS message.
  Existing event-level duplicates are collapsed to the latest synchronized row.
  Run against every tenant database after the previous SMS history migrations.
*/
IF OBJECT_ID(N'notification.SmsLogs', N'U') IS NULL
    THROW 50110, 'notification.SmsLogs does not exist. Apply the earlier SMS log migrations first.', 1;
GO

IF COL_LENGTH(N'notification.SmsLogs', N'TaskFlowSmsMessageId') IS NULL
    ALTER TABLE notification.SmsLogs ADD TaskFlowSmsMessageId BIGINT NULL;
GO
IF COL_LENGTH(N'notification.SmsLogs', N'TaskFlowSmsLogId') IS NULL
    ALTER TABLE notification.SmsLogs ADD TaskFlowSmsLogId BIGINT NULL;
GO
IF COL_LENGTH(N'notification.SmsLogs', N'EventType') IS NULL
    ALTER TABLE notification.SmsLogs ADD EventType NVARCHAR(50) NULL;
GO
IF COL_LENGTH(N'notification.SmsLogs', N'ProviderCode') IS NULL
    ALTER TABLE notification.SmsLogs ADD ProviderCode NVARCHAR(100) NULL;
GO
IF COL_LENGTH(N'notification.SmsLogs', N'ProviderStatus') IS NULL
    ALTER TABLE notification.SmsLogs ADD ProviderStatus INT NULL;
GO

IF EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'notification.SmsLogs')
      AND name = N'UX_TenantSmsLogs_TaskFlowLog'
)
    DROP INDEX UX_TenantSmsLogs_TaskFlowLog ON notification.SmsLogs;
GO

;WITH Duplicates AS
(
    SELECT SmsLogId,
           ROW_NUMBER() OVER
           (
               PARTITION BY TaskFlowSmsMessageId
               ORDER BY COALESCE(TaskFlowSmsLogId, 0) DESC, SmsLogId DESC
           ) AS RowNumber
    FROM notification.SmsLogs
    WHERE TaskFlowSmsMessageId IS NOT NULL
)
DELETE FROM Duplicates WHERE RowNumber > 1;
GO

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'notification.SmsLogs')
      AND name = N'UX_TenantSmsLogs_TaskFlowMessage'
)
    CREATE UNIQUE INDEX UX_TenantSmsLogs_TaskFlowMessage
        ON notification.SmsLogs(TaskFlowSmsMessageId)
        WHERE TaskFlowSmsMessageId IS NOT NULL;
GO
