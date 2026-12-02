/*
  Extend tenant SMS history statuses used by TaskFlow synchronization.
  Legacy Repair databases allowed only Pending/Sent/Failed/Delivered.
  Sending and Unknown are real submission states and must remain distinguishable.
  Safe to re-run; existing rows are validated when the constraint is recreated.
*/
IF OBJECT_ID(N'notification.SmsLogs', N'U') IS NULL
    THROW 51120, 'notification.SmsLogs must exist before applying migration 011.', 1;
GO

IF EXISTS
(
    SELECT 1
    FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'notification.SmsLogs')
      AND name = N'CK_SmsLogs_Status'
)
    ALTER TABLE notification.SmsLogs DROP CONSTRAINT CK_SmsLogs_Status;
GO

ALTER TABLE notification.SmsLogs WITH CHECK
ADD CONSTRAINT CK_SmsLogs_Status
CHECK
(
    [Status] IN
    (
        N'Pending',
        N'Sending',
        N'Sent',
        N'Delivered',
        N'Failed',
        N'Unknown'
    )
);
GO

ALTER TABLE notification.SmsLogs
CHECK CONSTRAINT CK_SmsLogs_Status;
GO
