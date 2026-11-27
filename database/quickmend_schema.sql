-- QuickMend queueing schema
-- Run with: mysql -u root -p < schema.sql

CREATE DATABASE IF NOT EXISTS quickmend
    CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;

USE quickmend;

-- Every walk-in / online ticket ever issued lives here.
CREATE TABLE IF NOT EXISTS queue_tickets (
    id INT AUTO_INCREMENT PRIMARY KEY,
    queue_num VARCHAR(10) NOT NULL,
    ticket_type ENUM('Walk-in', 'Online') NOT NULL,
    patient_name VARCHAR(150) NOT NULL,
    patient_category ENUM('Regular', 'Senior Citizen', 'PWD', 'Pregnant') NOT NULL DEFAULT 'Regular',
    -- Walk-in: WAITING -> SERVED | NO_SHOW | CANCELLED
    -- Online:  PENDING -> CONFIRMED | DECLINED; CONFIRMED -> WAITING (checked in) -> SERVED
    status VARCHAR(16) NOT NULL DEFAULT 'WAITING',
    service_date DATE NOT NULL,
    preferred_date DATE NULL,
    preferred_time TIME NULL,             -- no longer used (old tickets only)
    scheduled_time TIME NULL,             -- online: appointment time set by the receptionist
    created_at DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
    served_at DATETIME NULL,
    status_updated_at DATETIME NULL,
    status_updated_by VARCHAR(50) NULL,
    status_note VARCHAR(255) NULL,
    queued_at DATETIME NULL,              -- when the patient took their place in line
    priority_verified TINYINT(1) NOT NULL DEFAULT 0,  -- priority counts only once staff verify the ID
    priority_verified_by VARCHAR(50) NULL,
    room VARCHAR(30) NULL,                -- consultation room the patient was called to
    consult_done_at DATETIME NULL,        -- doctor pressed Done (or next patient called to the room)
    UNIQUE KEY uq_ticket_per_day (service_date, queue_num)
);

-- Consultation rooms (names from the Clinic:Rooms setting). is_ready = the
-- doctor said they are free; current_ticket_id = patient now in the room.
CREATE TABLE IF NOT EXISTS consult_rooms (
    name VARCHAR(30) NOT NULL PRIMARY KEY,
    is_ready TINYINT(1) NOT NULL DEFAULT 1,
    ready_since DATETIME NULL,
    ready_by VARCHAR(50) NULL,
    current_ticket_id INT NULL
);

-- Insert-only history of every queue change (who, when, why, old/new time).
CREATE TABLE IF NOT EXISTS queue_ticket_events (
    id BIGINT AUTO_INCREMENT PRIMARY KEY,
    ticket_id INT NOT NULL,
    queue_num VARCHAR(10) NOT NULL,
    service_date DATE NOT NULL,
    action VARCHAR(32) NOT NULL,
    from_status VARCHAR(16) NULL,
    to_status VARCHAR(16) NULL,
    old_time TIME NULL,
    new_time TIME NULL,
    note VARCHAR(255) NULL,
    by_user VARCHAR(50) NULL,
    at DATETIME NOT NULL,
    KEY ix_queue_ticket_events_ticket (ticket_id)
);

-- One row per (day, ticket type). last_number is incremented atomically
-- via "INSERT ... ON DUPLICATE KEY UPDATE", which MySQL executes under a
-- row lock — this is what guarantees two simultaneous requests can never
-- be handed the same ticket number, even from two different PCs.
CREATE TABLE IF NOT EXISTS daily_counters (
    service_date DATE NOT NULL,
    ticket_type ENUM('Walk-in', 'Online') NOT NULL,
    last_number INT NOT NULL DEFAULT 0,
    PRIMARY KEY (service_date, ticket_type)
);

USE quickmend;

CREATE TABLE IF NOT EXISTS patient_records (
    id INT AUTO_INCREMENT PRIMARY KEY,
    case_no VARCHAR(50) NULL,
    queue_num VARCHAR(10) NULL,
    service_date DATE NOT NULL,
    form_type VARCHAR(50) NOT NULL,
    patient_type VARCHAR(30) NULL,
    last_name VARCHAR(100) NULL,
    first_name VARCHAR(100) NULL,
    middle_name VARCHAR(100) NULL,
    gender VARCHAR(20) NULL,
    age VARCHAR(10) NULL,
    contact VARCHAR(30) NULL,
    address VARCHAR(255) NULL,
    bday VARCHAR(20) NULL,
    blood_pressure VARCHAR(20) NULL,
    temperature VARCHAR(20) NULL,
    heart_rate VARCHAR(20) NULL,
    weight VARCHAR(20) NULL,
    height VARCHAR(20) NULL,
    chief_complaint TEXT NULL,
    diagnosis TEXT NULL,
    form_data LONGTEXT NULL,
    created_at DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
    updated_at DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP,
    is_deleted TINYINT(1) NOT NULL DEFAULT 0,
    deleted_at DATETIME NULL,
    deleted_by VARCHAR(50) NULL,
    deleted_reason VARCHAR(255) NULL,
    updated_by VARCHAR(50) NULL,
    UNIQUE KEY uq_case_per_day (service_date, case_no)
);

-- One row per save/delete of a patient record, holding the record as it was before.
CREATE TABLE IF NOT EXISTS patient_record_audit (
    id BIGINT AUTO_INCREMENT PRIMARY KEY,
    record_id INT NOT NULL,
    action VARCHAR(16) NOT NULL,
    by_user VARCHAR(50) NULL,
    at DATETIME NOT NULL,
    reason VARCHAR(255) NULL,
    before_json LONGTEXT NULL,
    KEY ix_patient_record_audit_record (record_id)
);


USE quickmend;

CREATE TABLE IF NOT EXISTS staff_users (
    id INT AUTO_INCREMENT PRIMARY KEY,
    username VARCHAR(50) NOT NULL,
    password_hash VARCHAR(255) NOT NULL,
    full_name VARCHAR(150) NULL,
    role VARCHAR(20) NOT NULL,            -- Admin, Receptionist, Nurse, Doctor or Kiosk
    is_active TINYINT(1) NOT NULL DEFAULT 1,
    created_at DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
    security_stamp VARCHAR(64) NULL,      -- changes on password reset; old sessions end
    UNIQUE KEY uq_username (username)
);