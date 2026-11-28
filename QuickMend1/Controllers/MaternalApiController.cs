using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuickMend1.Data;
using QuickMend1.Models;
using QuickMend1.Services;

namespace QuickMend1.Controllers
{
    // Prenatal care: pregnancy records and prenatal visits.
    //   Admin, Nurse (midwife), Doctor ... view, start, edit, add visits, close
    //   Admin only ........................ reopen a closed pregnancy (reason)
    // Every edit, close and reopen keeps the previous version in
    // clinical_audit. The system stores what staff enter; it does not
    // compute risk or give clinical advice.
    [ApiController]
    [Route("api/maternal")]
    [Authorize(Roles = "Admin,Nurse,Doctor")]
    public partial class MaternalApiController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        public MaternalApiController(ApplicationDbContext db) { _db = db; }

        public const string Active = "ACTIVE", Delivered = "DELIVERED", Ended = "ENDED", Transferred = "TRANSFERRED";
        // Outcomes are facts staff record when closing a pregnancy record.
        public static readonly Dictionary<string, string[]> Outcomes = new()
        {
            [Delivered] = new[] { "Live birth", "Stillbirth" },
            [Ended] = new[] { "Pregnancy loss", "Other" },
            [Transferred] = new[] { "Transferred care", "Moved away" }
        };
        private const string StaleMessage =
            "Someone else saved this after you opened it. Reload to see their changes, then enter yours again.";

        private string? CurrentUser =>
            User.Identity?.Name is { } name ? (name.Length > 50 ? name[..50] : name) : null;

        private static bool TryDay(string? v, out DateTime d) =>
            DateTime.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d);

        // "" -> null, too long -> error.
        private static bool Text(string? v, int max, out string? value)
        {
            value = string.IsNullOrWhiteSpace(v) ? null : v.Trim();
            return value == null || value.Length <= max;
        }

        // Optional yyyy-MM-dd date; "" -> null.
        private static bool OptDay(string? v, out DateTime? value)
        {
            value = null;
            if (string.IsNullOrWhiteSpace(v)) return true;
            if (!TryDay(v, out var d)) return false;
            value = d;
            return true;
        }

        [GeneratedRegex(@"^\d{2,3}/\d{2,3}$")]
        private static partial Regex BpPattern();

        private void Audit(string entity, long id, string action, object before, string? reason = null) =>
            _db.ClinicalAudits.Add(new ClinicalAudit
            {
                Entity = entity, EntityId = id, Action = action, By = CurrentUser, At = DateTime.Now,
                Reason = reason is { Length: > 255 } ? reason[..255] : reason,
                Before = JsonSerializer.Serialize(before)
            });

        private static bool ChangedSince(DateTime saved, DateTime? loaded) =>
            loaded.HasValue && Math.Abs((saved - loaded.Value).TotalSeconds) >= 1;

        private Task<List<PatientRecord>> SamePatientRecordsAsync(PatientRecord record) =>
            PatientIdentity.SamePatientRecordsAsync(_db, record);

        // ---------------------------------------------------------------
        // One patient's pregnancies
        // ---------------------------------------------------------------

        // GET /api/maternal/patient?recordId=12 : the patient of that visit,
        // their pregnancy records (newest first) and each one's visits.
        [HttpGet("patient")]
        public async Task<IActionResult> ForPatient([FromQuery] int recordId)
        {
            var record = await _db.PatientRecords.AsNoTracking().FirstOrDefaultAsync(r => r.Id == recordId);
            if (record == null) return NotFound(new { error = "Patient record not found." });
            var records = await SamePatientRecordsAsync(record);
            var ids = records.Select(r => r.Id).ToList();
            var episodes = await _db.PregnancyEpisodes.AsNoTracking().Where(e => ids.Contains(e.AnchorRecordId))
                .OrderByDescending(e => e.Status == Active).ThenByDescending(e => e.CreatedAt).ToListAsync();
            var episodeIds = episodes.Select(e => e.Id).ToList();
            var visits = await _db.PrenatalVisits.AsNoTracking().Where(v => episodeIds.Contains(v.EpisodeId))
                .OrderByDescending(v => v.VisitDate).ToListAsync();
            return Ok(new
            {
                patient = new
                {
                    recordId = record.Id, record.LastName, record.FirstName, record.MiddleName, record.Bday,
                    age = RecordsApiController.AgeOf(record), record.Gender, record.Contact, record.Address,
                    visitCount = records.Count
                },
                episodes = episodes.Select(e => EpisodeView(e, visits.Where(v => v.EpisodeId == e.Id).ToList()))
            });
        }

        private static object EpisodeView(PregnancyEpisode e, List<PrenatalVisit> visits) => new
        {
            e.Id, e.AnchorRecordId, e.Status,
            lmp = e.Lmp?.ToString("yyyy-MM-dd"), edd = e.Edd?.ToString("yyyy-MM-dd"),
            e.Gravida, e.Para, e.ObstetricHistory, e.HighRisk, e.RiskNotes,
            e.Outcome, outcomeDate = e.OutcomeDate?.ToString("yyyy-MM-dd"), e.OutcomePlace, e.AttendedBy, e.OutcomeNotes,
            e.CreatedAt, e.CreatedBy, e.UpdatedAt, e.UpdatedBy,
            visits = visits.Select(VisitView)
        };

        private static object VisitView(PrenatalVisit v) => new
        {
            v.Id, v.EpisodeId, v.PatientRecordId, visitDate = v.VisitDate.ToString("yyyy-MM-dd"),
            v.GaWeeks, v.GaDays, v.BloodPressure, v.WeightKg, v.FundalHeightCm, v.FetalHeartRate,
            v.Findings, v.CareGiven, nextVisitDate = v.NextVisitDate?.ToString("yyyy-MM-dd"),
            v.CreatedAt, v.CreatedBy, v.UpdatedAt, v.UpdatedBy
        };

        public class EpisodeRequest
        {
            public int RecordId { get; set; }               // create only
            public string? Lmp { get; set; }
            public string? Edd { get; set; }
            public int? Gravida { get; set; }
            public int? Para { get; set; }
            public string? ObstetricHistory { get; set; }
            public bool HighRisk { get; set; }
            public string? RiskNotes { get; set; }
            public DateTime? ExpectedUpdatedAt { get; set; } // edit only
        }

        private static string? ValidateEpisode(EpisodeRequest req, out DateTime? lmp, out DateTime? edd, out string? history, out string? risk)
        {
            history = risk = null; edd = null;
            if (!OptDay(req.Lmp, out lmp)) return "LMP must be a date (yyyy-MM-dd).";
            if (!OptDay(req.Edd, out edd)) return "EDD must be a date (yyyy-MM-dd).";
            var today = DateTime.Today;
            if (lmp > today) return "The LMP cannot be in the future.";
            if (lmp < today.AddDays(-320)) return "The LMP is more than 10 months ago. Check the date.";
            if (edd < today.AddDays(-60) || edd > today.AddDays(320)) return "Check the EDD: it should be within the coming 10 months.";
            if (req.Gravida is < 0 or > 30 || req.Para is < 0 or > 30) return "Gravida and para must be between 0 and 30.";
            if (req.Gravida.HasValue && req.Para.HasValue && req.Para > req.Gravida) return "Para cannot be more than gravida.";
            if (!Text(req.ObstetricHistory, 1000, out history)) return "Obstetric history must be 1000 characters or fewer.";
            if (!Text(req.RiskNotes, 1000, out risk)) return "Risk notes must be 1000 characters or fewer.";
            if (req.HighRisk && risk == null) return "Write why this pregnancy is marked high risk.";
            return null;
        }

        // POST /api/maternal/episodes : start a pregnancy record from a visit.
        [HttpPost("episodes")]
        public async Task<IActionResult> Start([FromBody] EpisodeRequest req)
        {
            var record = await _db.PatientRecords.AsNoTracking().FirstOrDefaultAsync(r => r.Id == req.RecordId);
            if (record == null) return BadRequest(new { error = "Open the patient's visit record first." });
            if (string.Equals(record.Gender, "Male", StringComparison.OrdinalIgnoreCase))
                return BadRequest(new { error = "This patient's record says Male. Correct the sex on the profile first if it is wrong." });
            if (ValidateEpisode(req, out var lmp, out var edd, out var history, out var risk) is { } error) return BadRequest(new { error });

            var same = await SamePatientRecordsAsync(record);
            var ids = same.Select(r => r.Id).ToList();
            await using var tx = await _db.Database.BeginTransactionAsync();
            // Lock the patient first, so two staff cannot start two pregnancies
            // at once; the check below then sees the other's save.
            await PatientIdentity.LockPatientAsync(_db, same);
            if (await _db.PregnancyEpisodes.AnyAsync(e => ids.Contains(e.AnchorRecordId) && e.Status == Active))
                return Conflict(new { error = "This patient already has an active pregnancy record. Add a visit to it instead." });
            var now = DateTime.Now;
            var ep = new PregnancyEpisode
            {
                AnchorRecordId = record.Id, Status = Active, Lmp = lmp, Edd = edd, Gravida = req.Gravida, Para = req.Para,
                ObstetricHistory = history, HighRisk = req.HighRisk, RiskNotes = risk,
                CreatedAt = now, CreatedBy = CurrentUser, UpdatedAt = now, UpdatedBy = CurrentUser
            };
            _db.PregnancyEpisodes.Add(ep);
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(EpisodeView(ep, new()));
        }

        // PUT /api/maternal/episodes/3 : edit the pregnancy details.
        [HttpPut("episodes/{id:int}")]
        public async Task<IActionResult> Edit(int id, [FromBody] EpisodeRequest req)
        {
            var ep = await _db.PregnancyEpisodes.FirstOrDefaultAsync(e => e.Id == id);
            if (ep == null) return NotFound(new { error = "Pregnancy record not found." });
            if (ep.Status != Active) return BadRequest(new { error = "This pregnancy record is closed. The Admin can reopen it if it needs a correction." });
            if (ChangedSince(ep.UpdatedAt, req.ExpectedUpdatedAt)) return Conflict(new { error = StaleMessage, stale = true });
            if (ValidateEpisode(req, out var lmp, out var edd, out var history, out var risk) is { } error) return BadRequest(new { error });
            Audit("pregnancy_episode", ep.Id, "edit", ep);
            ep.Lmp = lmp; ep.Edd = edd; ep.Gravida = req.Gravida; ep.Para = req.Para;
            ep.ObstetricHistory = history; ep.HighRisk = req.HighRisk; ep.RiskNotes = risk;
            ep.UpdatedAt = DateTime.Now; ep.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(EpisodeView(ep, await _db.PrenatalVisits.AsNoTracking().Where(v => v.EpisodeId == id).OrderByDescending(v => v.VisitDate).ToListAsync()));
        }

        public class CloseRequest
        {
            public string? Status { get; set; }         // DELIVERED, ENDED, TRANSFERRED
            public string? Outcome { get; set; }
            public string? OutcomeDate { get; set; }
            public string? Place { get; set; }
            public string? AttendedBy { get; set; }
            public string? Notes { get; set; }
        }

        // POST /api/maternal/episodes/3/close : record how the pregnancy ended.
        [HttpPost("episodes/{id:int}/close")]
        public async Task<IActionResult> Close(int id, [FromBody] CloseRequest req)
        {
            var status = (req.Status ?? "").Trim().ToUpperInvariant();
            if (!Outcomes.TryGetValue(status, out var allowed)) return BadRequest(new { error = "Choose Delivered, Ended or Transferred." });
            if (req.Outcome == null || !allowed.Contains(req.Outcome)) return BadRequest(new { error = "Choose the outcome: " + string.Join(", ", allowed) + "." });
            if (!TryDay(req.OutcomeDate, out var date)) return BadRequest(new { error = "Enter the date." });
            if (date > DateTime.Today) return BadRequest(new { error = "The date cannot be in the future." });
            if (!Text(req.Place, 100, out var place) || !Text(req.AttendedBy, 100, out var attended) || !Text(req.Notes, 1000, out var notes))
                return BadRequest(new { error = "Place, attended by or notes is too long." });
            var ep = await _db.PregnancyEpisodes.FirstOrDefaultAsync(e => e.Id == id);
            if (ep == null) return NotFound(new { error = "Pregnancy record not found." });
            if (ep.Status != Active) return Conflict(new { error = "This pregnancy record is already closed." });
            Audit("pregnancy_episode", ep.Id, "close", ep);
            ep.Status = status; ep.Outcome = req.Outcome; ep.OutcomeDate = date;
            ep.OutcomePlace = place; ep.AttendedBy = attended; ep.OutcomeNotes = notes;
            ep.UpdatedAt = DateTime.Now; ep.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(new { ep.Id, ep.Status });
        }

        public class ReasonRequest { public string? Reason { get; set; } }

        // POST /api/maternal/episodes/3/reopen : Admin, for a record closed by mistake.
        [HttpPost("episodes/{id:int}/reopen")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Reopen(int id, [FromBody] ReasonRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length > 255) return BadRequest(new { error = "A reason is required (up to 255 characters)." });
            var ep = await _db.PregnancyEpisodes.FirstOrDefaultAsync(e => e.Id == id);
            if (ep == null) return NotFound(new { error = "Pregnancy record not found." });
            if (ep.Status == Active) return Conflict(new { error = "This pregnancy record is already active." });
            var all = await _db.PregnancyEpisodes.Where(e => e.Status == Active).Select(e => e.AnchorRecordId).ToListAsync();
            var anchor = await _db.PatientRecords.AsNoTracking().FirstAsync(r => r.Id == ep.AnchorRecordId);
            var ids = (await SamePatientRecordsAsync(anchor)).Select(r => r.Id).ToHashSet();
            if (all.Any(ids.Contains)) return Conflict(new { error = "This patient already has another active pregnancy record." });
            Audit("pregnancy_episode", ep.Id, "reopen", ep, req.Reason.Trim());
            ep.Status = Active; ep.Outcome = null; ep.OutcomeDate = null; ep.OutcomePlace = null; ep.AttendedBy = null; ep.OutcomeNotes = null;
            ep.UpdatedAt = DateTime.Now; ep.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(new { ep.Id, ep.Status });
        }

        // ---------------------------------------------------------------
        // Prenatal visits
        // ---------------------------------------------------------------

        public class VisitRequest
        {
            public string? VisitDate { get; set; }
            public int? GaWeeks { get; set; }
            public int? GaDays { get; set; }
            public string? BloodPressure { get; set; }
            public decimal? WeightKg { get; set; }
            public decimal? FundalHeightCm { get; set; }
            public int? FetalHeartRate { get; set; }
            public string? Findings { get; set; }
            public string? CareGiven { get; set; }
            public string? NextVisitDate { get; set; }
            public DateTime? ExpectedUpdatedAt { get; set; }
        }

        // Plausibility checks only (typos), not clinical judgement.
        private static string? ValidateVisit(VisitRequest req, out DateTime date, out DateTime? next, out string? bp,
            out string? findings, out string? care)
        {
            next = null; bp = findings = care = null;
            if (!TryDay(req.VisitDate, out date)) return "Enter the visit date.";
            if (date > DateTime.Today) return "The visit date cannot be in the future.";
            if (!OptDay(req.NextVisitDate, out next)) return "Next visit must be a date (yyyy-MM-dd).";
            if (next.HasValue && next <= date) return "The next visit must be after this visit.";
            if (req.GaWeeks is < 0 or > 45 || req.GaDays is < 0 or > 6) return "Age of gestation: weeks 0 to 45, days 0 to 6.";
            if (req.GaDays.HasValue && !req.GaWeeks.HasValue) return "Enter the weeks of gestation too.";
            if (!Text(req.BloodPressure, 10, out bp) || (bp != null && !BpPattern().IsMatch(bp))) return "Blood pressure must look like 110/70.";
            if (req.WeightKg is < 20 or > 250) return "Check the weight (kg).";
            if (req.FundalHeightCm is < 0 or > 60) return "Check the fundal height (cm).";
            if (req.FetalHeartRate is < 50 or > 250) return "Check the fetal heart rate (beats per minute).";
            if (!Text(req.Findings, 1000, out findings) || !Text(req.CareGiven, 1000, out care)) return "Findings or care given is too long (1000 characters).";
            return null;
        }

        // POST /api/maternal/episodes/3/visits : one prenatal visit per day.
        [HttpPost("episodes/{id:int}/visits")]
        public async Task<IActionResult> AddVisit(int id, [FromBody] VisitRequest req)
        {
            if (ValidateVisit(req, out var date, out var next, out var bp, out var findings, out var care) is { } error) return BadRequest(new { error });
            var ep = await _db.PregnancyEpisodes.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id);
            if (ep == null) return NotFound(new { error = "Pregnancy record not found." });
            if (ep.Status != Active) return BadRequest(new { error = "This pregnancy record is closed." });
            if (await _db.PrenatalVisits.AnyAsync(v => v.EpisodeId == id && v.VisitDate == date))
                return Conflict(new { error = "A visit is already recorded for that day. Edit it instead." });

            // Link to that day's visit record of the same patient, if registered.
            var anchor = await _db.PatientRecords.AsNoTracking().FirstAsync(r => r.Id == ep.AnchorRecordId);
            var sameDay = (await SamePatientRecordsAsync(anchor)).Where(r => r.ServiceDate.Date == date).OrderByDescending(r => r.Id).FirstOrDefault();
            var now = DateTime.Now;
            var visit = new PrenatalVisit
            {
                EpisodeId = id, PatientRecordId = sameDay?.Id, VisitDate = date, GaWeeks = req.GaWeeks, GaDays = req.GaDays,
                BloodPressure = bp, WeightKg = req.WeightKg, FundalHeightCm = req.FundalHeightCm, FetalHeartRate = req.FetalHeartRate,
                Findings = findings, CareGiven = care, NextVisitDate = next,
                CreatedAt = now, CreatedBy = CurrentUser, UpdatedAt = now, UpdatedBy = CurrentUser
            };
            _db.PrenatalVisits.Add(visit);
            try { await _db.SaveChangesAsync(); }
            catch (DbUpdateException) { return Conflict(new { error = "A visit is already recorded for that day. Edit it instead." }); }
            return Ok(VisitView(visit));
        }

        // PUT /api/maternal/visits/9 : correct a visit (previous version kept).
        [HttpPut("visits/{id:int}")]
        public async Task<IActionResult> EditVisit(int id, [FromBody] VisitRequest req)
        {
            if (ValidateVisit(req, out var date, out var next, out var bp, out var findings, out var care) is { } error) return BadRequest(new { error });
            var visit = await _db.PrenatalVisits.FirstOrDefaultAsync(v => v.Id == id);
            if (visit == null) return NotFound(new { error = "Visit not found." });
            var status = await _db.PregnancyEpisodes.Where(e => e.Id == visit.EpisodeId).Select(e => e.Status).FirstAsync();
            if (status != Active) return BadRequest(new { error = "This pregnancy record is closed. The Admin can reopen it if it needs a correction." });
            if (ChangedSince(visit.UpdatedAt, req.ExpectedUpdatedAt)) return Conflict(new { error = StaleMessage, stale = true });
            if (date != visit.VisitDate && await _db.PrenatalVisits.AnyAsync(v => v.EpisodeId == visit.EpisodeId && v.VisitDate == date && v.Id != id))
                return Conflict(new { error = "A visit is already recorded for that day." });
            Audit("prenatal_visit", visit.Id, "edit", visit);
            visit.VisitDate = date; visit.GaWeeks = req.GaWeeks; visit.GaDays = req.GaDays; visit.BloodPressure = bp;
            visit.WeightKg = req.WeightKg; visit.FundalHeightCm = req.FundalHeightCm; visit.FetalHeartRate = req.FetalHeartRate;
            visit.Findings = findings; visit.CareGiven = care; visit.NextVisitDate = next;
            visit.UpdatedAt = DateTime.Now; visit.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(VisitView(visit));
        }

        // GET /api/maternal/history?entity=prenatal_visit&id=9 : earlier versions.
        [HttpGet("history")]
        public async Task<IActionResult> History([FromQuery] string entity, [FromQuery] long id)
        {
            if (entity != "pregnancy_episode" && entity != "prenatal_visit") return BadRequest(new { error = "Unknown record type." });
            var rows = await _db.ClinicalAudits.AsNoTracking().Where(a => a.Entity == entity && a.EntityId == id)
                .OrderByDescending(a => a.At).ThenByDescending(a => a.Id).Take(100).ToListAsync();
            return Ok(rows.Select(a => new { a.Action, a.By, a.At, a.Reason, before = a.Before }));
        }

        // ---------------------------------------------------------------
        // Registry and follow-up
        // ---------------------------------------------------------------

        // GET /api/maternal/registry?status=ACTIVE&highRisk=true&overdue=true&q=santos
        // Pregnant patients with their latest visit and next scheduled visit.
        // "Overdue" = the next visit date staff set has passed with no newer visit.
        [HttpGet("registry")]
        public async Task<IActionResult> Registry([FromQuery] string? status, [FromQuery] bool highRisk = false,
            [FromQuery] bool overdue = false, [FromQuery] string? q = null)
        {
            var st = string.IsNullOrWhiteSpace(status) ? Active : status.Trim().ToUpperInvariant();
            var eps = _db.PregnancyEpisodes.AsNoTracking();
            if (st != "ALL") eps = eps.Where(e => e.Status == st);
            if (highRisk) eps = eps.Where(e => e.HighRisk);
            var list = await (from e in eps
                              join r in _db.PatientRecords.IgnoreQueryFilters().AsNoTracking() on e.AnchorRecordId equals r.Id
                              select new { e, r }).Take(2000).ToListAsync();
            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim().ToLowerInvariant();
                list = list.Where(x => ($"{x.r.LastName} {x.r.FirstName}").ToLowerInvariant().Contains(term)).ToList();
            }
            var ids = list.Select(x => x.e.Id).ToList();
            var visits = await _db.PrenatalVisits.AsNoTracking().Where(v => ids.Contains(v.EpisodeId))
                .Select(v => new { v.EpisodeId, v.VisitDate, v.NextVisitDate, v.GaWeeks, v.GaDays }).ToListAsync();
            var today = DateTime.Today;
            var rows = list.Select(x =>
            {
                var last = visits.Where(v => v.EpisodeId == x.e.Id).OrderByDescending(v => v.VisitDate).FirstOrDefault();
                var nextDue = last?.NextVisitDate;
                var isOverdue = x.e.Status == Active && nextDue.HasValue && nextDue.Value < today;
                return new
                {
                    episodeId = x.e.Id, recordId = x.r.Id, x.e.Status,
                    name = $"{x.r.LastName}, {x.r.FirstName}", age = RecordsApiController.AgeOf(x.r), x.r.Contact, x.r.Address,
                    x.e.Gravida, x.e.Para, x.e.HighRisk,
                    lmp = x.e.Lmp?.ToString("yyyy-MM-dd"), edd = x.e.Edd?.ToString("yyyy-MM-dd"),
                    visits = visits.Count(v => v.EpisodeId == x.e.Id),
                    lastVisit = last?.VisitDate.ToString("yyyy-MM-dd"),
                    lastGa = last?.GaWeeks == null ? null : $"{last.GaWeeks}w{(last.GaDays is int d ? $" {d}d" : "")}",
                    nextVisit = nextDue?.ToString("yyyy-MM-dd"),
                    overdue = isOverdue,
                    daysOverdue = isOverdue ? (int)(today - nextDue!.Value).TotalDays : 0,
                    x.e.Outcome, outcomeDate = x.e.OutcomeDate?.ToString("yyyy-MM-dd")
                };
            }).Where(r => !overdue || r.overdue)
              .OrderByDescending(r => r.overdue).ThenByDescending(r => r.HighRisk).ThenBy(r => r.edd ?? "9999").ToList();

            var active = await _db.PregnancyEpisodes.AsNoTracking().Where(e => e.Status == Active)
                .Select(e => new { e.Id, e.HighRisk, e.Edd }).ToListAsync();
            var activeIds = active.Select(a => a.Id).ToList();
            var lastNext = (await _db.PrenatalVisits.AsNoTracking().Where(v => activeIds.Contains(v.EpisodeId))
                    .Select(v => new { v.EpisodeId, v.VisitDate, v.NextVisitDate }).ToListAsync())
                .GroupBy(v => v.EpisodeId).Select(g => g.OrderByDescending(v => v.VisitDate).First().NextVisitDate);
            return Ok(new
            {
                summary = new
                {
                    active = active.Count,
                    highRisk = active.Count(a => a.HighRisk),
                    overdue = lastNext.Count(n => n.HasValue && n.Value < today),
                    dueWithin30Days = active.Count(a => a.Edd.HasValue && a.Edd.Value >= today && a.Edd.Value <= today.AddDays(30))
                },
                rows
            });
        }
    }
}
