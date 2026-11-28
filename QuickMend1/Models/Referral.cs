namespace QuickMend1.Models
{
    // A referral of a patient to another facility, from a visit record.
    // Status: PENDING (sent, waiting for feedback) -> FEEDBACK (the receiving
    // facility's feedback was recorded) -> CLOSED (follow-up done), or
    // CANCELLED (not sent, with a reason). Urgency and all clinical text are
    // chosen/written by staff; the system does not decide them.
    public class Referral
    {
        public int Id { get; set; }
        public int PatientRecordId { get; set; }
        public DateTime ReferralDate { get; set; }
        public string ReceivingFacility { get; set; } = "";
        public string? FacilityAddress { get; set; }
        public string Urgency { get; set; } = "ROUTINE";    // ROUTINE, URGENT, EMERGENCY
        public string Reason { get; set; } = "";
        public string? ClinicalSummary { get; set; }        // findings, vitals, care given, as written by staff
        public string? TransportNotes { get; set; }
        public string Status { get; set; } = "PENDING";     // PENDING, FEEDBACK, CLOSED, CANCELLED
        public DateTime? FeedbackDate { get; set; }
        public string? FeedbackFrom { get; set; }           // who at the receiving facility
        public string? FeedbackNotes { get; set; }          // outcome as reported by the receiving facility
        public DateTime? ReturnVisitDate { get; set; }      // when the patient should come back here
        public string? CloseNote { get; set; }
        public string? CancelReason { get; set; }
        public string? RequestId { get; set; }              // a form sent twice is saved once
        public DateTime CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }
}
