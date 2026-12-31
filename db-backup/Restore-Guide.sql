/*==============================================================================
  RESTORE — how to bring the database back from FULL + DIFFERENTIAL
  Rule: restore the LATEST full first (leaving it recovering), then the LATEST
  differential taken after that full. You do NOT apply every diff, only the
  most recent one you want.
==============================================================================*/

-- STEP 1 — see what backups exist and pick the newest full + a later diff.
--          (Or just look in C:\SQLBackups\Attendance\FULL and \DIFF by date.)

-- STEP 2 — restore the FULL with NORECOVERY (database stays 'Restoring...').
RESTORE DATABASE [Attendance]
   FROM DISK = N'C:\SQLBackups\Attendance\FULL\Attendance_FULL_20260726_010000.bak'
   WITH NORECOVERY, REPLACE, STATS = 5;

-- STEP 3 — restore the DIFFERENTIAL with RECOVERY (brings the DB online).
--          Use a diff created AFTER the full above.
RESTORE DATABASE [Attendance]
   FROM DISK = N'C:\SQLBackups\Attendance\DIFF\Attendance_DIFF_20260728_010000.dif'
   WITH RECOVERY, STATS = 5;

-- If you only have a full and no diff, add WITH RECOVERY to STEP 2 and skip STEP 3.

/*------------------------------------------------------------------------------
  Restore to a COPY first (safer test — verify before overwriting production):
    RESTORE DATABASE [Attendance_TEST]
       FROM DISK = N'...FULL....bak'
       WITH MOVE 'Attendance'     TO 'C:\SQLData\Attendance_TEST.mdf',
            MOVE 'Attendance_log' TO 'C:\SQLData\Attendance_TEST_log.ldf',
            NORECOVERY, STATS = 5;
    -- then the diff WITH RECOVERY as above, pointing at [Attendance_TEST].
  (Get the logical file names 'Attendance' / 'Attendance_log' from:
     RESTORE FILELISTONLY FROM DISK = N'...FULL....bak'; )
------------------------------------------------------------------------------*/
