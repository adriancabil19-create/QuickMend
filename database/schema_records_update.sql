-- RUN THIS ONCE on the database you already have.
-- It adds the new columns to patient_records. It is safe to run again:
-- a column that already exists is skipped. No patient data is deleted.
--
-- In MySQL Workbench: open this file and click the lightning-bolt button
-- (run the whole script, not just one line).

USE quickmend;

DROP PROCEDURE IF EXISTS qm_add_column;

DELIMITER $$
CREATE PROCEDURE qm_add_column(IN col_name VARCHAR(64), IN col_def VARCHAR(255))
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM information_schema.COLUMNS
        WHERE TABLE_SCHEMA = DATABASE()
          AND TABLE_NAME = 'patient_records'
          AND COLUMN_NAME = col_name
    ) THEN
        SET @qm_sql = CONCAT('ALTER TABLE patient_records ADD COLUMN ', col_name, ' ', col_def);
        PREPARE qm_stmt FROM @qm_sql;
        EXECUTE qm_stmt;
        DEALLOCATE PREPARE qm_stmt;
    END IF;
END$$
DELIMITER ;

CALL qm_add_column('queue_num',       'VARCHAR(10) NULL');
CALL qm_add_column('patient_type',    'VARCHAR(30) NULL');
CALL qm_add_column('blood_pressure',  'VARCHAR(20) NULL');
CALL qm_add_column('temperature',     'VARCHAR(20) NULL');
CALL qm_add_column('heart_rate',      'VARCHAR(20) NULL');
CALL qm_add_column('weight',          'VARCHAR(20) NULL');
CALL qm_add_column('height',          'VARCHAR(20) NULL');
CALL qm_add_column('chief_complaint', 'TEXT NULL');
CALL qm_add_column('diagnosis',       'TEXT NULL');
CALL qm_add_column('form_data',       'LONGTEXT NULL');
CALL qm_add_column('is_deleted',      'TINYINT(1) NOT NULL DEFAULT 0');
CALL qm_add_column('deleted_at',      'DATETIME NULL');
CALL qm_add_column('deleted_by',      'VARCHAR(50) NULL');

DROP PROCEDURE qm_add_column;

-- The hospital case number is typed in by staff now (it can start empty).
ALTER TABLE patient_records MODIFY case_no VARCHAR(50) NULL;

-- The old version auto-filled case numbers like "AUTO-1794909149335".
-- Clear those placeholders (only values that start with AUTO-).
-- (Workbench's "safe update" mode blocks this kind of UPDATE, so it is
-- switched off just for this one statement.)
SET SQL_SAFE_UPDATES = 0;
UPDATE patient_records SET case_no = NULL WHERE case_no LIKE 'AUTO-%';
SET SQL_SAFE_UPDATES = 1;
