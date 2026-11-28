-- QuickMend: medicine inventory and dispensing tables.
-- The app creates these automatically on start (Program.cs). This script is
-- the same definition, for setting up or checking a database by hand.
-- Safe to run again: existing tables are left as they are.
--
-- Back up first:  mysqldump -u root quickmend > quickmend_backup.sql
-- Roll back (removes ALL inventory data; only if the module is not in use):
--   DROP TABLE inventory_transactions; DROP TABLE medicine_batches; DROP TABLE medicines;

CREATE TABLE IF NOT EXISTS `medicines` (
    `id` INT NOT NULL AUTO_INCREMENT,
    `name` VARCHAR(100) NOT NULL,
    `brand` VARCHAR(100) NULL,
    `form` VARCHAR(30) NOT NULL,
    `strength` VARCHAR(50) NOT NULL DEFAULT '',
    `unit` VARCHAR(30) NOT NULL,
    `reorder_level` INT NOT NULL DEFAULT 0,
    `is_active` TINYINT(1) NOT NULL DEFAULT 1,
    `created_at` DATETIME NOT NULL,
    `created_by` VARCHAR(50) NULL,
    `updated_at` DATETIME NOT NULL,
    `updated_by` VARCHAR(50) NULL,
    PRIMARY KEY (`id`),
    UNIQUE KEY `ux_medicines_name_form_strength` (`name`, `form`, `strength`),
    CONSTRAINT `ck_medicines_reorder` CHECK (`reorder_level` >= 0)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS `medicine_batches` (
    `id` INT NOT NULL AUTO_INCREMENT,
    `medicine_id` INT NOT NULL,
    `lot_no` VARCHAR(50) NOT NULL,
    `expiry_date` DATE NOT NULL,
    `source` VARCHAR(100) NULL,
    `received_date` DATE NOT NULL,
    `quantity_on_hand` INT NOT NULL DEFAULT 0,
    `created_at` DATETIME NOT NULL,
    PRIMARY KEY (`id`),
    KEY `ix_medicine_batches_medicine_expiry` (`medicine_id`, `expiry_date`),
    CONSTRAINT `fk_medicine_batches_medicine` FOREIGN KEY (`medicine_id`) REFERENCES `medicines` (`id`),
    CONSTRAINT `ck_medicine_batches_qty` CHECK (`quantity_on_hand` >= 0)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

-- Append-only stock ledger: entries are never edited or deleted. A mistake
-- is cancelled with a REVERSAL entry (reverses_id), which can happen once.
CREATE TABLE IF NOT EXISTS `inventory_transactions` (
    `id` BIGINT NOT NULL AUTO_INCREMENT,
    `medicine_id` INT NOT NULL,
    `batch_id` INT NOT NULL,
    `type` VARCHAR(16) NOT NULL,
    `quantity_change` INT NOT NULL,
    `balance_after` INT NOT NULL,
    `reason` VARCHAR(255) NULL,
    `patient_record_id` INT NULL,
    `note` VARCHAR(255) NULL,
    `reverses_id` BIGINT NULL,
    `request_id` VARCHAR(36) NULL,
    `at` DATETIME NOT NULL,
    `by_user` VARCHAR(50) NULL,
    PRIMARY KEY (`id`),
    UNIQUE KEY `ux_inventory_tx_request` (`request_id`),
    UNIQUE KEY `ux_inventory_tx_reverses` (`reverses_id`),
    KEY `ix_inventory_tx_patient` (`patient_record_id`),
    KEY `ix_inventory_tx_medicine_at` (`medicine_id`, `at`),
    KEY `ix_inventory_tx_at` (`at`),
    CONSTRAINT `fk_inventory_tx_medicine` FOREIGN KEY (`medicine_id`) REFERENCES `medicines` (`id`),
    CONSTRAINT `fk_inventory_tx_batch` FOREIGN KEY (`batch_id`) REFERENCES `medicine_batches` (`id`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
