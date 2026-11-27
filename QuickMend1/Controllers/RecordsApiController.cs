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
        }

        [HttpPost]
        public async Task<IActionResult> Upsert([FromBody] UpsertRecordRequest req)
        {
            var caseNo = Clean(req.CaseNo);
            if (!TryParseServiceDate(req.ServiceDate, out var date))
                return BadRequest(new { error = "Service date must use the yyyy-MM-dd format." });

            PatientRecord? existing = null;
            if (req.Id.HasValue)
            {
                existing = await _db.PatientRecords.FirstOrDefaultAsync(r => r.Id == req.Id.Value);
                if (existing == null) return NotFound(new { error = "Patient record not found." });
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
            else if (caseNo != null && caseNo != existing.CaseNo)
            {
                if (await _db.PatientRecords.AnyAsync(r => r.CaseNo == caseNo && r.ServiceDate == existing.ServiceDate && r.Id != existing.Id))
                    return Conflict(new { error = CaseNoTakenMessage });
                existing.CaseNo = caseNo;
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
        }

        [HttpPut("{id:int}")]
        public async Task<IActionResult> UpdateProfile(int id, [FromBody] UpdateProfileRequest req)
        {
            var record = await _db.PatientRecords.FirstOrDefaultAsync(r => r.Id == id);
            if (record == null) return NotFound(new { error = "Patient record not found." });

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

        // DELETE /api/records/12
        [HttpDelete("{id:int}")]
        public async Task<IActionResult> Delete(int id)
        {
            var record = await _db.PatientRecords.FirstOrDefaultAsync(r => r.Id == id);
            if (record == null) return NotFound();

            record.IsDeleted = true;
            record.DeletedAt = DateTime.Now;
            record.DeletedBy = User.Identity?.Name;
            record.UpdatedAt = DateTime.Now;
            await _db.SaveChangesAsync();
            return Ok();
        }
    }
}