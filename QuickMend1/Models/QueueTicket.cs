
namespace QuickMend1.Models
{
    // Mirrors the queue_tickets table. One row = one walk-in or online ticket.
    public class QueueTicket
    {
        public int Id { get; set; }
        public string QueueNum { get; set; } = "";
        public string TicketType { get; set; } = "";       // "Walk-in" or "Online"
        public string PatientName { get; set; } = "";
        public string PatientCategory { get; set; } = "Regular"; // Regular / Senior Citizen / PWD / Pregnant
        public string Status { get; set; } = "WAITING";    // PENDING, CONFIRMED, WAITING, SERVED, NO_SHOW, CANCELLED or DECLINED
        public DateTime ServiceDate { get; set; }
        public DateTime? PreferredDate { get; set; }
        public TimeSpan? PreferredTime { get; set; }        // no longer used (old tickets only)
        public TimeSpan? ScheduledTime { get; set; }        // online: appointment time set by the receptionist
        public DateTime CreatedAt { get; set; }
        public DateTime? ServedAt { get; set; }

        // Who last changed the status, when, and why (e.g. cancel reason).
        public DateTime? StatusUpdatedAt { get; set; }
        public string? StatusUpdatedBy { get; set; }
        public string? StatusNote { get; set; }

        // When the patient took their place in line (walk-in registration,
        // online check-in or re-queue). Status changes such as an undone
        // call never move it, so a patient cannot lose or gain a place by
        // accident. Null on tickets created before this column existed.
        public DateTime? QueuedAt { get; set; }

        // Senior Citizen / PWD / Pregnant is only a claim until the
        // receptionist has seen the ID or the patient; unverified claims
        // queue as Regular.
        public bool PriorityVerified { get; set; }
        public string? PriorityVerifiedBy { get; set; }
    }

    // Insert-only history of every queue change: who, when, why, and the
    // old/new appointment time. The ticket row only holds the latest state.
    public class QueueTicketEvent
    {
        public long Id { get; set; }
        public int TicketId { get; set; }
        public string QueueNum { get; set; } = "";
        public DateTime ServiceDate { get; set; }
        public string Action { get; set; } = "";
        public string? FromStatus { get; set; }
        public string? ToStatus { get; set; }
        public TimeSpan? OldTime { get; set; }
        public TimeSpan? NewTime { get; set; }
        public string? Note { get; set; }
        public string? By { get; set; }
        public DateTime At { get; set; }
    }
}