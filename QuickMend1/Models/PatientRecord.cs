

namespace QuickMend1.Models
{
    // Mirrors patient_records. One row per patient visit (per day).
    // Created automatically when a patient registers (walk-in or online);
    // the hospital case number is typed in later by the nurse/doctor, so
    // CaseNo can be empty until then.
    public class PatientRecord
    {
        public int Id { get; set; }
        public string? CaseNo { get; set; }          // editable, assigned by the hospital
        public string? QueueNum { get; set; }        // e.g. W-01 / ON-03, set at registration
        public DateTime ServiceDate { get; set; }
        public string FormType { get; set; } = "";
        public string? PatientType { get; set; }     // Regular / Senior Citizen / PWD / Pregnant
        public string? LastName { get; set; }
        public string? FirstName { get; set; }
        public string? MiddleName { get; set; }
        public string? Gender { get; set; }
        public string? Age { get; set; }
        public string? Contact { get; set; }
        public string? Address { get; set; }
        public string? Bday { get; set; }

        // Vital Signs (Medical Examination form / profile) - editable by nurse and doctor
        public string? BloodPressure { get; set; }
        public string? Temperature { get; set; }
        public string? HeartRate { get; set; }
        public string? Weight { get; set; }
        public string? Height { get; set; }

        // Medical Assessment (Medical Examination form / profile) - editable by nurse and doctor
        public string? ChiefComplaint { get; set; }  // starts as the "Reason for Visit" from registration
        public string? Diagnosis { get; set; }       // Diagnosis / Recommendations

        // Everything typed into the Case Investigation / Medical Exam / Pedia /
        // Child Health forms. JSON object: { "Case Investigation": "[...]", ... }
        public string? FormData { get; set; }

        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        public bool IsDeleted { get; set; }
        public DateTime? DeletedAt { get; set; }
        public string? DeletedBy { get; set; }
        public string? DeletedReason { get; set; }
        public string? UpdatedBy { get; set; }
    }

    // One row per save or delete of a patient record, holding the record as
    // it was before the change, so an overwritten diagnosis can be traced.
    public class PatientRecordAudit
    {
        public long Id { get; set; }
        public int RecordId { get; set; }
        public string Action { get; set; } = "";
        public string? By { get; set; }
        public DateTime At { get; set; }
        public string? Reason { get; set; }
        public string? Before { get; set; }
    }
}