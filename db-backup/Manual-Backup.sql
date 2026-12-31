/*==============================================================================
  On-demand backups — run either block by hand in SSMS against 172.19.60.2.
  Change @BackupRoot if you used a different folder in the setup script.
==============================================================================*/
USE [master];
DECLARE @DbName     sysname       = N'Attendance';
DECLARE @BackupRoot nvarchar(260) = N'C:\SQLBackups\Attendance';

-------------------------------------------------------------------------------
-- FULL backup now
-------------------------------------------------------------------------------
DECLARE @full nvarchar(500) = @BackupRoot + N'\FULL\' + @DbName + N'_FULL_'
     + CONVERT(varchar(8), GETDATE(), 112) + '_'
     + REPLACE(CONVERT(varchar(8), GETDATE(), 108), ':', '') + '.bak';
BACKUP DATABASE [Attendance] TO DISK = @full
     WITH INIT, COMPRESSION, CHECKSUM, STATS = 5, NAME = N'Attendance-Full';
RESTORE VERIFYONLY FROM DISK = @full WITH CHECKSUM;
PRINT 'Full backup written: ' + @full;

-------------------------------------------------------------------------------
-- DIFFERENTIAL backup now  (requires a prior FULL to exist)
-------------------------------------------------------------------------------
DECLARE @diff nvarchar(500) = @BackupRoot + N'\DIFF\' + @DbName + N'_DIFF_'
     + CONVERT(varchar(8), GETDATE(), 112) + '_'
     + REPLACE(CONVERT(varchar(8), GETDATE(), 108), ':', '') + '.dif';
BACKUP DATABASE [Attendance] TO DISK = @diff
     WITH DIFFERENTIAL, INIT, COMPRESSION, CHECKSUM, STATS = 5, NAME = N'Attendance-Diff';
RESTORE VERIFYONLY FROM DISK = @diff WITH CHECKSUM;
PRINT 'Differential backup written: ' + @diff;
