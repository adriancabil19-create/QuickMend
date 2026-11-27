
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
        public string Status { get; set; } = "WAITING";    // WAITING or SERVED
        public DateTime ServiceDate { get; set; }
        public DateTime? PreferredDate { get; set; }
        public TimeSpan? PreferredTime { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? ServedAt { get; set; }
    }
}