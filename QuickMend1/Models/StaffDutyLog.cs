namespace QuickMend1.Models
{
    // Insert-only record of every doctor/nurse Time in and Time out (and the
    // automatic Outs: signing out, deactivation, room change). The Admin's
    // "Time in records" report is built from these rows.
    public class StaffDutyLog
    {
        public long Id { get; set; }
        public int StaffUserId { get; set; }
        public string Username { get; set; } = "";
        public string? FullName { get; set; }
        public string Role { get; set; } = "";
        public string? Room { get; set; }
        public bool IsIn { get; set; }              // true = Time in, false = Out
        public string Reason { get; set; } = "";    // "Time in", "Time out", "Signed out", ...
        public DateTime At { get; set; }
        public string? By { get; set; }             // who caused it (the person or the Admin)
    }
}
