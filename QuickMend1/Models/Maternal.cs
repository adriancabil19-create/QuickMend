namespace QuickMend1.Models
{
    // Prenatal care. A pregnancy is tied to the patient through the visit
    // record where it was first registered (AnchorRecordId); the patient's
    // other visits are found with the same identity rule as patient search
    // (last name + first name + birthday). No clinical values are computed
    // or judged by the system: risk, gestational age and next visit are
    // entered by staff.
    public class PregnancyEpisode
    {
        public int Id { get; set; }
        public int AnchorRecordId { get; set; }
        public string Status { get; set; } = "ACTIVE";    // ACTIVE, DELIVERED, ENDED, TRANSFERRED
        public DateTime? Lmp { get; set; }                 // last menstrual period, as reported
        public DateTime? Edd { get; set; }                 // expected delivery date, as entered by staff
        public int? Gravida { get; set; }
        public int? Para { get; set; }
        public string? ObstetricHistory { get; set; }      // previous pregnancies, as written by staff
        public bool HighRisk { get; set; }                 // set by staff, never by the system
        public string? RiskNotes { get; set; }
        public string? Outcome { get; set; }
        public DateTime? OutcomeDate { get; set; }
        public string? OutcomePlace { get; set; }
        public string? AttendedBy { get; set; }
        public string? OutcomeNotes { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }

    public class PrenatalVisit
    {
        public int Id { get; set; }
        public int EpisodeId { get; set; }
        public int? PatientRecordId { get; set; }          // that day's visit record, when there is one
        public DateTime VisitDate { get; set; }
        public int? GaWeeks { get; set; }                  // age of gestation as assessed by staff
        public int? GaDays { get; set; }
        public string? BloodPressure { get; set; }
        public decimal? WeightKg { get; set; }
        public decimal? FundalHeightCm { get; set; }
        public int? FetalHeartRate { get; set; }
        public string? Findings { get; set; }
        public string? CareGiven { get; set; }
        public DateTime? NextVisitDate { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }

    // Shared change history for the health-program modules: the row as it
    // was before each edit, close or reopen.
    public class ClinicalAudit
    {
        public long Id { get; set; }
        public string Entity { get; set; } = "";
        public long EntityId { get; set; }
        public string Action { get; set; } = "";
        public string? By { get; set; }
        public DateTime At { get; set; }
        public string? Reason { get; set; }
        public string? Before { get; set; }
    }
}
