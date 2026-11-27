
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
    }
}