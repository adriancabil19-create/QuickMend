-- QuickMend: prenatal care tables (+ the shared clinical_audit history).
-- The app creates these automatically on start (Program.cs). This script is
-- the same definition, for setting up or checking a database by hand.
-- Safe to run again: existing tables are left as they are.
--
-- Back up first:  mysqldump -u root quickmend > quickmend_backup.sql
-- Roll back (removes ALL prenatal data; only if the module is not in use):
--   DROP TABLE prenatal_visits; DROP TABLE pregnancy_episodes;
--   (keep clinical_audit if other modules use it)

CREATE TABLE IF NOT EXISTS `clinical_audit` (
    `id` BIGINT NOT NULL AUTO_INCREMENT,
    `entity` VARCHAR(40) NOT NULL,
    `entity_id` BIGINT NOT NULL,
    `action` VARCHAR(20) NOT NULL,
    `by_user` VARCHAR(50) NULL,
    `at` DATETIME NOT NULL,
    `reason` VARCHAR(255) NULL,
    `before_json` LONGTEXT NULL,
    PRIMARY KEY (`id`),
    KEY `ix_clinical_audit_entity` (`entity`, `entity_id`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS `pregnancy_episodes` (
    `id` INT NOT NULL AUTO_INCREMENT,
    `anchor_record_id` INT NOT NULL,
    `status` VARCHAR(12) NOT NULL DEFAULT 'ACTIVE',
    `lmp` DATE NULL,
    `edd` DATE NULL,
    `gravida` INT NULL,
    `para` INT NULL,
    `obstetric_history` VARCHAR(1000) NULL,
    `high_risk` TINYINT(1) NOT NULL DEFAULT 0,
    `risk_notes` VARCHAR(1000) NULL,
    `outcome` VARCHAR(30) NULL,
    `outcome_date` DATE NULL,
    `outcome_place` VARCHAR(100) NULL,
    `attended_by` VARCHAR(100) NULL,
    `outcome_notes` VARCHAR(1000) NULL,
    `created_at` DATETIME NOT NULL,
    `created_by` VARCHAR(50) NULL,
    `updated_at` DATETIME NOT NULL,
    `updated_by` VARCHAR(50) NULL,
    PRIMARY KEY (`id`),
    KEY `ix_pregnancy_episodes_anchor` (`anchor_record_id`),
    KEY `ix_pregnancy_episodes_status` (`status`),
    CONSTRAINT `fk_pregnancy_episodes_record` FOREIGN KEY (`anchor_record_id`) REFERENCES `patient_records` (`id`),
    CONSTRAINT `ck_pregnancy_episodes_gp` CHECK ((`gravida` IS NULL OR `gravida` BETWEEN 0 AND 30) AND (`para` IS NULL OR `para` BETWEEN 0 AND 30))
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;

CREATE TABLE IF NOT EXISTS `prenatal_visits` (
    `id` INT NOT NULL AUTO_INCREMENT,
    `episode_id` INT NOT NULL,
    `patient_record_id` INT NULL,
    `visit_date` DATE NOT NULL,
    `ga_weeks` INT NULL,
    `ga_days` INT NULL,
    `blood_pressure` VARCHAR(10) NULL,
    `weight_kg` DECIMAL(5,1) NULL,
    `fundal_height_cm` DECIMAL(4,1) NULL,
    `fetal_heart_rate` INT NULL,
    `findings` VARCHAR(1000) NULL,
    `care_given` VARCHAR(1000) NULL,
    `next_visit_date` DATE NULL,
    `created_at` DATETIME NOT NULL,
    `created_by` VARCHAR(50) NULL,
    `updated_at` DATETIME NOT NULL,
    `updated_by` VARCHAR(50) NULL,
    PRIMARY KEY (`id`),
    UNIQUE KEY `ux_prenatal_visits_episode_date` (`episode_id`, `visit_date`),
    KEY `ix_prenatal_visits_record` (`patient_record_id`),
    KEY `ix_prenatal_visits_next` (`next_visit_date`),
    CONSTRAINT `fk_prenatal_visits_episode` FOREIGN KEY (`episode_id`) REFERENCES `pregnancy_episodes` (`id`),
    CONSTRAINT `fk_prenatal_visits_record` FOREIGN KEY (`patient_record_id`) REFERENCES `patient_records` (`id`)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
