
namespace QuickMend1.Models
{
    // One row per staff account. Role is one of: Admin, Receptionist,
    // Nurse, Doctor, Kiosk - checked by [Authorize(Roles = "...")] on the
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

        // Changes on every password reset; sessions signed in with an older
        // stamp are signed out on their next request.
        public string? SecurityStamp { get; set; }

        // Doctor/Nurse only: the consultation room the Admin assigned. They
        // see and manage only this room. A doctor and a nurse assisting them
        // share the same room. A new name creates that room.
        public string? AssignedRoom { get; set; }

        // Doctor/Nurse: "In" (on duty in their room) or "Out". A room whose
        // assigned doctors/nurses are all Out gets no patients. Signing out
        // also sets Out.
        public bool OnDuty { get; set; }
        public DateTime? OnDutySince { get; set; }
    }
}