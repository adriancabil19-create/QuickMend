namespace QuickMend1.Models
{
    // NCD monitoring (hypertension, diabetes). Monitoring a condition is not
    // a diagnosis: only a doctor's assessment sets CONFIRMED or RULED_OUT,
    // and readings are stored as measured, never classified by the system.
    public class NcdCondition
    {
        public int Id { get; set; }
        public int AnchorRecordId { get; set; }             // visit record where monitoring started
        public string Condition { get; set; } = "";         // HYPERTENSION, DIABETES
        public string Status { get; set; } = "MONITORING";  // MONITORING, CONFIRMED, RULED_OUT, INACTIVE
        public string? AssessmentNote { get; set; }         // the doctor's note for confirm / rule out
        public string? AssessedBy { get; set; }
        public DateTime? AssessedAt { get; set; }
        public string? History { get; set; }                // relevant history, as written by staff
        public string? CurrentMedicines { get; set; }       // as reported/recorded by staff
        public DateTime? NextFollowUp { get; set; }         // set by staff
        public string ReferralStatus { get; set; } = "NONE"; // NONE, REFERRED, SEEN
        public string? ReferralNote { get; set; }
        public string? InactiveReason { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }

    public class NcdReading
    {
        public int Id { get; set; }
        public int PatientRecordId { get; set; }
        public DateTime MeasuredAt { get; set; }
        public string Kind { get; set; } = "";              // BP, GLUCOSE
        public int? Systolic { get; set; }
        public int? Diastolic { get; set; }
        public int? Pulse { get; set; }
        public decimal? Glucose { get; set; }
        public string? GlucoseUnit { get; set; }            // mg/dL, mmol/L
        public string? GlucoseContext { get; set; }         // FASTING, RANDOM, POST_MEAL
        public string? Notes { get; set; }
        public bool IsVoided { get; set; }
        public string? VoidReason { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }
}
