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
    UNIQUE KEY uq_ticket_per_day (service_date, queue_num)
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
    UNIQUE KEY uq_case_per_day (service_date, case_no)
);


USE quickmend;

CREATE TABLE IF NOT EXISTS staff_users (
    id INT AUTO_INCREMENT PRIMARY KEY,
    username VARCHAR(50) NOT NULL,
    password_hash VARCHAR(255) NOT NULL,
    full_name VARCHAR(150) NULL,
    role ENUM('Admin', 'Receptionist', 'Nurse', 'Doctor') NOT NULL,
    is_active TINYINT(1) NOT NULL DEFAULT 1,
    created_at DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
    UNIQUE KEY uq_username (username)
);