
namespace QuickMend1.Models
{
    // One row per staff account. Role is one of: Admin, Receptionist,
    // Nurse, Doctor - checked by [Authorize(Roles = "...")] on the
    // controllers that should be restricted.
    public class StaffUser
    {
        public int Id { get; set; }
        public string Username { get; set; } = "";
        public string PasswordHash { get; set; } = "";
        public string? FullName { get; set; }
        public string Role { get; set; } = "Receptionist";
        public bool IsActive { get; set; } = true;
        public DateTime CreatedAt { get; set; }
    }
}