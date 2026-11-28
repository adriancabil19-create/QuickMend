namespace QuickMend1.Models
{
    // Child health: immunization and growth. The vaccine list is maintained
    // by the Admin from the schedule the health center actually follows; the
    // system does not contain or calculate a vaccine schedule. The next due
    // date of each dose is entered by staff.
    public class Vaccine
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";          // as the health center writes it, e.g. "BCG", "Pentavalent"
        public int DosesInSeries { get; set; } = 1;     // how many doses complete the series
        public string? Notes { get; set; }              // e.g. the schedule as the health center follows it
        public bool IsActive { get; set; } = true;
        public DateTime CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }

    public class ImmunizationDose
    {
        public int Id { get; set; }
        public int PatientRecordId { get; set; }        // the visit record (that day's when there is one)
        public int VaccineId { get; set; }
        public int DoseNumber { get; set; }
        public DateTime DateGiven { get; set; }
        public string? LotNo { get; set; }
        public string? Site { get; set; }               // e.g. left thigh
        public DateTime? NextDueDate { get; set; }      // set by staff
        public string? Notes { get; set; }
        public bool IsVoided { get; set; }              // entered by mistake (Admin, with reason)
        public string? VoidReason { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }

    // Dated measurements only; no growth standards are calculated.
    public class GrowthMeasurement
    {
        public int Id { get; set; }
        public int PatientRecordId { get; set; }
        public DateTime MeasuredOn { get; set; }
        public decimal? WeightKg { get; set; }
        public decimal? HeightCm { get; set; }          // length or height
        public decimal? HeadCm { get; set; }            // head circumference
        public decimal? MuacCm { get; set; }            // mid-upper arm circumference
        public string? Notes { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }
}
