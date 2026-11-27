using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuickMend1.Data;
using QuickMend1.Models;
using System.Globalization;

namespace QuickMend1.Controllers
{
    // Nurse and Doctor access records; Admin can do everything. Receptionist
    // is deliberately NOT included here - they control the queue, not
    // patient records.
    [ApiController]
    [Route("api/records")]
    [Authorize(Roles = "Admin,Nurse,Doctor")]
    public class RecordsApiController : ControllerBase
    {
        private readonly ApplicationDbContext _db;

        public RecordsApiController(ApplicationDbContext db)
        {
            _db = db;
        }

        private const string CaseNoTakenMessage =
            "That Hospital Case No. is already used by another record on this date.";

        private static string? Clean(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private string? CurrentUser =>
            User.Identity?.Name is { } name ? (name.Length > 50 ? name[..50] : name) : null;

        // Snapshot of the record before a change, for the audit table.
        private void Audit(PatientRecord before, string action, string? reason = null)
        {
            _db.PatientRecordAudits.Add(new PatientRecordAudit
            {
                RecordId = before.Id,
                Action = action,
                By = CurrentUser,
                At = DateTime.Now,
                Reason = reason is { Length: > 255 } ? reason[..255] : reason,
                Before = System.Text.Json.JsonSerializer.Serialize(before)
            });
        }

        // The profile page sends back the UpdatedAt it loaded. If someone
        // else saved in between, the save is refused instead of silently
        // erasing their changes. Compared to the second (MySQL DATETIME).
        private static bool ChangedSince(PatientRecord record, DateTime? loadedUpdatedAt) =>
            loadedUpdatedAt.HasValue &&
            Math.Abs((record.UpdatedAt - loadedUpdatedAt.Value).TotalSeconds) >= 1;

        private const string ChangedByOtherMessage =
            "Someone else saved this patient's record after you opened it. Reload the record to see their changes, then enter yours again.";

        private static bool TryParseServiceDate(string? value, out DateTime date)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                date = DateTime.Today;
                return true;
            }

            return DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out date);
        }

        // ------------------------------------------------------------
        // POST /api/records
        // Used by the Case Investigation / Pedia / Child Health /
        // Medical Exam forms. Finds the patient's record by "id" (when the
        // form was opened from the patient's profile) or by case number,
        // and only overwrites the fields the form actually sent.
        // ------------------------------------------------------------
        public class UpsertRecordRequest
        {
            public int? Id { get; set; }
            public string? CaseNo { get; set; }
            public string? ServiceDate { get; set; }
            public string FormType { get; set; } = "";
            public string? LastName { get; set; }
            public string? FirstName { get; set; }
            public string? MiddleName { get; set; }
            public string? Gender { get; set; }
            public string? Age { get; set; }
            public string? Contact { get; set; }
            public string? Address { get; set; }
            public string? Bday { get; set; }

            // Medical Examination form
            public string? BloodPressure { get; set; }
            public string? Temperature { get; set; }
            public string? HeartRate { get; set; }
            public string? Weight { get; set; }
            public string? Height { get; set; }
            public string? ChiefComplaint { get; set; }
            public string? Diagnosis { get; set; }

            // Every field of the form that was saved (JSON array text)
            public string? FormData { get; set; }

            // UpdatedAt of the record when the form was opened (optional).
            public DateTime? ExpectedUpdatedAt { get; set; }
        }

        private const int MaxFormDataLength = 200_000;

        [HttpPost]
        public async Task<IActionResult> Upsert([FromBody] UpsertRecordRequest req)
        {
            var caseNo = Clean(req.CaseNo);
            if (!TryParseServiceDate(req.ServiceDate, out var date))
                return BadRequest(new { error = "Service date must use the yyyy-MM-dd format." });
            if (req.FormType is { Length: > 50 })
                return BadRequest(new { error = "Form type is too long." });
            if (req.FormData is { Length: > MaxFormDataLength })
                return BadRequest(new { error = "This form is too large to save." });

            PatientRecord? existing = null;
            if (req.Id.HasValue)
            {
                existing = await _db.PatientRecords.FirstOrDefaultAsync(r => r.Id == req.Id.Value);
                if (existing == null) return NotFound(new { error = "Patient record not found." });
                if (ChangedSince(existing, req.ExpectedUpdatedAt))
                    return Conflict(new { error = ChangedByOtherMessage, stale = true });
            }
            else
            {
                if (caseNo == null)
                    return BadRequest(new { error = "Enter the Hospital Case #, or open this form from the patient's profile." });
                existing = await _db.PatientRecords
                    .FirstOrDefaultAsync(r => r.CaseNo == caseNo && r.ServiceDate == date);
            }

            if (existing == null)
            {
                existing = new PatientRecord
                {
                    CaseNo = caseNo,
                    ServiceDate = date,
                    CreatedAt = DateTime.Now
                };
                _db.PatientRecords.Add(existing);
            }
            else
            {
                Audit(existing, "form-save", string.IsNullOrEmpty(req.FormType) ? null : req.FormType);
                if (caseNo != null && caseNo != existing.CaseNo)
                {
                    if (await _db.PatientRecords.AnyAsync(r => r.CaseNo == caseNo && r.ServiceDate == existing.ServiceDate && r.Id != existing.Id))
                        return Conflict(new { error = CaseNoTakenMessage });
                    existing.CaseNo = caseNo;
                }
            }

            if (!string.IsNullOrEmpty(req.FormType)) existing.FormType = req.FormType;
            existing.LastName = Clean(req.LastName) ?? existing.LastName;
            existing.FirstName = Clean(req.FirstName) ?? existing.FirstName;
            existing.MiddleName = Clean(req.MiddleName) ?? existing.MiddleName;
            existing.Gender = Clean(req.Gender) ?? existing.Gender;
            existing.Age = Clean(req.Age) ?? existing.Age;
            existing.Contact = Clean(req.Contact) ?? existing.Contact;
            existing.Address = Clean(req.Address) ?? existing.Address;
            existing.Bday = Clean(req.Bday) ?? existing.Bday;
            existing.BloodPressure = Clean(req.BloodPressure) ?? existing.BloodPressure;
            existing.Temperature = Clean(req.Temperature) ?? existing.Temperature;
            existing.HeartRate = Clean(req.HeartRate) ?? existing.HeartRate;
            existing.Weight = Clean(req.Weight) ?? existing.Weight;
            existing.Height = Clean(req.Height) ?? existing.Height;
            existing.ChiefComplaint = Clean(req.ChiefComplaint) ?? existing.ChiefComplaint;
            existing.Diagnosis = Clean(req.Diagnosis) ?? existing.Diagnosis;
            if (!string.IsNullOrEmpty(req.FormType) && !string.IsNullOrWhiteSpace(req.FormData))
            {
                var all = new System.Text.Json.Nodes.JsonObject();
                try
                {
                    if (!string.IsNullOrWhiteSpace(existing.FormData))
                        all = System.Text.Json.Nodes.JsonNode.Parse(existing.FormData) as System.Text.Json.Nodes.JsonObject ?? all;
                }
                catch (System.Text.Json.JsonException) { }
                all[req.FormType] = req.FormData;
                existing.FormData = all.ToJsonString();
            }
            existing.UpdatedAt = DateTime.Now;
            existing.UpdatedBy = CurrentUser;

            try { await _db.SaveChangesAsync(); }
            catch (DbUpdateException) { return Conflict(new { error = CaseNoTakenMessage }); }
            return Ok(existing);
        }

        // ------------------------------------------------------------
        // PUT /api/records/12
        // "Save Profile" button on the Patient Records Profile page:
        // case number, basic details, vital signs and medical assessment.
        // ------------------------------------------------------------
        public class UpdateProfileRequest
        {
            public string? CaseNo { get; set; }
            public string? Address { get; set; }
            public string? Age { get; set; }
            public string? Bday { get; set; }
            public string? Gender { get; set; }
            public string? Contact { get; set; }
            public string? BloodPressure { get; set; }
            public string? Temperature { get; set; }
            public string? HeartRate { get; set; }
            public string? Weight { get; set; }
            public string? Height { get; set; }
            public string? ChiefComplaint { get; set; }
            public string? Diagnosis { get; set; }

            // UpdatedAt of the record when the profile was opened.
            public DateTime? ExpectedUpdatedAt { get; set; }
        }

        [HttpPut("{id:int}")]
        public async Task<IActionResult> UpdateProfile(int id, [FromBody] UpdateProfileRequest req)
        {
            var record = await _db.PatientRecords.FirstOrDefaultAsync(r => r.Id == id);
            if (record == null) return NotFound(new { error = "Patient record not found." });
            if (ChangedSince(record, req.ExpectedUpdatedAt))
                return Conflict(new { error = ChangedByOtherMessage, stale = true });
            Audit(record, "profile-save");

            var caseNo = Clean(req.CaseNo);
            if (caseNo != null && caseNo != record.CaseNo)
            {
                if (await _db.PatientRecords.AnyAsync(r => r.CaseNo == caseNo && r.ServiceDate == record.ServiceDate && r.Id != id))
                    return Conflict(new { error = CaseNoTakenMessage });
            }
            record.CaseNo = caseNo;   // blank clears it

            record.Address = Clean(req.Address);
            record.Age = Clean(req.Age);
            record.Bday = Clean(req.Bday);
            record.Gender = Clean(req.Gender);
            record.Contact = Clean(req.Contact);
            record.BloodPressure = Clean(req.BloodPressure);
            record.Temperature = Clean(req.Temperature);
            record.HeartRate = Clean(req.HeartRate);
            record.Weight = Clean(req.Weight);
            record.Height = Clean(req.Height);
            record.ChiefComplaint = Clean(req.ChiefComplaint);
            record.Diagnosis = Clean(req.Diagnosis);
            record.UpdatedAt = DateTime.Now;
            record.UpdatedBy = CurrentUser;

            try { await _db.SaveChangesAsync(); }
            catch (DbUpdateException) { return Conflict(new { error = CaseNoTakenMessage }); }
            return Ok(record);
        }

        // GET /api/records?date=2026-09-02
        [HttpGet]
        public async Task<IActionResult> GetByDate([FromQuery] string? date)
        {
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });
            var records = await _db.PatientRecords
                .Where(r => r.ServiceDate == d)
                .OrderByDescending(r => r.CreatedAt)
                .ToListAsync();
            return Ok(records);
        }

        // GET /api/records/12
        [HttpGet("{id:int}")]
        public async Task<IActionResult> GetOne(int id)
        {
            var record = await _db.PatientRecords.FirstOrDefaultAsync(r => r.Id == id);
            if (record == null) return NotFound();
            return Ok(record);
        }

        public class DeleteRecordRequest
        {
            public string? Reason { get; set; }
        }

        // DELETE /api/records/12  { "reason": "Duplicate of #34" }
        // Admin only, with a reason. The record is hidden, not erased: the
        // full record is kept in patient_record_audit. Its case number is
        // released so the same number can be entered again on a new record.
        [HttpDelete("{id:int}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Delete(int id, [FromBody] DeleteRecordRequest? req)
        {
            var reason = Clean(req?.Reason);
            if (reason == null)
                return BadRequest(new { error = "Enter the reason this record is being removed." });
            var record = await _db.PatientRecords.FirstOrDefaultAsync(r => r.Id == id);
            if (record == null) return NotFound();

            Audit(record, "delete", reason);
            record.IsDeleted = true;
            record.DeletedAt = DateTime.Now;
            record.DeletedBy = CurrentUser;
            record.DeletedReason = reason.Length > 255 ? reason[..255] : reason;
            record.CaseNo = null;
            record.UpdatedAt = DateTime.Now;
            record.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok();
        }
    }
}