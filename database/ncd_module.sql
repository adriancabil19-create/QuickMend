-- QuickMend: NCD monitoring (hypertension, diabetes) tables.
-- The app creates these automatically on start (Program.cs). This script is
-- the same definition, for setting up or checking a database by hand.
-- Safe to run again: existing tables are left as they are.
--
-- Back up first:  mysqldump -u root quickmend > quickmend_backup.sql
-- Roll back (removes ALL NCD data; only if the module is not in use):
--   DROP TABLE ncd_readings; DROP TABLE ncd_conditions;

CREATE TABLE IF NOT EXISTS `ncd_conditions` (
    `id` INT NOT NULL AUTO_INCREMENT,
    `anchor_record_id` INT NOT NULL,
    `condition_code` VARCHAR(20) NOT NULL,
    `status` VARCHAR(12) NOT NULL DEFAULT 'MONITORING',
    `assessment_note` VARCHAR(1000) NULL,
    `assessed_by` VARCHAR(50) NULL,
    `assessed_at` DATETIME NULL,
    `history` VARCHAR(1000) NULL,
    `current_medicines` VARCHAR(1000) NULL,
    `next_follow_up` DATE NULL,
    `referral_status` VARCHAR(10) NOT NULL DEFAULT 'NONE',
    `referral_note` VARCHAR(500) NULL,
    `inactive_reason` VARCHAR(255) NULL,
    `created_at` DATETIME NOT NULL,
    `created_by` VARCHAR(50) NULL,
    `updated_at` DATETIME NOT NULL,
    `updated_by` VARCHAR(50) NULL,
    PRIMARY KEY (`id`),
    KEY `ix_ncd_conditions_anchor` (`anchor_record_id`),
    KEY `ix_ncd_conditions_status` (`condition_code`, `status`),
    KEY `ix_ncd_conditions_follow_up` (`next_follow_up`),
    CONSTRAINT `fk_ncd_conditions_record` FOREIGN KEY (`anchor_record_id`) REFERENCES `patient_records` (`id`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS `ncd_readings` (
    `id` INT NOT NULL AUTO_INCREMENT,
    `patient_record_id` INT NOT NULL,
    `measured_at` DATETIME NOT NULL,
    `kind` VARCHAR(10) NOT NULL,
    `systolic` INT NULL,
    `diastolic` INT NULL,
    `pulse` INT NULL,
    `glucose` DECIMAL(6,1) NULL,
    `glucose_unit` VARCHAR(10) NULL,
    `glucose_context` VARCHAR(12) NULL,
    `notes` VARCHAR(500) NULL,
    `is_voided` TINYINT(1) NOT NULL DEFAULT 0,
    `void_reason` VARCHAR(255) NULL,
    `created_at` DATETIME NOT NULL,
    `created_by` VARCHAR(50) NULL,
    `updated_at` DATETIME NOT NULL,
    `updated_by` VARCHAR(50) NULL,
    PRIMARY KEY (`id`),
    KEY `ix_ncd_readings_record` (`patient_record_id`, `measured_at`),
    CONSTRAINT `fk_ncd_readings_record` FOREIGN KEY (`patient_record_id`) REFERENCES `patient_records` (`id`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
