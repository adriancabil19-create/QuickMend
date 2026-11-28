using Microsoft.EntityFrameworkCore;
using QuickMend1.Models;

namespace QuickMend1.Data
{
    public class ApplicationDbContext : DbContext
    {
        public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
            : base(options) { }

        public DbSet<QueueTicket> QueueTickets => Set<QueueTicket>();
        public DbSet<PatientRecord> PatientRecords => Set<PatientRecord>();
        public DbSet<StaffUser> StaffUsers => Set<StaffUser>();
        public DbSet<QueueTicketEvent> QueueTicketEvents => Set<QueueTicketEvent>();
        public DbSet<ConsultRoom> ConsultRooms => Set<ConsultRoom>();
        public DbSet<PatientRecordAudit> PatientRecordAudits => Set<PatientRecordAudit>();
        public DbSet<StaffDutyLog> StaffDutyLogs => Set<StaffDutyLog>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<QueueTicket>(e =>
            {
                e.ToTable("queue_tickets");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.QueueNum).HasColumnName("queue_num");
                e.Property(x => x.TicketType).HasColumnName("ticket_type");
                e.Property(x => x.PatientName).HasColumnName("patient_name");
                e.Property(x => x.PatientCategory).HasColumnName("patient_category");
                e.Property(x => x.Status).HasColumnName("status");
                e.Property(x => x.ServiceDate).HasColumnName("service_date").HasColumnType("date");
                e.Property(x => x.PreferredDate).HasColumnName("preferred_date").HasColumnType("date");
                e.Property(x => x.PreferredTime).HasColumnName("preferred_time");
                e.Property(x => x.ScheduledTime).HasColumnName("scheduled_time");
                e.Property(x => x.CreatedAt).HasColumnName("created_at");
                e.Property(x => x.ServedAt).HasColumnName("served_at");
                e.Property(x => x.StatusUpdatedAt).HasColumnName("status_updated_at");
                e.Property(x => x.StatusUpdatedBy).HasColumnName("status_updated_by").HasMaxLength(50);
                e.Property(x => x.StatusNote).HasColumnName("status_note").HasMaxLength(255);
                e.Property(x => x.Status).HasMaxLength(16);
                e.Property(x => x.QueuedAt).HasColumnName("queued_at");
                e.Property(x => x.PriorityVerified).HasColumnName("priority_verified");
                e.Property(x => x.PriorityVerifiedBy).HasColumnName("priority_verified_by").HasMaxLength(50);
                e.Property(x => x.Room).HasColumnName("room").HasMaxLength(30);
                e.Property(x => x.ConsultDoneAt).HasColumnName("consult_done_at");
            });

            modelBuilder.Entity<ConsultRoom>(e =>
            {
                e.ToTable("consult_rooms");
                e.HasKey(x => x.Name);
                e.Property(x => x.Name).HasColumnName("name").HasMaxLength(30);
                e.Property(x => x.IsReady).HasColumnName("is_ready");
                e.Property(x => x.ReadySince).HasColumnName("ready_since");
                e.Property(x => x.ReadyBy).HasColumnName("ready_by").HasMaxLength(50);
                e.Property(x => x.CurrentTicketId).HasColumnName("current_ticket_id");
            });

            modelBuilder.Entity<QueueTicketEvent>(e =>
            {
                e.ToTable("queue_ticket_events");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.TicketId).HasColumnName("ticket_id");
                e.Property(x => x.QueueNum).HasColumnName("queue_num").HasMaxLength(10);
                e.Property(x => x.ServiceDate).HasColumnName("service_date").HasColumnType("date");
                e.Property(x => x.Action).HasColumnName("action").HasMaxLength(32);
                e.Property(x => x.FromStatus).HasColumnName("from_status").HasMaxLength(16);
                e.Property(x => x.ToStatus).HasColumnName("to_status").HasMaxLength(16);
                e.Property(x => x.OldTime).HasColumnName("old_time");
                e.Property(x => x.NewTime).HasColumnName("new_time");
                e.Property(x => x.Note).HasColumnName("note").HasMaxLength(255);
                e.Property(x => x.By).HasColumnName("by_user").HasMaxLength(50);
                e.Property(x => x.At).HasColumnName("at");
                e.HasIndex(x => x.TicketId);
            });

            modelBuilder.Entity<StaffDutyLog>(e =>
            {
                e.ToTable("staff_duty_log");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.StaffUserId).HasColumnName("staff_user_id");
                e.Property(x => x.Username).HasColumnName("username").HasMaxLength(50);
                e.Property(x => x.FullName).HasColumnName("full_name").HasMaxLength(100);
                e.Property(x => x.Role).HasColumnName("role").HasMaxLength(20);
                e.Property(x => x.Room).HasColumnName("room").HasMaxLength(30);
                e.Property(x => x.IsIn).HasColumnName("is_in");
                e.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(40);
                e.Property(x => x.At).HasColumnName("at");
                e.Property(x => x.By).HasColumnName("by_user").HasMaxLength(50);
                e.HasIndex(x => x.At);
            });

            modelBuilder.Entity<PatientRecordAudit>(e =>
            {
                e.ToTable("patient_record_audit");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.RecordId).HasColumnName("record_id");
                e.Property(x => x.Action).HasColumnName("action").HasMaxLength(16);
                e.Property(x => x.By).HasColumnName("by_user").HasMaxLength(50);
                e.Property(x => x.At).HasColumnName("at");
                e.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(255);
                e.Property(x => x.Before).HasColumnName("before_json").HasColumnType("longtext");
                e.HasIndex(x => x.RecordId);
            });

            modelBuilder.Entity<PatientRecord>(e =>
            {
                e.ToTable("patient_records");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.CaseNo).HasColumnName("case_no");
                e.Property(x => x.QueueNum).HasColumnName("queue_num");
                e.Property(x => x.ServiceDate).HasColumnName("service_date").HasColumnType("date");
                e.Property(x => x.FormType).HasColumnName("form_type");
                e.Property(x => x.PatientType).HasColumnName("patient_type");
                e.Property(x => x.BloodPressure).HasColumnName("blood_pressure");
                e.Property(x => x.Temperature).HasColumnName("temperature");
                e.Property(x => x.HeartRate).HasColumnName("heart_rate");
                e.Property(x => x.Weight).HasColumnName("weight");
                e.Property(x => x.Height).HasColumnName("height");
                e.Property(x => x.ChiefComplaint).HasColumnName("chief_complaint");
                e.Property(x => x.Diagnosis).HasColumnName("diagnosis");
                e.Property(x => x.LastName).HasColumnName("last_name");
                e.Property(x => x.FirstName).HasColumnName("first_name");
                e.Property(x => x.MiddleName).HasColumnName("middle_name");
                e.Property(x => x.Gender).HasColumnName("gender");
                e.Property(x => x.Age).HasColumnName("age");
                e.Property(x => x.Contact).HasColumnName("contact");
                e.Property(x => x.Address).HasColumnName("address");
                e.Property(x => x.Bday).HasColumnName("bday");
                e.Property(x => x.FormData).HasColumnName("form_data").HasColumnType("longtext");
                e.Property(x => x.CreatedAt).HasColumnName("created_at");
                e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
                e.Property(x => x.IsDeleted).HasColumnName("is_deleted");
                e.Property(x => x.DeletedAt).HasColumnName("deleted_at");
                e.Property(x => x.DeletedBy).HasColumnName("deleted_by");
                e.Property(x => x.DeletedReason).HasColumnName("deleted_reason").HasMaxLength(255);
                e.Property(x => x.UpdatedBy).HasColumnName("updated_by").HasMaxLength(50);
                e.HasIndex(x => new { x.ServiceDate, x.CaseNo }).IsUnique();
                e.HasQueryFilter(x => !x.IsDeleted);
            });

            // NEW: staff accounts used for real, server-verified login
            // (replaces the hardcoded admin/admin123 check that used to
            // live entirely in the browser).
            modelBuilder.Entity<StaffUser>(e =>
            {
                e.ToTable("staff_users");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.Username).HasColumnName("username");
                e.Property(x => x.PasswordHash).HasColumnName("password_hash");
                e.Property(x => x.FullName).HasColumnName("full_name");
                e.Property(x => x.Role).HasColumnName("role");
                e.Property(x => x.IsActive).HasColumnName("is_active");
                e.Property(x => x.CreatedAt).HasColumnName("created_at");
                e.Property(x => x.SecurityStamp).HasColumnName("security_stamp").HasMaxLength(64);
                e.Property(x => x.AssignedRoom).HasColumnName("assigned_room").HasMaxLength(30);
                e.Property(x => x.OnDuty).HasColumnName("on_duty");
                e.Property(x => x.OnDutySince).HasColumnName("on_duty_since");
                e.HasIndex(x => x.Username).IsUnique();
            });
        }
    }
}