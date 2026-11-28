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
        public DbSet<Medicine> Medicines => Set<Medicine>();
        public DbSet<MedicineBatch> MedicineBatches => Set<MedicineBatch>();
        public DbSet<InventoryTransaction> InventoryTransactions => Set<InventoryTransaction>();
        public DbSet<PregnancyEpisode> PregnancyEpisodes => Set<PregnancyEpisode>();
        public DbSet<PrenatalVisit> PrenatalVisits => Set<PrenatalVisit>();
        public DbSet<ClinicalAudit> ClinicalAudits => Set<ClinicalAudit>();
        public DbSet<Vaccine> Vaccines => Set<Vaccine>();
        public DbSet<ImmunizationDose> ImmunizationDoses => Set<ImmunizationDose>();
        public DbSet<GrowthMeasurement> GrowthMeasurements => Set<GrowthMeasurement>();
        public DbSet<NcdCondition> NcdConditions => Set<NcdCondition>();
        public DbSet<NcdReading> NcdReadings => Set<NcdReading>();
        public DbSet<Referral> Referrals => Set<Referral>();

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

            // Medicine inventory (same definitions as database/inventory_module.sql).
            modelBuilder.Entity<Medicine>(e =>
            {
                e.ToTable("medicines", t => t.HasCheckConstraint("ck_medicines_reorder", "`reorder_level` >= 0"));
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.Name).HasColumnName("name").HasMaxLength(100);
                e.Property(x => x.Brand).HasColumnName("brand").HasMaxLength(100);
                e.Property(x => x.Form).HasColumnName("form").HasMaxLength(30);
                e.Property(x => x.Strength).HasColumnName("strength").HasMaxLength(50);
                e.Property(x => x.Unit).HasColumnName("unit").HasMaxLength(30);
                e.Property(x => x.ReorderLevel).HasColumnName("reorder_level");
                e.Property(x => x.IsActive).HasColumnName("is_active");
                e.Property(x => x.CreatedAt).HasColumnName("created_at");
                e.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(50);
                e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
                e.Property(x => x.UpdatedBy).HasColumnName("updated_by").HasMaxLength(50);
                e.HasIndex(x => new { x.Name, x.Form, x.Strength }).IsUnique().HasDatabaseName("ux_medicines_name_form_strength");
            });
            modelBuilder.Entity<MedicineBatch>(e =>
            {
                e.ToTable("medicine_batches", t => t.HasCheckConstraint("ck_medicine_batches_qty", "`quantity_on_hand` >= 0"));
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.MedicineId).HasColumnName("medicine_id");
                e.Property(x => x.LotNo).HasColumnName("lot_no").HasMaxLength(50);
                e.Property(x => x.ExpiryDate).HasColumnName("expiry_date").HasColumnType("date");
                e.Property(x => x.Source).HasColumnName("source").HasMaxLength(100);
                e.Property(x => x.ReceivedDate).HasColumnName("received_date").HasColumnType("date");
                e.Property(x => x.QuantityOnHand).HasColumnName("quantity_on_hand");
                e.Property(x => x.CreatedAt).HasColumnName("created_at");
                e.HasOne<Medicine>().WithMany().HasForeignKey(x => x.MedicineId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_medicine_batches_medicine");
                e.HasIndex(x => new { x.MedicineId, x.ExpiryDate }).HasDatabaseName("ix_medicine_batches_medicine_expiry");
            });
            modelBuilder.Entity<InventoryTransaction>(e =>
            {
                e.ToTable("inventory_transactions");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.MedicineId).HasColumnName("medicine_id");
                e.Property(x => x.BatchId).HasColumnName("batch_id");
                e.Property(x => x.Type).HasColumnName("type").HasMaxLength(16);
                e.Property(x => x.QuantityChange).HasColumnName("quantity_change");
                e.Property(x => x.BalanceAfter).HasColumnName("balance_after");
                e.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(255);
                e.Property(x => x.PatientRecordId).HasColumnName("patient_record_id");
                e.Property(x => x.Note).HasColumnName("note").HasMaxLength(255);
                e.Property(x => x.ReversesId).HasColumnName("reverses_id");
                e.Property(x => x.RequestId).HasColumnName("request_id").HasMaxLength(36);
                e.Property(x => x.At).HasColumnName("at");
                e.Property(x => x.By).HasColumnName("by_user").HasMaxLength(50);
                e.HasOne<Medicine>().WithMany().HasForeignKey(x => x.MedicineId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_inventory_tx_medicine");
                e.HasOne<MedicineBatch>().WithMany().HasForeignKey(x => x.BatchId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_inventory_tx_batch");
                e.HasIndex(x => x.RequestId).IsUnique().HasDatabaseName("ux_inventory_tx_request");
                e.HasIndex(x => x.ReversesId).IsUnique().HasDatabaseName("ux_inventory_tx_reverses");
                e.HasIndex(x => x.PatientRecordId).HasDatabaseName("ix_inventory_tx_patient");
                e.HasIndex(x => new { x.MedicineId, x.At }).HasDatabaseName("ix_inventory_tx_medicine_at");
                e.HasIndex(x => x.At).HasDatabaseName("ix_inventory_tx_at");
            });

            // Prenatal care (same definitions as database/maternal_module.sql).
            modelBuilder.Entity<ClinicalAudit>(e =>
            {
                e.ToTable("clinical_audit");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.Entity).HasColumnName("entity").HasMaxLength(40);
                e.Property(x => x.EntityId).HasColumnName("entity_id");
                e.Property(x => x.Action).HasColumnName("action").HasMaxLength(20);
                e.Property(x => x.By).HasColumnName("by_user").HasMaxLength(50);
                e.Property(x => x.At).HasColumnName("at");
                e.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(255);
                e.Property(x => x.Before).HasColumnName("before_json").HasColumnType("longtext");
                e.HasIndex(x => new { x.Entity, x.EntityId }).HasDatabaseName("ix_clinical_audit_entity");
            });
            modelBuilder.Entity<PregnancyEpisode>(e =>
            {
                e.ToTable("pregnancy_episodes", t => t.HasCheckConstraint("ck_pregnancy_episodes_gp",
                    "(`gravida` IS NULL OR `gravida` BETWEEN 0 AND 30) AND (`para` IS NULL OR `para` BETWEEN 0 AND 30)"));
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.AnchorRecordId).HasColumnName("anchor_record_id");
                e.Property(x => x.Status).HasColumnName("status").HasMaxLength(12);
                e.Property(x => x.Lmp).HasColumnName("lmp").HasColumnType("date");
                e.Property(x => x.Edd).HasColumnName("edd").HasColumnType("date");
                e.Property(x => x.Gravida).HasColumnName("gravida");
                e.Property(x => x.Para).HasColumnName("para");
                e.Property(x => x.ObstetricHistory).HasColumnName("obstetric_history").HasMaxLength(1000);
                e.Property(x => x.HighRisk).HasColumnName("high_risk");
                e.Property(x => x.RiskNotes).HasColumnName("risk_notes").HasMaxLength(1000);
                e.Property(x => x.Outcome).HasColumnName("outcome").HasMaxLength(30);
                e.Property(x => x.OutcomeDate).HasColumnName("outcome_date").HasColumnType("date");
                e.Property(x => x.OutcomePlace).HasColumnName("outcome_place").HasMaxLength(100);
                e.Property(x => x.AttendedBy).HasColumnName("attended_by").HasMaxLength(100);
                e.Property(x => x.OutcomeNotes).HasColumnName("outcome_notes").HasMaxLength(1000);
                e.Property(x => x.CreatedAt).HasColumnName("created_at");
                e.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(50);
                e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
                e.Property(x => x.UpdatedBy).HasColumnName("updated_by").HasMaxLength(50);
                e.HasOne<PatientRecord>().WithMany().HasForeignKey(x => x.AnchorRecordId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_pregnancy_episodes_record");
                e.HasIndex(x => x.AnchorRecordId).HasDatabaseName("ix_pregnancy_episodes_anchor");
                e.HasIndex(x => x.Status).HasDatabaseName("ix_pregnancy_episodes_status");
            });
            modelBuilder.Entity<PrenatalVisit>(e =>
            {
                e.ToTable("prenatal_visits");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.EpisodeId).HasColumnName("episode_id");
                e.Property(x => x.PatientRecordId).HasColumnName("patient_record_id");
                e.Property(x => x.VisitDate).HasColumnName("visit_date").HasColumnType("date");
                e.Property(x => x.GaWeeks).HasColumnName("ga_weeks");
                e.Property(x => x.GaDays).HasColumnName("ga_days");
                e.Property(x => x.BloodPressure).HasColumnName("blood_pressure").HasMaxLength(10);
                e.Property(x => x.WeightKg).HasColumnName("weight_kg").HasColumnType("decimal(5,1)");
                e.Property(x => x.FundalHeightCm).HasColumnName("fundal_height_cm").HasColumnType("decimal(4,1)");
                e.Property(x => x.FetalHeartRate).HasColumnName("fetal_heart_rate");
                e.Property(x => x.Findings).HasColumnName("findings").HasMaxLength(1000);
                e.Property(x => x.CareGiven).HasColumnName("care_given").HasMaxLength(1000);
                e.Property(x => x.NextVisitDate).HasColumnName("next_visit_date").HasColumnType("date");
                e.Property(x => x.CreatedAt).HasColumnName("created_at");
                e.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(50);
                e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
                e.Property(x => x.UpdatedBy).HasColumnName("updated_by").HasMaxLength(50);
                e.HasOne<PregnancyEpisode>().WithMany().HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_prenatal_visits_episode");
                e.HasOne<PatientRecord>().WithMany().HasForeignKey(x => x.PatientRecordId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_prenatal_visits_record");
                e.HasIndex(x => new { x.EpisodeId, x.VisitDate }).IsUnique().HasDatabaseName("ux_prenatal_visits_episode_date");
                e.HasIndex(x => x.PatientRecordId).HasDatabaseName("ix_prenatal_visits_record");
                e.HasIndex(x => x.NextVisitDate).HasDatabaseName("ix_prenatal_visits_next");
            });

            // Child health (same definitions as database/immunization_module.sql).
            modelBuilder.Entity<Vaccine>(e =>
            {
                e.ToTable("vaccines", t => t.HasCheckConstraint("ck_vaccines_doses", "`doses_in_series` BETWEEN 1 AND 10"));
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.Name).HasColumnName("name").HasMaxLength(60);
                e.Property(x => x.DosesInSeries).HasColumnName("doses_in_series");
                e.Property(x => x.Notes).HasColumnName("notes").HasMaxLength(500);
                e.Property(x => x.IsActive).HasColumnName("is_active");
                e.Property(x => x.CreatedAt).HasColumnName("created_at");
                e.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(50);
                e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
                e.Property(x => x.UpdatedBy).HasColumnName("updated_by").HasMaxLength(50);
                e.HasIndex(x => x.Name).IsUnique().HasDatabaseName("ux_vaccines_name");
            });
            modelBuilder.Entity<ImmunizationDose>(e =>
            {
                e.ToTable("immunization_doses", t => t.HasCheckConstraint("ck_immunization_doses_dose", "`dose_number` BETWEEN 1 AND 10"));
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.PatientRecordId).HasColumnName("patient_record_id");
                e.Property(x => x.VaccineId).HasColumnName("vaccine_id");
                e.Property(x => x.DoseNumber).HasColumnName("dose_number");
                e.Property(x => x.DateGiven).HasColumnName("date_given").HasColumnType("date");
                e.Property(x => x.LotNo).HasColumnName("lot_no").HasMaxLength(50);
                e.Property(x => x.Site).HasColumnName("site").HasMaxLength(30);
                e.Property(x => x.NextDueDate).HasColumnName("next_due_date").HasColumnType("date");
                e.Property(x => x.Notes).HasColumnName("notes").HasMaxLength(500);
                e.Property(x => x.IsVoided).HasColumnName("is_voided");
                e.Property(x => x.VoidReason).HasColumnName("void_reason").HasMaxLength(255);
                e.Property(x => x.CreatedAt).HasColumnName("created_at");
                e.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(50);
                e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
                e.Property(x => x.UpdatedBy).HasColumnName("updated_by").HasMaxLength(50);
                e.HasOne<PatientRecord>().WithMany().HasForeignKey(x => x.PatientRecordId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_immunization_doses_record");
                e.HasOne<Vaccine>().WithMany().HasForeignKey(x => x.VaccineId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_immunization_doses_vaccine");
                e.HasIndex(x => x.PatientRecordId).HasDatabaseName("ix_immunization_doses_record");
                e.HasIndex(x => x.NextDueDate).HasDatabaseName("ix_immunization_doses_next");
            });
            modelBuilder.Entity<GrowthMeasurement>(e =>
            {
                e.ToTable("growth_measurements");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.PatientRecordId).HasColumnName("patient_record_id");
                e.Property(x => x.MeasuredOn).HasColumnName("measured_on").HasColumnType("date");
                e.Property(x => x.WeightKg).HasColumnName("weight_kg").HasColumnType("decimal(5,2)");
                e.Property(x => x.HeightCm).HasColumnName("height_cm").HasColumnType("decimal(5,1)");
                e.Property(x => x.HeadCm).HasColumnName("head_cm").HasColumnType("decimal(4,1)");
                e.Property(x => x.MuacCm).HasColumnName("muac_cm").HasColumnType("decimal(4,1)");
                e.Property(x => x.Notes).HasColumnName("notes").HasMaxLength(500);
                e.Property(x => x.CreatedAt).HasColumnName("created_at");
                e.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(50);
                e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
                e.Property(x => x.UpdatedBy).HasColumnName("updated_by").HasMaxLength(50);
                e.HasOne<PatientRecord>().WithMany().HasForeignKey(x => x.PatientRecordId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_growth_measurements_record");
                e.HasIndex(x => x.PatientRecordId).HasDatabaseName("ix_growth_measurements_record");
            });

            // NCD monitoring (same definitions as database/ncd_module.sql).
            modelBuilder.Entity<NcdCondition>(e =>
            {
                e.ToTable("ncd_conditions");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.AnchorRecordId).HasColumnName("anchor_record_id");
                e.Property(x => x.Condition).HasColumnName("condition_code").HasMaxLength(20);
                e.Property(x => x.Status).HasColumnName("status").HasMaxLength(12);
                e.Property(x => x.AssessmentNote).HasColumnName("assessment_note").HasMaxLength(1000);
                e.Property(x => x.AssessedBy).HasColumnName("assessed_by").HasMaxLength(50);
                e.Property(x => x.AssessedAt).HasColumnName("assessed_at");
                e.Property(x => x.History).HasColumnName("history").HasMaxLength(1000);
                e.Property(x => x.CurrentMedicines).HasColumnName("current_medicines").HasMaxLength(1000);
                e.Property(x => x.NextFollowUp).HasColumnName("next_follow_up").HasColumnType("date");
                e.Property(x => x.ReferralStatus).HasColumnName("referral_status").HasMaxLength(10);
                e.Property(x => x.ReferralNote).HasColumnName("referral_note").HasMaxLength(500);
                e.Property(x => x.InactiveReason).HasColumnName("inactive_reason").HasMaxLength(255);
                e.Property(x => x.CreatedAt).HasColumnName("created_at");
                e.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(50);
                e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
                e.Property(x => x.UpdatedBy).HasColumnName("updated_by").HasMaxLength(50);
                e.HasOne<PatientRecord>().WithMany().HasForeignKey(x => x.AnchorRecordId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_ncd_conditions_record");
                e.HasIndex(x => x.AnchorRecordId).HasDatabaseName("ix_ncd_conditions_anchor");
                e.HasIndex(x => new { x.Condition, x.Status }).HasDatabaseName("ix_ncd_conditions_status");
                e.HasIndex(x => x.NextFollowUp).HasDatabaseName("ix_ncd_conditions_follow_up");
            });
            modelBuilder.Entity<NcdReading>(e =>
            {
                e.ToTable("ncd_readings");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.PatientRecordId).HasColumnName("patient_record_id");
                e.Property(x => x.MeasuredAt).HasColumnName("measured_at");
                e.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(10);
                e.Property(x => x.Systolic).HasColumnName("systolic");
                e.Property(x => x.Diastolic).HasColumnName("diastolic");
                e.Property(x => x.Pulse).HasColumnName("pulse");
                e.Property(x => x.Glucose).HasColumnName("glucose").HasColumnType("decimal(6,1)");
                e.Property(x => x.GlucoseUnit).HasColumnName("glucose_unit").HasMaxLength(10);
                e.Property(x => x.GlucoseContext).HasColumnName("glucose_context").HasMaxLength(12);
                e.Property(x => x.Notes).HasColumnName("notes").HasMaxLength(500);
                e.Property(x => x.IsVoided).HasColumnName("is_voided");
                e.Property(x => x.VoidReason).HasColumnName("void_reason").HasMaxLength(255);
                e.Property(x => x.CreatedAt).HasColumnName("created_at");
                e.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(50);
                e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
                e.Property(x => x.UpdatedBy).HasColumnName("updated_by").HasMaxLength(50);
                e.HasOne<PatientRecord>().WithMany().HasForeignKey(x => x.PatientRecordId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_ncd_readings_record");
                e.HasIndex(x => new { x.PatientRecordId, x.MeasuredAt }).HasDatabaseName("ix_ncd_readings_record");
            });

            // Referrals (same definition as database/referral_module.sql).
            modelBuilder.Entity<Referral>(e =>
            {
                e.ToTable("referrals");
                e.HasKey(x => x.Id);
                e.Property(x => x.Id).HasColumnName("id");
                e.Property(x => x.PatientRecordId).HasColumnName("patient_record_id");
                e.Property(x => x.ReferralDate).HasColumnName("referral_date").HasColumnType("date");
                e.Property(x => x.ReceivingFacility).HasColumnName("receiving_facility").HasMaxLength(150);
                e.Property(x => x.FacilityAddress).HasColumnName("facility_address").HasMaxLength(200);
                e.Property(x => x.Urgency).HasColumnName("urgency").HasMaxLength(10);
                e.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(500);
                e.Property(x => x.ClinicalSummary).HasColumnName("clinical_summary").HasMaxLength(2000);
                e.Property(x => x.TransportNotes).HasColumnName("transport_notes").HasMaxLength(500);
                e.Property(x => x.Status).HasColumnName("status").HasMaxLength(10);
                e.Property(x => x.FeedbackDate).HasColumnName("feedback_date").HasColumnType("date");
                e.Property(x => x.FeedbackFrom).HasColumnName("feedback_from").HasMaxLength(150);
                e.Property(x => x.FeedbackNotes).HasColumnName("feedback_notes").HasMaxLength(2000);
                e.Property(x => x.ReturnVisitDate).HasColumnName("return_visit_date").HasColumnType("date");
                e.Property(x => x.CloseNote).HasColumnName("close_note").HasMaxLength(500);
                e.Property(x => x.CancelReason).HasColumnName("cancel_reason").HasMaxLength(255);
                e.Property(x => x.RequestId).HasColumnName("request_id").HasMaxLength(36);
                e.Property(x => x.CreatedAt).HasColumnName("created_at");
                e.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(50);
                e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
                e.Property(x => x.UpdatedBy).HasColumnName("updated_by").HasMaxLength(50);
                e.HasOne<PatientRecord>().WithMany().HasForeignKey(x => x.PatientRecordId).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_referrals_record");
                e.HasIndex(x => x.RequestId).IsUnique().HasDatabaseName("ux_referrals_request");
                e.HasIndex(x => x.PatientRecordId).HasDatabaseName("ix_referrals_record");
                e.HasIndex(x => new { x.Status, x.ReferralDate }).HasDatabaseName("ix_referrals_status_date");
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