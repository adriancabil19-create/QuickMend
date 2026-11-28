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
    // Referral management: Admin, Nurse and Doctor create, edit (while
    // pending), record feedback, close or cancel referrals and print the
    // referral slip. Every change keeps the previous version in
    // clinical_audit. Receptionist, kiosk and the public have no access.
    [ApiController]
    [Route("api/referrals")]
    [Authorize(Roles = "Admin,Nurse,Doctor")]
    public class ReferralsApiController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        private readonly IConfiguration _config;
        public ReferralsApiController(ApplicationDbContext db, IConfiguration config) { _db = db; _config = config; }

        public const string Pending = "PENDING", Feedback = "FEEDBACK", Closed = "CLOSED", Cancelled = "CANCELLED";
        private static readonly string[] Urgencies = { "ROUTINE", "URGENT", "EMERGENCY" };
        private const string StaleMessage =
            "Someone else saved this referral after you opened it. Reload to see their changes, then enter yours again.";

        // A pending referral with no feedback after this many days is flagged
        // (Referrals:FeedbackOverdueDays, default 14).
        private int FeedbackOverdueDays =>
            int.TryParse(_config["Referrals:FeedbackOverdueDays"], out var d) && d is >= 1 and <= 180 ? d : 14;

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

        private void Audit(Referral before, string action, string? reason = null) =>
            _db.ClinicalAudits.Add(new ClinicalAudit
            {
                Entity = "referral", EntityId = before.Id, Action = action, By = CurrentUser, At = DateTime.Now,
                Reason = reason is { Length: > 255 } ? reason[..255] : reason,
                Before = JsonSerializer.Serialize(before)
            });

        private object View(Referral r, PatientRecord? p) => new
        {
            r.Id, r.PatientRecordId, referralDate = r.ReferralDate.ToString("yyyy-MM-dd"), r.ReceivingFacility, r.FacilityAddress,
            r.Urgency, r.Reason, r.ClinicalSummary, r.TransportNotes, r.Status,
            feedbackDate = r.FeedbackDate?.ToString("yyyy-MM-dd"), r.FeedbackFrom, r.FeedbackNotes,
            returnVisitDate = r.ReturnVisitDate?.ToString("yyyy-MM-dd"), r.CloseNote, r.CancelReason,
            r.CreatedAt, r.CreatedBy, r.UpdatedAt, r.UpdatedBy,
            feedbackOverdue = r.Status == Pending && r.ReferralDate.AddDays(FeedbackOverdueDays) < DateTime.Today,
            patient = p == null ? null : PatientView(p)
        };

        private static object PatientView(PatientRecord p) => new
        {
            recordId = p.Id, p.LastName, p.FirstName, p.MiddleName, p.Bday, age = RecordsApiController.AgeOf(p),
            p.Gender, p.Contact, p.Address, p.CaseNo, p.QueueNum, serviceDate = p.ServiceDate.ToString("yyyy-MM-dd")
        };

        public class ReferralRequest
        {
            public int RecordId { get; set; }                  // create only
            public string? ReferralDate { get; set; }
            public string? ReceivingFacility { get; set; }
            public string? FacilityAddress { get; set; }
            public string? Urgency { get; set; }
            public string? Reason { get; set; }
            public string? ClinicalSummary { get; set; }
            public string? TransportNotes { get; set; }
            public string? RequestId { get; set; }             // create only
            public DateTime? ExpectedUpdatedAt { get; set; }   // edit only
        }

        private static string? Validate(ReferralRequest req, out DateTime date, out string urgency, out string? facility,
            out string? address, out string? reason, out string? summary, out string? transport)
        {
            address = summary = transport = null;
            urgency = string.IsNullOrWhiteSpace(req.Urgency) ? "ROUTINE" : req.Urgency.Trim().ToUpperInvariant();
            date = default; facility = reason = null;
            if (!TryDay(req.ReferralDate, out date)) return "Enter the referral date.";
            if (date > DateTime.Today) return "The referral date cannot be in the future.";
            if (date < DateTime.Today.AddDays(-365)) return "Check the referral date.";
            if (!Text(req.ReceivingFacility, 150, out facility) || facility == null) return "Enter the receiving facility (up to 150 characters).";
            if (!Text(req.FacilityAddress, 200, out address)) return "The facility address must be 200 characters or fewer.";
            if (!Urgencies.Contains(urgency)) return "Choose routine, urgent or emergency.";
            if (!Text(req.Reason, 500, out reason) || reason == null) return "Enter the reason for referral (up to 500 characters).";
            if (!Text(req.ClinicalSummary, 2000, out summary)) return "The clinical summary must be 2000 characters or fewer.";
            if (!Text(req.TransportNotes, 500, out transport)) return "Transport notes must be 500 characters or fewer.";
            if (req.RequestId != null && !Guid.TryParse(req.RequestId, out _)) return "Invalid request id.";
            return null;
        }

        // GET /api/referrals?status=PENDING&urgency=URGENT&overdue=true&q=cruz&from=2026-11-01&to=2026-11-30
        [HttpGet]
        public async Task<IActionResult> List([FromQuery] string? status, [FromQuery] string? urgency, [FromQuery] bool overdue = false,
            [FromQuery] string? q = null, [FromQuery] string? from = null, [FromQuery] string? to = null)
        {
            var today = DateTime.Today;
            if (!OptDay(from, out var start) || !OptDay(to, out var end)) return BadRequest(new { error = "Dates must use the yyyy-MM-dd format." });
            var rq = _db.Referrals.AsNoTracking();
            var st = (status ?? "").Trim().ToUpperInvariant();
            if (st == "" || st == "OPEN") rq = rq.Where(r => r.Status == Pending || r.Status == Feedback);
            else if (st != "ALL") rq = rq.Where(r => r.Status == st);
            var ur = (urgency ?? "").Trim().ToUpperInvariant();
            if (ur != "" && ur != "ALL") rq = rq.Where(r => r.Urgency == ur);
            if (start.HasValue) rq = rq.Where(r => r.ReferralDate >= start.Value);
            if (end.HasValue) rq = rq.Where(r => r.ReferralDate <= end.Value);
            var cutoff = today.AddDays(-FeedbackOverdueDays);
            if (overdue) rq = rq.Where(r => r.Status == Pending && r.ReferralDate < cutoff);

            var rows = await (from r in rq
                              join p in _db.PatientRecords.IgnoreQueryFilters().AsNoTracking() on r.PatientRecordId equals p.Id
                              orderby r.ReferralDate descending, r.Id descending
                              select new { r, p }).Take(1000).ToListAsync();
            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim().ToLowerInvariant();
                rows = rows.Where(x => $"{x.p.LastName} {x.p.FirstName} {x.r.ReceivingFacility}".ToLowerInvariant().Contains(term)).ToList();
            }

            var all = await _db.Referrals.AsNoTracking()
                .Select(r => new { r.Status, r.Urgency, r.ReferralDate, r.ReturnVisitDate }).ToListAsync();
            return Ok(new
            {
                feedbackOverdueDays = FeedbackOverdueDays,
                summary = new
                {
                    pending = all.Count(r => r.Status == Pending),
                    feedbackOverdue = all.Count(r => r.Status == Pending && r.ReferralDate < cutoff),
                    urgentPending = all.Count(r => r.Status == Pending && r.Urgency != "ROUTINE"),
                    returnDue = all.Count(r => r.Status == Feedback && r.ReturnVisitDate.HasValue && r.ReturnVisitDate.Value <= today),
                    thisMonth = all.Count(r => r.Status != Cancelled && r.ReferralDate.Year == today.Year && r.ReferralDate.Month == today.Month)
                },
                rows = rows.Select(x => View(x.r, x.p))
            });
        }

        // GET /api/referrals/patient?recordId=12 : all referrals of this patient.
        [HttpGet("patient")]
        public async Task<IActionResult> ForPatient([FromQuery] int recordId)
        {
            var record = await _db.PatientRecords.AsNoTracking().FirstOrDefaultAsync(r => r.Id == recordId);
            if (record == null) return NotFound(new { error = "Patient record not found." });
            var same = await PatientIdentity.SamePatientRecordsAsync(_db, record);
            var ids = same.Select(r => r.Id).ToList();
            var list = await _db.Referrals.AsNoTracking().Where(r => ids.Contains(r.PatientRecordId))
                .OrderByDescending(r => r.ReferralDate).ThenByDescending(r => r.Id).ToListAsync();
            return Ok(new
            {
                patient = PatientView(record),
                referrals = list.Select(r => View(r, same.FirstOrDefault(p => p.Id == r.PatientRecordId)))
            });
        }

        // GET /api/referrals/5 : one referral with the patient (also for the printed slip).
        [HttpGet("{id:int}")]
        public async Task<IActionResult> One(int id)
        {
            var r = await _db.Referrals.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (r == null) return NotFound(new { error = "Referral not found." });
            var p = await _db.PatientRecords.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(x => x.Id == r.PatientRecordId);
            return Ok(View(r, p));
        }

        // POST /api/referrals
        [HttpPost]
        public async Task<IActionResult> Create([FromBody] ReferralRequest req)
        {
            var record = await _db.PatientRecords.AsNoTracking().FirstOrDefaultAsync(r => r.Id == req.RecordId);
            if (record == null) return BadRequest(new { error = "Open the patient's record first." });
            if (Validate(req, out var date, out var urgency, out var facility, out var address, out var reason, out var summary, out var transport) is { } error)
                return BadRequest(new { error });
            if (req.RequestId != null && await _db.Referrals.AsNoTracking().FirstOrDefaultAsync(r => r.RequestId == req.RequestId) is { } earlier)
                return Ok(View(earlier, record));
            var now = DateTime.Now;
            var r = new Referral
            {
                PatientRecordId = record.Id, ReferralDate = date, ReceivingFacility = facility!, FacilityAddress = address, Urgency = urgency,
                Reason = reason!, ClinicalSummary = summary, TransportNotes = transport, Status = Pending, RequestId = req.RequestId,
                CreatedAt = now, CreatedBy = CurrentUser, UpdatedAt = now, UpdatedBy = CurrentUser
            };
            _db.Referrals.Add(r);
            try { await _db.SaveChangesAsync(); }
            catch (DbUpdateException) when (req.RequestId != null)
            {
                // The same form was sent twice at once: return the one that was saved.
                _db.ChangeTracker.Clear();
                var saved = await _db.Referrals.AsNoTracking().FirstAsync(x => x.RequestId == req.RequestId);
                return Ok(View(saved, record));
            }
            return Ok(View(r, record));
        }

        // PUT /api/referrals/5 : edit while still pending (previous version kept).
        [HttpPut("{id:int}")]
        public async Task<IActionResult> Edit(int id, [FromBody] ReferralRequest req)
        {
            var r = await _db.Referrals.FirstOrDefaultAsync(x => x.Id == id);
            if (r == null) return NotFound(new { error = "Referral not found." });
            if (r.Status != Pending) return BadRequest(new { error = "Only a pending referral can be edited. Feedback can still be updated." });
            if (ChangedSince(r.UpdatedAt, req.ExpectedUpdatedAt)) return Conflict(new { error = StaleMessage, stale = true });
            if (Validate(req, out var date, out var urgency, out var facility, out var address, out var reason, out var summary, out var transport) is { } error)
                return BadRequest(new { error });
            Audit(r, "edit");
            r.ReferralDate = date; r.ReceivingFacility = facility!; r.FacilityAddress = address; r.Urgency = urgency;
            r.Reason = reason!; r.ClinicalSummary = summary; r.TransportNotes = transport;
            r.UpdatedAt = DateTime.Now; r.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(View(r, null));
        }

        public class FeedbackRequest
        {
            public string? FeedbackDate { get; set; }
            public string? FeedbackFrom { get; set; }
            public string? Notes { get; set; }
            public string? ReturnVisitDate { get; set; }
            public DateTime? ExpectedUpdatedAt { get; set; }
        }

        // POST /api/referrals/5/feedback : what the receiving facility reported.
        [HttpPost("{id:int}/feedback")]
        public async Task<IActionResult> RecordFeedback(int id, [FromBody] FeedbackRequest req)
        {
            var r = await _db.Referrals.FirstOrDefaultAsync(x => x.Id == id);
            if (r == null) return NotFound(new { error = "Referral not found." });
            if (r.Status is Cancelled or Closed) return BadRequest(new { error = "This referral is closed or cancelled." });
            if (ChangedSince(r.UpdatedAt, req.ExpectedUpdatedAt)) return Conflict(new { error = StaleMessage, stale = true });
            if (!TryDay(req.FeedbackDate, out var date)) return BadRequest(new { error = "Enter the date of the feedback." });
            if (date > DateTime.Today) return BadRequest(new { error = "The feedback date cannot be in the future." });
            if (date < r.ReferralDate) return BadRequest(new { error = "The feedback date is before the referral date." });
            if (!Text(req.FeedbackFrom, 150, out var from)) return BadRequest(new { error = "'From' must be 150 characters or fewer." });
            if (!Text(req.Notes, 2000, out var notes) || notes == null) return BadRequest(new { error = "Write the feedback (outcome as reported by the receiving facility)." });
            if (!OptDay(req.ReturnVisitDate, out var back)) return BadRequest(new { error = "Return visit must be a date (yyyy-MM-dd)." });
            if (back.HasValue && back < r.ReferralDate) return BadRequest(new { error = "The return visit cannot be before the referral date." });
            Audit(r, "feedback");
            r.Status = Feedback; r.FeedbackDate = date; r.FeedbackFrom = from; r.FeedbackNotes = notes; r.ReturnVisitDate = back;
            r.UpdatedAt = DateTime.Now; r.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(View(r, null));
        }

        public class NoteRequest { public string? Note { get; set; } public string? Reason { get; set; } }

        // POST /api/referrals/5/close : follow-up done (e.g. the patient came back).
        [HttpPost("{id:int}/close")]
        public async Task<IActionResult> Close(int id, [FromBody] NoteRequest req)
        {
            var r = await _db.Referrals.FirstOrDefaultAsync(x => x.Id == id);
            if (r == null) return NotFound(new { error = "Referral not found." });
            if (r.Status is Cancelled or Closed) return Conflict(new { error = "This referral is already closed or cancelled." });
            if (!Text(req.Note, 500, out var note)) return BadRequest(new { error = "The note must be 500 characters or fewer." });
            if (r.Status == Pending && note == null) return BadRequest(new { error = "No feedback was recorded. Write why the referral is being closed." });
            Audit(r, "close", note);
            r.Status = Closed; r.CloseNote = note; r.UpdatedAt = DateTime.Now; r.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(View(r, null));
        }

        // POST /api/referrals/5/cancel : not sent / not needed, with a reason.
        [HttpPost("{id:int}/cancel")]
        public async Task<IActionResult> Cancel(int id, [FromBody] NoteRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length > 255) return BadRequest(new { error = "A reason is required (up to 255 characters)." });
            var r = await _db.Referrals.FirstOrDefaultAsync(x => x.Id == id);
            if (r == null) return NotFound(new { error = "Referral not found." });
            if (r.Status != Pending) return Conflict(new { error = "Only a pending referral can be cancelled." });
            Audit(r, "cancel", req.Reason.Trim());
            r.Status = Cancelled; r.CancelReason = req.Reason.Trim(); r.UpdatedAt = DateTime.Now; r.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(View(r, null));
        }

        // GET /api/referrals/5/history : earlier versions.
        [HttpGet("{id:int}/history")]
        public async Task<IActionResult> History(int id)
        {
            var rows = await _db.ClinicalAudits.AsNoTracking().Where(a => a.Entity == "referral" && a.EntityId == id)
                .OrderByDescending(a => a.At).ThenByDescending(a => a.Id).Take(100).ToListAsync();
            return Ok(rows.Select(a => new { a.Action, a.By, a.At, a.Reason, before = a.Before }));
        }
    }
}
