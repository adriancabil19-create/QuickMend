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

        // Nurse: intake (vital signs, chief complaint, details) and the case
        // investigation, pedia and child health records. Doctor (and Admin):
        // also the diagnosis / recommendations and the medical examination.
        private bool IsNurse => User.IsInRole("Nurse") && !User.IsInRole("Doctor") && !User.IsInRole("Admin");
        private const string DoctorOnlyForm = "Medical Examination";
        private const string DoctorOnlyMessage =
            "Only a doctor can write the diagnosis / recommendations and the medical examination. Your other changes were not saved; remove the diagnosis change and save again.";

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
            if (IsNurse && string.Equals(req.FormType, DoctorOnlyForm, StringComparison.OrdinalIgnoreCase))
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only a doctor can save the medical examination. Record vital signs and the chief complaint on the patient's profile." });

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
            if (!IsNurse) existing.Diagnosis = Clean(req.Diagnosis) ?? existing.Diagnosis;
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
            if (IsNurse && (Clean(req.Diagnosis) ?? "") != (record.Diagnosis ?? ""))
                return StatusCode(StatusCodes.Status403Forbidden, new { error = DoctorOnlyMessage });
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

        // ------------------------------------------------------------
        // Patient search across all visits.
        // Records are stored one per visit. Visits are joined into one
        // patient only when last name + first name + birthday match
        // (ignoring case and extra spaces); without a birthday, name +
        // mobile number must match. The same name with a different
        // birthday is a different person and is flagged, never merged.
        // ------------------------------------------------------------
        internal static string Norm(string? v) =>
            string.Join(' ', (v ?? "").Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));

        internal static string PatientKey(PatientRecord r)
        {
            var name = Norm(r.LastName) + "|" + Norm(r.FirstName);
            if (!string.IsNullOrWhiteSpace(r.Bday)) return name + "|dob:" + r.Bday!.Trim();
            var phone = new string((r.Contact ?? "").Where(char.IsDigit).ToArray());
            return name + (phone.Length > 0 ? "|tel:" + phone : "|rec:" + r.Id);
        }

        internal static int? AgeOf(PatientRecord r)
        {
            if (DateTime.TryParseExact(r.Bday, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var b))
            {
                var t = DateTime.Today; var a = t.Year - b.Year; if (b.Date > t.AddYears(-a)) a--; return a;
            }
            return int.TryParse(r.Age, out var n) ? n : null;
        }

        private static List<string> FormsOf(PatientRecord r)
        {
            var list = new List<string>();
            try
            {
                if (!string.IsNullOrWhiteSpace(r.FormData) &&
                    System.Text.Json.Nodes.JsonNode.Parse(r.FormData) is System.Text.Json.Nodes.JsonObject o)
                    list.AddRange(o.Select(kv => kv.Key));
            }
            catch (System.Text.Json.JsonException) { }
            return list;
        }

        // GET /api/records/search?q=dela cruz&from=2026-11-01&to=2026-11-30&sex=Female
        //   &type=Senior Citizen&form=Pedia Clinic Record&ageMin=60&ageMax=90
        //   &sort=recent|name|visits&page=1&pageSize=25
        [HttpGet("search")]
        public async Task<IActionResult> Search([FromQuery] string? q, [FromQuery] string? from, [FromQuery] string? to,
            [FromQuery] string? sex, [FromQuery] string? type, [FromQuery] string? form,
            [FromQuery] int? ageMin, [FromQuery] int? ageMax, [FromQuery] string? sort,
            [FromQuery] int page = 1, [FromQuery] int pageSize = 25)
        {
            DateTime? fromDate = null, toDate = null;
            if (!string.IsNullOrWhiteSpace(from))
            {
                if (!DateTime.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var f))
                    return BadRequest(new { error = "From date must use the yyyy-MM-dd format." });
                fromDate = f.Date;
            }
            if (!string.IsNullOrWhiteSpace(to))
            {
                if (!DateTime.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                    return BadRequest(new { error = "To date must use the yyyy-MM-dd format." });
                toDate = t.Date;
            }
            if (fromDate > toDate) return BadRequest(new { error = "The From date is after the To date." });
            pageSize = Math.Clamp(pageSize, 10, 100);
            page = Math.Max(1, page);

            var query = _db.PatientRecords.AsNoTracking().AsQueryable();
            if (fromDate != null) query = query.Where(r => r.ServiceDate >= fromDate);
            if (toDate != null) query = query.Where(r => r.ServiceDate <= toDate);
            if (!string.IsNullOrWhiteSpace(sex)) query = query.Where(r => r.Gender == sex);
            if (!string.IsNullOrWhiteSpace(type)) query = query.Where(r => r.PatientType == type);

            var term = (q ?? "").Trim();
            if (term.Length > 100) term = term[..100];
            foreach (var word in term.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var w = word;
                query = query.Where(r =>
                    (r.LastName != null && r.LastName.Contains(w)) || (r.FirstName != null && r.FirstName.Contains(w)) ||
                    (r.MiddleName != null && r.MiddleName.Contains(w)) || (r.CaseNo != null && r.CaseNo.Contains(w)) ||
                    (r.QueueNum != null && r.QueueNum.Contains(w)) || (r.Contact != null && r.Contact.Contains(w)) ||
                    (r.Address != null && r.Address.Contains(w)));
            }

            // Bounded: a clinic's matching visits fit comfortably in memory.
            var rows = await query.OrderByDescending(r => r.ServiceDate).ThenByDescending(r => r.Id).Take(5000).ToListAsync();
            var truncated = rows.Count == 5000;

            var patients = rows.GroupBy(PatientKey).Select(g =>
            {
                var latest = g.First();
                // Show the best-typed version of the name (capitalised, trimmed).
                var named = g.FirstOrDefault(r => (r.LastName ?? "").Any(char.IsUpper) && (r.FirstName ?? "").Any(char.IsUpper)) ?? latest;
                var forms = g.SelectMany(FormsOf).Distinct().OrderBy(x => x).ToList();
                return new
                {
                    key = g.Key,
                    latestId = latest.Id,
                    LastName = named.LastName?.Trim(),
                    FirstName = named.FirstName?.Trim(),
                    MiddleName = g.Select(r => r.MiddleName?.Trim()).FirstOrDefault(m => !string.IsNullOrEmpty(m)),
                    bday = latest.Bday,
                    age = AgeOf(latest),
                    sex = latest.Gender,
                    contact = g.Select(r => r.Contact).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c)),
                    address = g.Select(r => r.Address).FirstOrDefault(a => !string.IsNullOrWhiteSpace(a)),
                    patientType = latest.PatientType,
                    visits = g.Count(),
                    firstVisit = g.Min(r => r.ServiceDate),
                    lastVisit = g.Max(r => r.ServiceDate),
                    caseNos = g.Select(r => r.CaseNo).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct().ToList(),
                    forms,
                    nameKey = Norm(latest.LastName) + "|" + Norm(latest.FirstName)
                };
            }).ToList();

            if (!string.IsNullOrWhiteSpace(form)) patients = patients.Where(p => p.forms.Contains(form)).ToList();
            if (ageMin != null) patients = patients.Where(p => p.age >= ageMin).ToList();
            if (ageMax != null) patients = patients.Where(p => p.age <= ageMax).ToList();

            // Same name, different person: flag so staff double-check before opening.
            var sameName = patients.GroupBy(p => p.nameKey).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();

            patients = (sort ?? "recent") switch
            {
                "name" => patients.OrderBy(p => p.LastName).ThenBy(p => p.FirstName).ThenBy(p => p.bday).ToList(),
                "visits" => patients.OrderByDescending(p => p.visits).ThenByDescending(p => p.lastVisit).ToList(),
                _ => patients.OrderByDescending(p => p.lastVisit).ThenBy(p => p.LastName).ToList()
            };

            var total = patients.Count;
            return Ok(new
            {
                total,
                page,
                pageSize,
                truncated,
                items = patients.Skip((page - 1) * pageSize).Take(pageSize).Select(p => new
                {
                    p.key, p.latestId, p.LastName, p.FirstName, p.MiddleName, p.bday, p.age, p.sex, p.contact,
                    p.address, p.patientType, p.visits, p.firstVisit, p.lastVisit, p.caseNos, p.forms,
                    sameNameOther = sameName.Contains(p.nameKey)
                })
            });
        }

        // GET /api/records/visits?key=...   every visit of one patient, newest first
        [HttpGet("visits")]
        public async Task<IActionResult> Visits([FromQuery] string? key)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Count(c => c == '|') < 2)
                return BadRequest(new { error = "Missing patient key." });
            var parts = key.Split('|');
            var last = parts[0]; var first = parts[1];
            // Narrow in SQL by name, then match the exact key in memory.
            var candidates = await _db.PatientRecords.AsNoTracking()
                .Where(r => r.LastName != null && r.FirstName != null &&
                            r.LastName.Contains(last.Split(' ')[0]) && r.FirstName.Contains(first.Split(' ')[0]))
                .OrderByDescending(r => r.ServiceDate).ThenByDescending(r => r.Id)
                .Take(1000).ToListAsync();
            var visits = candidates.Where(r => PatientKey(r) == key).Select(r => new
            {
                r.Id, r.ServiceDate, r.QueueNum, r.CaseNo, r.FormType, r.PatientType,
                r.ChiefComplaint, r.Diagnosis, r.BloodPressure, r.Temperature,
                forms = FormsOf(r), r.UpdatedAt, r.UpdatedBy
            }).ToList();
            return Ok(visits);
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