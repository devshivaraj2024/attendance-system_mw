/*==============================================================================
  Attendance database — FULL + DIFFERENTIAL backup setup
  Target : SQL Server 2019  (server 172.19.60.2, database [Attendance])
  Creates: backup folders + 3 SQL Server Agent jobs (Full, Differential, Cleanup)

  HOW TO RUN
    1. Connect to 172.19.60.2 in SSMS as 'sa' (or a sysadmin login).
    2. Adjust the two CONFIG values below if needed (backup path, retention).
    3. Execute the whole script (F5). It is safe to re-run: it drops and
       recreates the three jobs each time.
    4. Confirm SQL Server Agent is running (Object Explorer > SQL Server Agent).

  SCHEDULE
    Full          : every Sunday        01:00
    Differential  : Monday to Saturday  01:00
    Cleanup       : every day           03:00

  NOTE ON RECOVERY MODEL
    Full + differential works in SIMPLE recovery (the default) and lets you
    restore to the last completed backup. If you later need point-in-time
    (restore to an exact minute), switch the database to FULL recovery and add
    transaction-log backups — see the commented block at the very bottom.
==============================================================================*/

USE [master];
SET NOCOUNT ON;

/*---------------------------------------------------------------------------
  CONFIG  — change these two lines only
---------------------------------------------------------------------------*/
DECLARE @DbName        sysname       = N'Attendance';
DECLARE @BackupRoot    nvarchar(260) = N'\\192.168.2.2\db_backup\Attendance_Backup';  -- network share on the web server
DECLARE @RetainFullDay int           = 112;   -- delete full backups older than N days
DECLARE @RetainDiffDay int           = 56;   -- delete diff backups older than N days
DECLARE @JobOwner      sysname       = N'sa';

/*---------------------------------------------------------------------------
  1) Create the backup folders on the SQL server
---------------------------------------------------------------------------*/
DECLARE @FullDir nvarchar(300) = @BackupRoot + N'\FULL';
DECLARE @DiffDir nvarchar(300) = @BackupRoot + N'\DIFF';
EXEC master.dbo.xp_create_subdir @FullDir;
EXEC master.dbo.xp_create_subdir @DiffDir;
PRINT 'Backup folders ready: ' + @FullDir + '  |  ' + @DiffDir;

/*---------------------------------------------------------------------------
  2) Build the T-SQL each job step will run
     (filenames are timestamped: Attendance_FULL_20260728_010000.bak)
---------------------------------------------------------------------------*/
DECLARE @nl nchar(2) = NCHAR(13) + NCHAR(10);

-- FULL backup command
DECLARE @cmdFull nvarchar(max) =
  N'DECLARE @f nvarchar(500) = N''' + @FullDir + N'\' + @DbName + N'_FULL_'' '
+ N'+ CONVERT(varchar(8),GETDATE(),112) + ''_'' + REPLACE(CONVERT(varchar(8),GETDATE(),108),'':'','''') + ''.bak'';' + @nl
+ N'BACKUP DATABASE [' + @DbName + N'] TO DISK = @f WITH INIT, COMPRESSION, CHECKSUM, STATS = 5, NAME = N''' + @DbName + N'-Full'';' + @nl
+ N'RESTORE VERIFYONLY FROM DISK = @f WITH CHECKSUM;';

-- DIFFERENTIAL backup command
DECLARE @cmdDiff nvarchar(max) =
  N'DECLARE @f nvarchar(500) = N''' + @DiffDir + N'\' + @DbName + N'_DIFF_'' '
+ N'+ CONVERT(varchar(8),GETDATE(),112) + ''_'' + REPLACE(CONVERT(varchar(8),GETDATE(),108),'':'','''') + ''.dif'';' + @nl
+ N'BACKUP DATABASE [' + @DbName + N'] TO DISK = @f WITH DIFFERENTIAL, INIT, COMPRESSION, CHECKSUM, STATS = 5, NAME = N''' + @DbName + N'-Diff'';' + @nl
+ N'RESTORE VERIFYONLY FROM DISK = @f WITH CHECKSUM;';

-- CLEANUP command (deletes expired .bak / .dif via xp_delete_file)
DECLARE @cmdClean nvarchar(max) =
  N'DECLARE @cutFull datetime = DATEADD(DAY, -' + CAST(@RetainFullDay AS varchar(4)) + N', GETDATE());' + @nl
+ N'DECLARE @cutDiff datetime = DATEADD(DAY, -' + CAST(@RetainDiffDay AS varchar(4)) + N', GETDATE());' + @nl
+ N'EXEC master.dbo.xp_delete_file 0, N''' + @FullDir + N''', N''bak'', @cutFull;' + @nl
+ N'EXEC master.dbo.xp_delete_file 0, N''' + @DiffDir + N''', N''dif'', @cutDiff;';

/*---------------------------------------------------------------------------
  3) (Re)create the three Agent jobs
---------------------------------------------------------------------------*/
DECLARE @jobFull sysname = @DbName + N' - Backup FULL';
DECLARE @jobDiff sysname = @DbName + N' - Backup DIFFERENTIAL';
DECLARE @jobCln  sysname = @DbName + N' - Backup CLEANUP';

-- drop existing so the script is re-runnable
IF EXISTS (SELECT 1 FROM msdb.dbo.sysjobs WHERE name = @jobFull) EXEC msdb.dbo.sp_delete_job @job_name = @jobFull;
IF EXISTS (SELECT 1 FROM msdb.dbo.sysjobs WHERE name = @jobDiff) EXEC msdb.dbo.sp_delete_job @job_name = @jobDiff;
IF EXISTS (SELECT 1 FROM msdb.dbo.sysjobs WHERE name = @jobCln ) EXEC msdb.dbo.sp_delete_job @job_name = @jobCln;

-- @job_id is an INPUT/OUTPUT param: sp_add_job raises 14274 if a non-NULL
-- job_id is passed in by a non-Agent caller. Because we reuse @jid across all
-- three jobs, it MUST be reset to NULL before every sp_add_job call.
DECLARE @jid uniqueidentifier;

-- ---- FULL job: Sunday 01:00 ------------------------------------------------
SET @jid = NULL;
EXEC msdb.dbo.sp_add_job @job_name=@jobFull, @owner_login_name=@JobOwner,
     @description=N'Weekly FULL backup of Attendance', @job_id=@jid OUTPUT;
EXEC msdb.dbo.sp_add_jobstep @job_id=@jid, @step_name=N'Full backup',
     @subsystem=N'TSQL', @database_name=@DbName, @command=@cmdFull, @retry_attempts=2, @retry_interval=5;
EXEC msdb.dbo.sp_add_jobschedule @job_id=@jid, @name=N'Weekly Sun 01:00',
     @freq_type=8, @freq_interval=1 /*Sunday*/, @freq_recurrence_factor=1, @active_start_time=010000;
EXEC msdb.dbo.sp_add_jobserver @job_id=@jid;

-- ---- DIFFERENTIAL job: Mon-Sat 01:00 --------------------------------------
SET @jid = NULL;
EXEC msdb.dbo.sp_add_job @job_name=@jobDiff, @owner_login_name=@JobOwner,
     @description=N'Daily DIFFERENTIAL backup of Attendance (Mon-Sat)', @job_id=@jid OUTPUT;
EXEC msdb.dbo.sp_add_jobstep @job_id=@jid, @step_name=N'Differential backup',
     @subsystem=N'TSQL', @database_name=@DbName, @command=@cmdDiff, @retry_attempts=2, @retry_interval=5;
EXEC msdb.dbo.sp_add_jobschedule @job_id=@jid, @name=N'Mon-Sat 01:00',
     @freq_type=8, @freq_interval=126 /*Mon+Tue+Wed+Thu+Fri+Sat*/, @freq_recurrence_factor=1, @active_start_time=010000;
EXEC msdb.dbo.sp_add_jobserver @job_id=@jid;

-- ---- CLEANUP job: daily 03:00 ---------------------------------------------
SET @jid = NULL;
EXEC msdb.dbo.sp_add_job @job_name=@jobCln, @owner_login_name=@JobOwner,
     @description=N'Delete expired Attendance backups', @job_id=@jid OUTPUT;
EXEC msdb.dbo.sp_add_jobstep @job_id=@jid, @step_name=N'Delete old backups',
     @subsystem=N'TSQL', @database_name=N'master', @command=@cmdClean;
EXEC msdb.dbo.sp_add_jobschedule @job_id=@jid, @name=N'Daily 03:00',
     @freq_type=4, @freq_interval=1, @active_start_time=030000;
EXEC msdb.dbo.sp_add_jobserver @job_id=@jid;

PRINT 'Jobs created:';
PRINT '  ' + @jobFull + '  (Sunday 01:00)';
PRINT '  ' + @jobDiff + '  (Mon-Sat 01:00)';
PRINT '  ' + @jobCln  + '  (Daily 03:00)';
PRINT 'Run a job on demand:  EXEC msdb.dbo.sp_start_job @job_name = ''' + @jobFull + ''';';
GO

/*==============================================================================
  OPTIONAL — point-in-time recovery (transaction-log backups)
  Only if you need to restore to an exact minute, not just the last backup.
  1) Switch to FULL recovery once:
       ALTER DATABASE [Attendance] SET RECOVERY FULL;
  2) Then create a 4th job running every 30 min with:
       DECLARE @f nvarchar(500) = N'C:\SQLBackups\Attendance\LOG\Attendance_LOG_'
         + CONVERT(varchar(8),GETDATE(),112) + '_'
         + REPLACE(CONVERT(varchar(8),GETDATE(),108),':','') + '.trn';
       BACKUP LOG [Attendance] TO DISK = @f WITH INIT, COMPRESSION, CHECKSUM;
  Without log backups in FULL recovery the log file grows forever, so do NOT
  switch to FULL recovery unless you add the log-backup job.
==============================================================================*/
