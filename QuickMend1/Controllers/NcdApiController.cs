using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuickMend1.Data;
using QuickMend1.Models;
using QuickMend1.Services;

namespace QuickMend1.Controllers
{
    // NCD monitoring: hypertension and diabetes.
    //   Admin, Nurse, Doctor ... start monitoring, record readings, update
    //                            history / medicines / follow-up / referral, stop
    //   Doctor only ............ assessment: confirm or rule out a diagnosis
    //   Admin only ............. void a reading entered by mistake (reason)
    // Monitoring is not a diagnosis, and the system never classifies a
    // reading (no "high"/"normal" labels): values are stored as measured.
    [ApiController]
    [Route("api/ncd")]
    [Authorize(Roles = "Admin,Nurse,Doctor")]
    public class NcdApiController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        public NcdApiController(ApplicationDbContext db) { _db = db; }

        public static readonly string[] Conditions = { "HYPERTENSION", "DIABETES" };
        public const string Monitoring = "MONITORING", Confirmed = "CONFIRMED", RuledOut = "RULED_OUT", Inactive = "INACTIVE";
        private static readonly string[] Referrals = { "NONE", "REFERRED", "SEEN" };
        private static readonly string[] Units = { "mg/dL", "mmol/L" };
        private static readonly string[] Contexts = { "FASTING", "RANDOM", "POST_MEAL" };
        private const string StaleMessage =
            "Someone else saved this after you opened it. Reload to see their changes, then enter yours again.";

        private string? CurrentUser =>
            User.Identity?.Name is { } name ? (name.Length > 50 ? name[..50] : name) : null;

        private static bool TryDay(string? v, out DateTime d) =>
            DateTime.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d);

        private static bool OptDay(string? v, out DateTime? value)
        {
            value = null;
            if (string.IsNullOrWhiteSpace(v)) return true;
            if (!TryDay(v, out var d)) return false;
            value = d; return true;
        }

        private static bool Text(string? v, int max, out string? value)
        {
            value = string.IsNullOrWhiteSpace(v) ? null : v.Trim();
            return value == null || value.Length <= max;
        }

        private static bool ChangedSince(DateTime saved, DateTime? loaded) =>
            loaded.HasValue && Math.Abs((saved - loaded.Value).TotalSeconds) >= 1;

        private void Audit(string entity, long id, string action, object before, string? reason = null) =>
            _db.ClinicalAudits.Add(new ClinicalAudit
            {
                Entity = entity, EntityId = id, Action = action, By = CurrentUser, At = DateTime.Now,
                Reason = reason is { Length: > 255 } ? reason[..255] : reason,
                Before = JsonSerializer.Serialize(before)
            });

        private static object ConditionView(NcdCondition c) => new
        {
            c.Id, c.AnchorRecordId, condition = c.Condition, c.Status, c.AssessmentNote, c.AssessedBy, c.AssessedAt,
            c.History, c.CurrentMedicines, nextFollowUp = c.NextFollowUp?.ToString("yyyy-MM-dd"),
            c.ReferralStatus, c.ReferralNote, c.InactiveReason, c.CreatedAt, c.CreatedBy, c.UpdatedAt, c.UpdatedBy
        };

        private static object ReadingView(NcdReading r) => new
        {
            r.Id, r.PatientRecordId, measuredAt = r.MeasuredAt.ToString("yyyy-MM-ddTHH:mm"), r.Kind,
            r.Systolic, r.Diastolic, r.Pulse, r.Glucose, r.GlucoseUnit, r.GlucoseContext, r.Notes,
            r.IsVoided, r.VoidReason, r.CreatedAt, r.CreatedBy, r.UpdatedAt, r.UpdatedBy
        };

        // ---------------------------------------------------------------
        // One patient
        // ---------------------------------------------------------------

        // GET /api/ncd/patient?recordId=12 : conditions and readings (newest first).
        [HttpGet("patient")]
        public async Task<IActionResult> ForPatient([FromQuery] int recordId)
        {
            var record = await _db.PatientRecords.AsNoTracking().FirstOrDefaultAsync(r => r.Id == recordId);
            if (record == null) return NotFound(new { error = "Patient record not found." });
            var ids = (await PatientIdentity.SamePatientRecordsAsync(_db, record)).Select(r => r.Id).ToList();
            var conditions = await _db.NcdConditions.AsNoTracking().Where(c => ids.Contains(c.AnchorRecordId))
                .OrderBy(c => c.Status == Inactive).ThenBy(c => c.Condition).ToListAsync();
            var readings = await _db.NcdReadings.AsNoTracking().Where(r => ids.Contains(r.PatientRecordId))
                .OrderByDescending(r => r.MeasuredAt).ThenByDescending(r => r.Id).Take(500).ToListAsync();
            return Ok(new
            {
                patient = new
                {
                    recordId = record.Id, record.LastName, record.FirstName, record.MiddleName, record.Bday,
                    age = RecordsApiController.AgeOf(record), record.Gender, record.Contact, record.Address
                },
                conditions = conditions.Select(ConditionView),
                readings = readings.Select(ReadingView)
            });
        }

        public class ConditionRequest
        {
            public int RecordId { get; set; }                 // start only
            public string? Condition { get; set; }            // start only
            public string? History { get; set; }
            public string? CurrentMedicines { get; set; }
            public string? NextFollowUp { get; set; }
            public string? ReferralStatus { get; set; }
            public string? ReferralNote { get; set; }
            public DateTime? ExpectedUpdatedAt { get; set; }  // edit only
        }

        private static string? ValidateDetails(ConditionRequest req, out string? history, out string? meds, out DateTime? next,
            out string referral, out string? referralNote)
        {
            meds = referralNote = null; next = null;
            referral = string.IsNullOrWhiteSpace(req.ReferralStatus) ? "NONE" : req.ReferralStatus.Trim().ToUpperInvariant();
            if (!Text(req.History, 1000, out history)) return "History must be 1000 characters or fewer.";
            if (!Text(req.CurrentMedicines, 1000, out meds)) return "Current medicines must be 1000 characters or fewer.";
            if (!OptDay(req.NextFollowUp, out next)) return "Next follow-up must be a date (yyyy-MM-dd).";
            if (next.HasValue && next < DateTime.Today) return "The next follow-up cannot be in the past.";
            if (!Referrals.Contains(referral)) return "Referral must be None, Referred or Seen.";
            if (!Text(req.ReferralNote, 500, out referralNote)) return "Referral note must be 500 characters or fewer.";
            if (referral != "NONE" && referralNote == null) return "Write where the patient was referred.";
            return null;
        }

        // POST /api/ncd/conditions : start monitoring a condition for a patient.
        [HttpPost("conditions")]
        public async Task<IActionResult> Start([FromBody] ConditionRequest req)
        {
            var code = (req.Condition ?? "").Trim().ToUpperInvariant();
            if (!Conditions.Contains(code)) return BadRequest(new { error = "Choose hypertension or diabetes." });
            var record = await _db.PatientRecords.AsNoTracking().FirstOrDefaultAsync(r => r.Id == req.RecordId);
            if (record == null) return BadRequest(new { error = "Open the patient's record first." });
            if (ValidateDetails(req, out var history, out var meds, out var next, out var referral, out var referralNote) is { } error)
                return BadRequest(new { error });

            var same = await PatientIdentity.SamePatientRecordsAsync(_db, record);
            var ids = same.Select(r => r.Id).ToList();
            await using var tx = await _db.Database.BeginTransactionAsync();
            await PatientIdentity.LockPatientAsync(_db, same);
            if (await _db.NcdConditions.AnyAsync(c => ids.Contains(c.AnchorRecordId) && c.Condition == code && c.Status != Inactive))
                return Conflict(new { error = "This patient is already being followed for that condition." });
            var now = DateTime.Now;
            var c = new NcdCondition
            {
                AnchorRecordId = record.Id, Condition = code, Status = Monitoring, History = history, CurrentMedicines = meds,
                NextFollowUp = next, ReferralStatus = referral, ReferralNote = referralNote,
                CreatedAt = now, CreatedBy = CurrentUser, UpdatedAt = now, UpdatedBy = CurrentUser
            };
            _db.NcdConditions.Add(c);
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(ConditionView(c));
        }

        // PUT /api/ncd/conditions/3 : history, medicines, follow-up, referral.
        [HttpPut("conditions/{id:int}")]
        public async Task<IActionResult> Edit(int id, [FromBody] ConditionRequest req)
        {
            var c = await _db.NcdConditions.FirstOrDefaultAsync(x => x.Id == id);
            if (c == null) return NotFound(new { error = "Not found." });
            if (c.Status == Inactive) return BadRequest(new { error = "Follow-up for this condition was stopped. Resume it first." });
            if (ChangedSince(c.UpdatedAt, req.ExpectedUpdatedAt)) return Conflict(new { error = StaleMessage, stale = true });
            if (ValidateDetails(req, out var history, out var meds, out var next, out var referral, out var referralNote) is { } error)
                return BadRequest(new { error });
            Audit("ncd_condition", c.Id, "edit", c);
            c.History = history; c.CurrentMedicines = meds; c.NextFollowUp = next; c.ReferralStatus = referral; c.ReferralNote = referralNote;
            c.UpdatedAt = DateTime.Now; c.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(ConditionView(c));
        }

        public class AssessRequest
        {
            public string? Status { get; set; }   // CONFIRMED, RULED_OUT or MONITORING (undo)
            public string? Note { get; set; }
        }

        // POST /api/ncd/conditions/3/assess : the doctor's assessment.
        [HttpPost("conditions/{id:int}/assess")]
        [Authorize(Roles = "Doctor")]
        public async Task<IActionResult> Assess(int id, [FromBody] AssessRequest req)
        {
            var status = (req.Status ?? "").Trim().ToUpperInvariant();
            if (status is not (Confirmed or RuledOut or Monitoring)) return BadRequest(new { error = "Choose Confirmed, Ruled out or Monitoring." });
            if (!Text(req.Note, 1000, out var note)) return BadRequest(new { error = "The note must be 1000 characters or fewer." });
            if (note == null) return BadRequest(new { error = "Write the basis of the assessment (or the reason for the change)." });
            var c = await _db.NcdConditions.FirstOrDefaultAsync(x => x.Id == id);
            if (c == null) return NotFound(new { error = "Not found." });
            if (c.Status == Inactive) return BadRequest(new { error = "Follow-up for this condition was stopped. Resume it first." });
            if (c.Status == status) return Conflict(new { error = "That is already the current status." });
            Audit("ncd_condition", c.Id, "assess", c, note);
            c.Status = status; c.AssessmentNote = note; c.AssessedBy = CurrentUser; c.AssessedAt = DateTime.Now;
            c.UpdatedAt = DateTime.Now; c.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(ConditionView(c));
        }

        public class ReasonRequest { public string? Reason { get; set; } }

        // POST /api/ncd/conditions/3/stop : stop following (moved away, died,
        // followed elsewhere ...), with a reason.
        [HttpPost("conditions/{id:int}/stop")]
        public async Task<IActionResult> Stop(int id, [FromBody] ReasonRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length > 255) return BadRequest(new { error = "A reason is required (up to 255 characters)." });
            var c = await _db.NcdConditions.FirstOrDefaultAsync(x => x.Id == id);
            if (c == null) return NotFound(new { error = "Not found." });
            if (c.Status == Inactive) return Conflict(new { error = "Follow-up is already stopped." });
            Audit("ncd_condition", c.Id, "stop", c, req.Reason.Trim());
            // The status before stopping is kept in the audit and restored on resume.
            c.Status = Inactive; c.InactiveReason = req.Reason.Trim(); c.NextFollowUp = null;
            c.UpdatedAt = DateTime.Now; c.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(ConditionView(c));
        }

        // POST /api/ncd/conditions/3/resume
        [HttpPost("conditions/{id:int}/resume")]
        public async Task<IActionResult> Resume(int id)
        {
            var c = await _db.NcdConditions.FirstOrDefaultAsync(x => x.Id == id);
            if (c == null) return NotFound(new { error = "Not found." });
            if (c.Status != Inactive) return Conflict(new { error = "Follow-up is not stopped." });
            var anchor = await _db.PatientRecords.AsNoTracking().FirstAsync(r => r.Id == c.AnchorRecordId);
            var same = await PatientIdentity.SamePatientRecordsAsync(_db, anchor);
            var ids = same.Select(r => r.Id).ToList();
            await using var tx = await _db.Database.BeginTransactionAsync();
            await PatientIdentity.LockPatientAsync(_db, same);
            if (await _db.NcdConditions.AnyAsync(x => x.Id != id && ids.Contains(x.AnchorRecordId) && x.Condition == c.Condition && x.Status != Inactive))
                return Conflict(new { error = "This patient is already being followed for that condition in another entry." });
            // Back to the status it had when follow-up was stopped (a doctor's
            // confirmed diagnosis stays confirmed).
            var stopped = await _db.ClinicalAudits.AsNoTracking()
                .Where(a => a.Entity == "ncd_condition" && a.EntityId == id && a.Action == "stop")
                .OrderByDescending(a => a.Id).Select(a => a.Before).FirstOrDefaultAsync();
            var previous = Monitoring;
            try
            {
                if (stopped != null && JsonSerializer.Deserialize<NcdCondition>(stopped)?.Status is { } ps && ps != Inactive) previous = ps;
            }
            catch (JsonException) { }
            Audit("ncd_condition", c.Id, "resume", c);
            c.Status = previous; c.InactiveReason = null;
            c.UpdatedAt = DateTime.Now; c.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(ConditionView(c));
        }

        // ---------------------------------------------------------------
        // Readings
        // ---------------------------------------------------------------

        public class ReadingRequest
        {
            public int RecordId { get; set; }
            public string? MeasuredAt { get; set; }   // yyyy-MM-ddTHH:mm (clinic time)
            public string? Kind { get; set; }         // BP, GLUCOSE
            public int? Systolic { get; set; }
            public int? Diastolic { get; set; }
            public int? Pulse { get; set; }
            public decimal? Glucose { get; set; }
            public string? GlucoseUnit { get; set; }
            public string? GlucoseContext { get; set; }
            public string? Notes { get; set; }
            public DateTime? ExpectedUpdatedAt { get; set; }
        }

        // Typo checks only; values are never judged.
        private static string? ValidateReading(ReadingRequest req, out DateTime at, out string kind, out string? notes)
        {
            notes = null;
            kind = (req.Kind ?? "").Trim().ToUpperInvariant();
            if (!DateTime.TryParseExact(req.MeasuredAt, "yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out at))
                return "Enter the date and time measured.";
            if (at > DateTime.Now.AddMinutes(5)) return "The time measured cannot be in the future.";
            if (at < DateTime.Today.AddYears(-5)) return "Check the date measured.";
            if (kind == "BP")
            {
                if (req.Systolic is null || req.Diastolic is null) return "Enter both the systolic and diastolic pressure.";
                if (req.Systolic is < 50 or > 300 || req.Diastolic is < 30 or > 200) return "Check the blood pressure values (mmHg).";
                if (req.Diastolic >= req.Systolic) return "Systolic must be higher than diastolic. Check the order.";
                if (req.Pulse is < 20 or > 250) return "Check the pulse.";
                if (req.Glucose != null) return "Record blood glucose as a separate reading.";
            }
            else if (kind == "GLUCOSE")
            {
                if (req.Glucose is null) return "Enter the blood glucose value.";
                if (req.GlucoseUnit == null || !Units.Contains(req.GlucoseUnit)) return "Choose the unit: mg/dL or mmol/L.";
                if (req.GlucoseUnit == "mg/dL" ? req.Glucose is < 10 or > 1000 : req.Glucose is < 0.5m or > 55) return $"Check the glucose value ({req.GlucoseUnit}).";
                if (req.GlucoseContext == null || !Contexts.Contains(req.GlucoseContext)) return "Choose when it was taken: fasting, random or after a meal.";
                if (req.Systolic != null || req.Diastolic != null) return "Record blood pressure as a separate reading.";
            }
            else return "Choose blood pressure or blood glucose.";
            if (!Text(req.Notes, 500, out notes)) return "Notes must be 500 characters or fewer.";
            return null;
        }

        private static int RecordForDay(List<PatientRecord> same, PatientRecord from, DateTime day) =>
            same.Where(r => r.ServiceDate.Date == day.Date).OrderByDescending(r => r.Id).Select(r => (int?)r.Id).FirstOrDefault() ?? from.Id;

        // POST /api/ncd/readings
        [HttpPost("readings")]
        public async Task<IActionResult> AddReading([FromBody] ReadingRequest req)
        {
            var record = await _db.PatientRecords.AsNoTracking().FirstOrDefaultAsync(r => r.Id == req.RecordId);
            if (record == null) return BadRequest(new { error = "Open the patient's record first." });
            if (ValidateReading(req, out var at, out var kind, out var notes) is { } error) return BadRequest(new { error });
            var same = await PatientIdentity.SamePatientRecordsAsync(_db, record);
            var now = DateTime.Now;
            var r = new NcdReading
            {
                PatientRecordId = RecordForDay(same, record, at), MeasuredAt = at, Kind = kind,
                Systolic = kind == "BP" ? req.Systolic : null, Diastolic = kind == "BP" ? req.Diastolic : null, Pulse = kind == "BP" ? req.Pulse : null,
                Glucose = kind == "GLUCOSE" ? req.Glucose : null, GlucoseUnit = kind == "GLUCOSE" ? req.GlucoseUnit : null,
                GlucoseContext = kind == "GLUCOSE" ? req.GlucoseContext : null, Notes = notes,
                CreatedAt = now, CreatedBy = CurrentUser, UpdatedAt = now, UpdatedBy = CurrentUser
            };
            _db.NcdReadings.Add(r);
            await _db.SaveChangesAsync();
            return Ok(ReadingView(r));
        }

        // PUT /api/ncd/readings/5 : correct a reading (previous version kept).
        [HttpPut("readings/{id:int}")]
        public async Task<IActionResult> EditReading(int id, [FromBody] ReadingRequest req)
        {
            var r = await _db.NcdReadings.FirstOrDefaultAsync(x => x.Id == id);
            if (r == null) return NotFound(new { error = "Reading not found." });
            if (r.IsVoided) return BadRequest(new { error = "This reading was voided and cannot be edited." });
            if (ChangedSince(r.UpdatedAt, req.ExpectedUpdatedAt)) return Conflict(new { error = StaleMessage, stale = true });
            if (ValidateReading(req, out var at, out var kind, out var notes) is { } error) return BadRequest(new { error });
            var record = await _db.PatientRecords.AsNoTracking().FirstAsync(x => x.Id == r.PatientRecordId);
            var same = await PatientIdentity.SamePatientRecordsAsync(_db, record);
            Audit("ncd_reading", r.Id, "edit", r);
            r.PatientRecordId = RecordForDay(same, record, at); r.MeasuredAt = at; r.Kind = kind;
            r.Systolic = kind == "BP" ? req.Systolic : null; r.Diastolic = kind == "BP" ? req.Diastolic : null; r.Pulse = kind == "BP" ? req.Pulse : null;
            r.Glucose = kind == "GLUCOSE" ? req.Glucose : null; r.GlucoseUnit = kind == "GLUCOSE" ? req.GlucoseUnit : null;
            r.GlucoseContext = kind == "GLUCOSE" ? req.GlucoseContext : null; r.Notes = notes;
            r.UpdatedAt = DateTime.Now; r.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(ReadingView(r));
        }

        // POST /api/ncd/readings/5/void : Admin, for a reading entered by mistake.
        [HttpPost("readings/{id:int}/void")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> VoidReading(int id, [FromBody] ReasonRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length > 255) return BadRequest(new { error = "A reason is required (up to 255 characters)." });
            var r = await _db.NcdReadings.FirstOrDefaultAsync(x => x.Id == id);
            if (r == null) return NotFound(new { error = "Reading not found." });
            if (r.IsVoided) return Conflict(new { error = "This reading is already voided." });
            Audit("ncd_reading", r.Id, "void", r, req.Reason.Trim());
            r.IsVoided = true; r.VoidReason = req.Reason.Trim(); r.UpdatedAt = DateTime.Now; r.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(new { r.Id, r.IsVoided });
        }

        // GET /api/ncd/history?entity=ncd_reading&id=5
        [HttpGet("history")]
        public async Task<IActionResult> History([FromQuery] string entity, [FromQuery] long id)
        {
            if (entity is not ("ncd_condition" or "ncd_reading")) return BadRequest(new { error = "Unknown record type." });
            var rows = await _db.ClinicalAudits.AsNoTracking().Where(a => a.Entity == entity && a.EntityId == id)
                .OrderByDescending(a => a.At).ThenByDescending(a => a.Id).Take(100).ToListAsync();
            return Ok(rows.Select(a => new { a.Action, a.By, a.At, a.Reason, before = a.Before }));
        }

        // ---------------------------------------------------------------
        // Registry
        // ---------------------------------------------------------------

        // GET /api/ncd/registry?condition=HYPERTENSION&status=MONITORING&overdue=true&q=cruz
        // Followed patients with the latest reading of each kind and the next
        // follow-up. Overdue = the follow-up date staff set has passed.
        [HttpGet("registry")]
        public async Task<IActionResult> Registry([FromQuery] string? condition, [FromQuery] string? status,
            [FromQuery] bool overdue = false, [FromQuery] string? q = null)
        {
            var today = DateTime.Today;
            var cq = _db.NcdConditions.AsNoTracking();
            var code = (condition ?? "").Trim().ToUpperInvariant();
            if (code != "" && code != "ALL") cq = cq.Where(c => c.Condition == code);
            var st = (status ?? "").Trim().ToUpperInvariant();
            if (st == "" || st == "ACTIVE") cq = cq.Where(c => c.Status != Inactive);
            else if (st != "ALL") cq = cq.Where(c => c.Status == st);
            var list = await (from c in cq
                              join r in _db.PatientRecords.IgnoreQueryFilters().AsNoTracking() on c.AnchorRecordId equals r.Id
                              select new { c, r }).Take(3000).ToListAsync();
            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim().ToLowerInvariant();
                list = list.Where(x => $"{x.r.LastName} {x.r.FirstName}".ToLowerInvariant().Contains(term)).ToList();
            }

            // Latest readings per patient (all visit records of the same patient).
            var names = list.Select(x => x.r.LastName).Distinct().ToList();
            var candidates = await _db.PatientRecords.AsNoTracking().Where(r => names.Contains(r.LastName)).ToListAsync();
            var keyOf = candidates.ToDictionary(r => r.Id, RecordsApiController.PatientKey);
            var candidateIds = candidates.Select(r => r.Id).ToList();
            var readings = await _db.NcdReadings.AsNoTracking().Where(x => !x.IsVoided && candidateIds.Contains(x.PatientRecordId)).ToListAsync();

            var rows = list.Select(x =>
            {
                var key = RecordsApiController.PatientKey(x.r);
                var mine = readings.Where(rd => keyOf.TryGetValue(rd.PatientRecordId, out var k) && k == key).ToList();
                var bp = mine.Where(rd => rd.Kind == "BP").OrderByDescending(rd => rd.MeasuredAt).FirstOrDefault();
                var glu = mine.Where(rd => rd.Kind == "GLUCOSE").OrderByDescending(rd => rd.MeasuredAt).FirstOrDefault();
                var isOverdue = x.c.Status != Inactive && x.c.NextFollowUp.HasValue && x.c.NextFollowUp.Value < today;
                return new
                {
                    conditionId = x.c.Id, recordId = x.r.Id, condition = x.c.Condition, x.c.Status,
                    name = $"{x.r.LastName}, {x.r.FirstName}", age = RecordsApiController.AgeOf(x.r), x.r.Contact,
                    lastBp = bp == null ? null : $"{bp.Systolic}/{bp.Diastolic}", lastBpAt = bp?.MeasuredAt.ToString("yyyy-MM-ddTHH:mm"),
                    lastGlucose = glu == null ? null : $"{glu.Glucose?.ToString("0.#", CultureInfo.InvariantCulture)} {glu.GlucoseUnit} ({glu.GlucoseContext?.ToLowerInvariant().Replace('_', ' ')})",
                    lastGlucoseAt = glu?.MeasuredAt.ToString("yyyy-MM-ddTHH:mm"),
                    nextFollowUp = x.c.NextFollowUp?.ToString("yyyy-MM-dd"),
                    overdue = isOverdue,
                    daysOverdue = isOverdue ? (int)(today - x.c.NextFollowUp!.Value).TotalDays : 0,
                    x.c.ReferralStatus
                };
            }).Where(r => !overdue || r.overdue)
              .OrderByDescending(r => r.overdue).ThenBy(r => r.nextFollowUp ?? "9999").ThenBy(r => r.name).ToList();

            var active = await _db.NcdConditions.AsNoTracking().Where(c => c.Status != Inactive)
                .Select(c => new { c.Condition, c.Status, c.NextFollowUp, c.ReferralStatus }).ToListAsync();
            return Ok(new
            {
                summary = new
                {
                    hypertension = active.Count(c => c.Condition == "HYPERTENSION"),
                    diabetes = active.Count(c => c.Condition == "DIABETES"),
                    confirmed = active.Count(c => c.Status == Confirmed),
                    monitoringOnly = active.Count(c => c.Status == Monitoring),
                    overdue = active.Count(c => c.NextFollowUp.HasValue && c.NextFollowUp.Value < today),
                    referred = active.Count(c => c.ReferralStatus == "REFERRED")
                },
                rows
            });
        }
    }
}
