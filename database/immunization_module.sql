-- QuickMend: child health (immunization and growth) tables.
-- The app creates these automatically on start (Program.cs). This script is
-- the same definition, for setting up or checking a database by hand.
-- Safe to run again: existing tables are left as they are.
--
-- Back up first:  mysqldump -u root quickmend > quickmend_backup.sql
-- Roll back (removes ALL immunization/growth data; only if not in use):
--   DROP TABLE immunization_doses; DROP TABLE growth_measurements; DROP TABLE vaccines;

CREATE TABLE IF NOT EXISTS `vaccines` (
    `id` INT NOT NULL AUTO_INCREMENT,
    `name` VARCHAR(60) NOT NULL,
    `doses_in_series` INT NOT NULL DEFAULT 1,
    `notes` VARCHAR(500) NULL,
    `is_active` TINYINT(1) NOT NULL DEFAULT 1,
    `created_at` DATETIME NOT NULL,
    `created_by` VARCHAR(50) NULL,
    `updated_at` DATETIME NOT NULL,
    `updated_by` VARCHAR(50) NULL,
    PRIMARY KEY (`id`),
    UNIQUE KEY `ux_vaccines_name` (`name`),
    CONSTRAINT `ck_vaccines_doses` CHECK (`doses_in_series` BETWEEN 1 AND 10)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS `immunization_doses` (
    `id` INT NOT NULL AUTO_INCREMENT,
    `patient_record_id` INT NOT NULL,
    `vaccine_id` INT NOT NULL,
    `dose_number` INT NOT NULL,
    `date_given` DATE NOT NULL,
    `lot_no` VARCHAR(50) NULL,
    `site` VARCHAR(30) NULL,
    `next_due_date` DATE NULL,
    `notes` VARCHAR(500) NULL,
    `is_voided` TINYINT(1) NOT NULL DEFAULT 0,
    `void_reason` VARCHAR(255) NULL,
    `created_at` DATETIME NOT NULL,
    `created_by` VARCHAR(50) NULL,
    `updated_at` DATETIME NOT NULL,
    `updated_by` VARCHAR(50) NULL,
    PRIMARY KEY (`id`),
    KEY `ix_immunization_doses_record` (`patient_record_id`),
    KEY `ix_immunization_doses_next` (`next_due_date`),
    CONSTRAINT `fk_immunization_doses_record` FOREIGN KEY (`patient_record_id`) REFERENCES `patient_records` (`id`),
    CONSTRAINT `fk_immunization_doses_vaccine` FOREIGN KEY (`vaccine_id`) REFERENCES `vaccines` (`id`),
    CONSTRAINT `ck_immunization_doses_dose` CHECK (`dose_number` BETWEEN 1 AND 10)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS `growth_measurements` (
    `id` INT NOT NULL AUTO_INCREMENT,
    `patient_record_id` INT NOT NULL,
    `measured_on` DATE NOT NULL,
    `weight_kg` DECIMAL(5,2) NULL,
    `height_cm` DECIMAL(5,1) NULL,
    `head_cm` DECIMAL(4,1) NULL,
    `muac_cm` DECIMAL(4,1) NULL,
    `notes` VARCHAR(500) NULL,
    `created_at` DATETIME NOT NULL,
    `created_by` VARCHAR(50) NULL,
    `updated_at` DATETIME NOT NULL,
    `updated_by` VARCHAR(50) NULL,
    PRIMARY KEY (`id`),
    KEY `ix_growth_measurements_record` (`patient_record_id`),
    CONSTRAINT `fk_growth_measurements_record` FOREIGN KEY (`patient_record_id`) REFERENCES `patient_records` (`id`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
