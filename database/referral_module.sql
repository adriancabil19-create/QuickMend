-- QuickMend: referral management table.
-- The app creates it automatically on start (Program.cs). This script is
-- the same definition, for setting up or checking a database by hand.
-- Safe to run again: an existing table is left as it is.
--
-- Back up first:  mysqldump -u root quickmend > quickmend_backup.sql
-- Roll back (removes ALL referral data; only if the module is not in use):
--   DROP TABLE referrals;

CREATE TABLE IF NOT EXISTS `referrals` (
    `id` INT NOT NULL AUTO_INCREMENT,
    `patient_record_id` INT NOT NULL,
    `referral_date` DATE NOT NULL,
    `receiving_facility` VARCHAR(150) NOT NULL,
    `facility_address` VARCHAR(200) NULL,
    `urgency` VARCHAR(10) NOT NULL DEFAULT 'ROUTINE',
    `reason` VARCHAR(500) NOT NULL,
    `clinical_summary` VARCHAR(2000) NULL,
    `transport_notes` VARCHAR(500) NULL,
    `status` VARCHAR(10) NOT NULL DEFAULT 'PENDING',
    `feedback_date` DATE NULL,
    `feedback_from` VARCHAR(150) NULL,
    `feedback_notes` VARCHAR(2000) NULL,
    `return_visit_date` DATE NULL,
    `close_note` VARCHAR(500) NULL,
    `cancel_reason` VARCHAR(255) NULL,
    `request_id` VARCHAR(36) NULL,
    `created_at` DATETIME NOT NULL,
    `created_by` VARCHAR(50) NULL,
    `updated_at` DATETIME NOT NULL,
    `updated_by` VARCHAR(50) NULL,
    PRIMARY KEY (`id`),
    UNIQUE KEY `ux_referrals_request` (`request_id`),
    KEY `ix_referrals_record` (`patient_record_id`),
    KEY `ix_referrals_status_date` (`status`, `referral_date`),
    CONSTRAINT `fk_referrals_record` FOREIGN KEY (`patient_record_id`) REFERENCES `patient_records` (`id`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
