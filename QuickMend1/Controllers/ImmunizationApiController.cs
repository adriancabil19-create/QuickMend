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
    // Child health: immunization doses and growth measurements.
    //   Admin, Nurse, Doctor ... view, record and correct doses and measurements
    //   Admin only ............. vaccine list; void a dose entered by mistake
    // There is no built-in vaccine schedule: the Admin lists the vaccines the
    // health center gives, and staff enter each dose's next due date.
    [ApiController]
    [Route("api/immunization")]
    [Authorize(Roles = "Admin,Nurse,Doctor")]
    public class ImmunizationApiController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        private readonly IConfiguration _config;
        public ImmunizationApiController(ApplicationDbContext db, IConfiguration config) { _db = db; _config = config; }

        private const string StaleMessage =
            "Someone else saved this after you opened it. Reload to see their changes, then enter yours again.";

        // Doses due within this many days count as "due soon" (Immunization:DueSoonDays, default 14).
        private int DueSoonDays =>
            int.TryParse(_config["Immunization:DueSoonDays"], out var d) && d is >= 1 and <= 90 ? d : 14;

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

        private static DateTime? Birthday(PatientRecord r) =>
            DateTime.TryParseExact(r.Bday, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var b) ? b : null;

        // "1 yr 3 mo", "5 mo", "3 wk" (age is shown, never judged).
        private static string? AgeText(DateTime? bday, DateTime on)
        {
            if (bday == null || bday > on) return null;
            var months = (on.Year - bday.Value.Year) * 12 + on.Month - bday.Value.Month - (on.Day < bday.Value.Day ? 1 : 0);
            if (months < 1) return $"{(int)(on - bday.Value).TotalDays / 7} wk";
            return months < 24 ? $"{months} mo" : $"{months / 12} yr{(months % 12 > 0 ? $" {months % 12} mo" : "")}";
        }

        // ---------------------------------------------------------------
        // Vaccine list (Admin)
        // ---------------------------------------------------------------

        [HttpGet("vaccines")]
        public async Task<IActionResult> Vaccines([FromQuery] bool includeInactive = false) =>
            Ok(await _db.Vaccines.AsNoTracking().Where(v => includeInactive || v.IsActive).OrderBy(v => v.Name).ToListAsync());

        public class VaccineRequest
        {
            public string? Name { get; set; }
            public int DosesInSeries { get; set; } = 1;
            public string? Notes { get; set; }
            public bool? IsActive { get; set; }
        }

        private static string? ValidateVaccine(VaccineRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Name) || req.Name.Trim().Length > 60) return "Enter the vaccine name (up to 60 characters).";
            if (req.DosesInSeries is < 1 or > 10) return "Doses in the series must be 1 to 10.";
            if (req.Notes is { Length: > 500 }) return "Notes must be 500 characters or fewer.";
            return null;
        }

        [HttpPost("vaccines")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> AddVaccine([FromBody] VaccineRequest req)
        {
            if (ValidateVaccine(req) is { } error) return BadRequest(new { error });
            var name = req.Name!.Trim();
            if (await _db.Vaccines.AnyAsync(v => v.Name == name)) return Conflict(new { error = "That vaccine is already in the list." });
            var now = DateTime.Now;
            var v = new Vaccine
            {
                Name = name, DosesInSeries = req.DosesInSeries, Notes = string.IsNullOrWhiteSpace(req.Notes) ? null : req.Notes.Trim(),
                IsActive = true, CreatedAt = now, CreatedBy = CurrentUser, UpdatedAt = now, UpdatedBy = CurrentUser
            };
            _db.Vaccines.Add(v);
            try { await _db.SaveChangesAsync(); }
            catch (DbUpdateException) { return Conflict(new { error = "That vaccine is already in the list." }); }
            return Ok(v);
        }

        [HttpPut("vaccines/{id:int}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> EditVaccine(int id, [FromBody] VaccineRequest req)
        {
            if (ValidateVaccine(req) is { } error) return BadRequest(new { error });
            var v = await _db.Vaccines.FindAsync(id);
            if (v == null) return NotFound(new { error = "Vaccine not found." });
            var name = req.Name!.Trim();
            if (await _db.Vaccines.AnyAsync(x => x.Id != id && x.Name == name)) return Conflict(new { error = "Another vaccine already has that name." });
            var highest = await _db.ImmunizationDoses.Where(d => d.VaccineId == id && !d.IsVoided).MaxAsync(d => (int?)d.DoseNumber) ?? 0;
            if (req.DosesInSeries < highest)
                return BadRequest(new { error = $"Dose {highest} of this vaccine is already recorded, so the series cannot have fewer than {highest} doses." });
            Audit("vaccine", v.Id, "edit", v);
            v.Name = name; v.DosesInSeries = req.DosesInSeries; v.Notes = string.IsNullOrWhiteSpace(req.Notes) ? null : req.Notes.Trim();
            if (req.IsActive.HasValue) v.IsActive = req.IsActive.Value;
            v.UpdatedAt = DateTime.Now; v.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(v);
        }

        // ---------------------------------------------------------------
        // One child
        // ---------------------------------------------------------------

        // GET /api/immunization/patient?recordId=12 : doses (all visits of this
        // patient), a summary per vaccine, and growth measurements.
        [HttpGet("patient")]
        public async Task<IActionResult> ForPatient([FromQuery] int recordId)
        {
            var record = await _db.PatientRecords.AsNoTracking().FirstOrDefaultAsync(r => r.Id == recordId);
            if (record == null) return NotFound(new { error = "Patient record not found." });
            var ids = (await PatientIdentity.SamePatientRecordsAsync(_db, record)).Select(r => r.Id).ToList();
            var vaccines = await _db.Vaccines.AsNoTracking().OrderBy(v => v.Name).ToListAsync();
            var doses = await _db.ImmunizationDoses.AsNoTracking().Where(d => ids.Contains(d.PatientRecordId))
                .OrderByDescending(d => d.DateGiven).ThenByDescending(d => d.Id).ToListAsync();
            var growth = await _db.GrowthMeasurements.AsNoTracking().Where(g => ids.Contains(g.PatientRecordId))
                .OrderByDescending(g => g.MeasuredOn).ThenByDescending(g => g.Id).ToListAsync();
            var bday = Birthday(record);
            var today = DateTime.Today;

            var summary = vaccines.Where(v => v.IsActive || doses.Any(d => d.VaccineId == v.Id && !d.IsVoided)).Select(v =>
            {
                var given = doses.Where(d => d.VaccineId == v.Id && !d.IsVoided).OrderBy(d => d.DoseNumber).ToList();
                var latest = given.OrderByDescending(d => d.DateGiven).ThenByDescending(d => d.DoseNumber).FirstOrDefault();
                var complete = given.Select(d => d.DoseNumber).Distinct().Count() >= v.DosesInSeries;
                var next = complete ? null : latest?.NextDueDate;
                return new
                {
                    vaccineId = v.Id, vaccine = v.Name, v.DosesInSeries, v.IsActive,
                    dosesGiven = given.Select(d => d.DoseNumber).Distinct().OrderBy(n => n).ToList(),
                    complete,
                    lastGiven = latest?.DateGiven.ToString("yyyy-MM-dd"),
                    nextDue = next?.ToString("yyyy-MM-dd"),
                    overdue = next.HasValue && next.Value < today,
                    suggestedDose = complete ? (int?)null : Enumerable.Range(1, v.DosesInSeries).FirstOrDefault(n => !given.Any(d => d.DoseNumber == n))
                };
            }).ToList();

            return Ok(new
            {
                patient = new
                {
                    recordId = record.Id, record.LastName, record.FirstName, record.MiddleName, record.Bday, record.Gender,
                    record.Contact, record.Address, age = AgeText(bday, today), visitCount = ids.Count
                },
                summary,
                doses = doses.Select(d => DoseView(d, vaccines.FirstOrDefault(v => v.Id == d.VaccineId), bday)),
                growth = growth.Select(g => GrowthView(g, bday))
            });
        }

        private static object DoseView(ImmunizationDose d, Vaccine? v, DateTime? bday) => new
        {
            d.Id, d.PatientRecordId, d.VaccineId, vaccine = v?.Name, dosesInSeries = v?.DosesInSeries, d.DoseNumber,
            dateGiven = d.DateGiven.ToString("yyyy-MM-dd"), ageAtDose = AgeText(bday, d.DateGiven),
            d.LotNo, d.Site, nextDueDate = d.NextDueDate?.ToString("yyyy-MM-dd"), d.Notes,
            d.IsVoided, d.VoidReason, d.CreatedAt, d.CreatedBy, d.UpdatedAt, d.UpdatedBy
        };

        private static object GrowthView(GrowthMeasurement g, DateTime? bday) => new
        {
            g.Id, g.PatientRecordId, measuredOn = g.MeasuredOn.ToString("yyyy-MM-dd"), ageAtMeasurement = AgeText(bday, g.MeasuredOn),
            g.WeightKg, g.HeightCm, g.HeadCm, g.MuacCm, g.Notes, g.CreatedAt, g.CreatedBy, g.UpdatedAt, g.UpdatedBy
        };

        // The record a dose/measurement belongs to: that day's visit of the
        // same patient when there is one, otherwise the record it was entered from.
        private static int RecordForDay(List<PatientRecord> same, PatientRecord from, DateTime day) =>
            same.Where(r => r.ServiceDate.Date == day).OrderByDescending(r => r.Id).Select(r => (int?)r.Id).FirstOrDefault() ?? from.Id;

        // ---------------------------------------------------------------
        // Doses
        // ---------------------------------------------------------------

        public class DoseRequest
        {
            public int RecordId { get; set; }               // create: any visit record of the child
            public int VaccineId { get; set; }
            public int DoseNumber { get; set; }
            public string? DateGiven { get; set; }
            public string? LotNo { get; set; }
            public string? Site { get; set; }
            public string? NextDueDate { get; set; }
            public string? Notes { get; set; }
            public DateTime? ExpectedUpdatedAt { get; set; } // edit only
        }

        private string? ValidateDose(DoseRequest req, Vaccine? vaccine, PatientRecord record, out DateTime given, out DateTime? next,
            out string? lot, out string? site, out string? notes)
        {
            next = null; lot = site = notes = null; given = default;
            if (vaccine == null) return "Choose the vaccine.";
            if (req.DoseNumber < 1 || req.DoseNumber > vaccine.DosesInSeries) return $"{vaccine.Name} has {vaccine.DosesInSeries} dose(s) in the series. Choose dose 1 to {vaccine.DosesInSeries}.";
            if (!TryDay(req.DateGiven, out given)) return "Enter the date given.";
            if (given > DateTime.Today) return "The date given cannot be in the future.";
            if (Birthday(record) is DateTime b && given < b) return "The date given is before the patient's birthday. Check both dates.";
            if (!OptDay(req.NextDueDate, out next)) return "Next due must be a date (yyyy-MM-dd).";
            if (next.HasValue && next <= given) return "The next due date must be after the date given.";
            if (next.HasValue && req.DoseNumber >= vaccine.DosesInSeries) return "This is the last dose of the series, so there is no next due date.";
            if (!Text(req.LotNo, 50, out lot) || !Text(req.Site, 30, out site) || !Text(req.Notes, 500, out notes)) return "Lot, site or notes is too long.";
            return null;
        }

        // POST /api/immunization/doses : a dose given.
        [HttpPost("doses")]
        public async Task<IActionResult> AddDose([FromBody] DoseRequest req)
        {
            var record = await _db.PatientRecords.AsNoTracking().FirstOrDefaultAsync(r => r.Id == req.RecordId);
            if (record == null) return BadRequest(new { error = "Open the patient's record first." });
            var vaccine = await _db.Vaccines.AsNoTracking().FirstOrDefaultAsync(v => v.Id == req.VaccineId);
            if (vaccine is { IsActive: false }) return BadRequest(new { error = "This vaccine is turned off in the vaccine list." });
            if (ValidateDose(req, vaccine, record, out var given, out var next, out var lot, out var site, out var notes) is { } error)
                return BadRequest(new { error });

            var same = await PatientIdentity.SamePatientRecordsAsync(_db, record);
            var ids = same.Select(r => r.Id).ToList();
            await using var tx = await _db.Database.BeginTransactionAsync();
            await PatientIdentity.LockPatientAsync(_db, same);
            if (await _db.ImmunizationDoses.AnyAsync(d => ids.Contains(d.PatientRecordId) && d.VaccineId == req.VaccineId && d.DoseNumber == req.DoseNumber && !d.IsVoided))
                return Conflict(new { error = $"{vaccine!.Name} dose {req.DoseNumber} is already recorded for this patient." });
            var now = DateTime.Now;
            var dose = new ImmunizationDose
            {
                PatientRecordId = RecordForDay(same, record, given), VaccineId = req.VaccineId, DoseNumber = req.DoseNumber,
                DateGiven = given, LotNo = lot, Site = site, NextDueDate = next, Notes = notes,
                CreatedAt = now, CreatedBy = CurrentUser, UpdatedAt = now, UpdatedBy = CurrentUser
            };
            _db.ImmunizationDoses.Add(dose);
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(DoseView(dose, vaccine, Birthday(record)));
        }

        // PUT /api/immunization/doses/5 : correct a dose (previous version kept).
        [HttpPut("doses/{id:int}")]
        public async Task<IActionResult> EditDose(int id, [FromBody] DoseRequest req)
        {
            var dose = await _db.ImmunizationDoses.FirstOrDefaultAsync(d => d.Id == id);
            if (dose == null) return NotFound(new { error = "Dose not found." });
            if (dose.IsVoided) return BadRequest(new { error = "This dose was voided and cannot be edited." });
            if (ChangedSince(dose.UpdatedAt, req.ExpectedUpdatedAt)) return Conflict(new { error = StaleMessage, stale = true });
            var record = await _db.PatientRecords.AsNoTracking().FirstAsync(r => r.Id == dose.PatientRecordId);
            var vaccine = await _db.Vaccines.AsNoTracking().FirstOrDefaultAsync(v => v.Id == req.VaccineId);
            if (ValidateDose(req, vaccine, record, out var given, out var next, out var lot, out var site, out var notes) is { } error)
                return BadRequest(new { error });
            var same = await PatientIdentity.SamePatientRecordsAsync(_db, record);
            var ids = same.Select(r => r.Id).ToList();
            if (await _db.ImmunizationDoses.AnyAsync(d => d.Id != id && ids.Contains(d.PatientRecordId) && d.VaccineId == req.VaccineId && d.DoseNumber == req.DoseNumber && !d.IsVoided))
                return Conflict(new { error = $"{vaccine!.Name} dose {req.DoseNumber} is already recorded for this patient." });
            Audit("immunization_dose", dose.Id, "edit", dose);
            dose.VaccineId = req.VaccineId; dose.DoseNumber = req.DoseNumber; dose.DateGiven = given;
            dose.PatientRecordId = RecordForDay(same, record, given);
            dose.LotNo = lot; dose.Site = site; dose.NextDueDate = next; dose.Notes = notes;
            dose.UpdatedAt = DateTime.Now; dose.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(DoseView(dose, vaccine, Birthday(record)));
        }

        public class ReasonRequest { public string? Reason { get; set; } }

        // POST /api/immunization/doses/5/void : Admin, for a dose entered by
        // mistake. It stays visible (crossed out) with the reason.
        [HttpPost("doses/{id:int}/void")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> VoidDose(int id, [FromBody] ReasonRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Reason) || req.Reason.Trim().Length > 255) return BadRequest(new { error = "A reason is required (up to 255 characters)." });
            var dose = await _db.ImmunizationDoses.FirstOrDefaultAsync(d => d.Id == id);
            if (dose == null) return NotFound(new { error = "Dose not found." });
            if (dose.IsVoided) return Conflict(new { error = "This dose is already voided." });
            Audit("immunization_dose", dose.Id, "void", dose, req.Reason.Trim());
            dose.IsVoided = true; dose.VoidReason = req.Reason.Trim();
            dose.UpdatedAt = DateTime.Now; dose.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(new { dose.Id, dose.IsVoided });
        }

        // ---------------------------------------------------------------
        // Growth
        // ---------------------------------------------------------------

        public class GrowthRequest
        {
            public int RecordId { get; set; }
            public string? MeasuredOn { get; set; }
            public decimal? WeightKg { get; set; }
            public decimal? HeightCm { get; set; }
            public decimal? HeadCm { get; set; }
            public decimal? MuacCm { get; set; }
            public string? Notes { get; set; }
            public DateTime? ExpectedUpdatedAt { get; set; }
        }

        // Typo checks only; no growth standard is applied.
        private static string? ValidateGrowth(GrowthRequest req, PatientRecord record, out DateTime on, out string? notes)
        {
            notes = null;
            if (!TryDay(req.MeasuredOn, out on)) return "Enter the date measured.";
            if (on > DateTime.Today) return "The date cannot be in the future.";
            if (Birthday(record) is DateTime b && on < b) return "The date is before the patient's birthday.";
            if (req.WeightKg == null && req.HeightCm == null && req.HeadCm == null && req.MuacCm == null) return "Enter at least one measurement.";
            if (req.WeightKg is <= 0 or > 200) return "Check the weight (kg).";
            if (req.HeightCm is < 20 or > 220) return "Check the length/height (cm).";
            if (req.HeadCm is < 20 or > 70) return "Check the head circumference (cm).";
            if (req.MuacCm is < 5 or > 50) return "Check the MUAC (cm).";
            if (!Text(req.Notes, 500, out notes)) return "Notes must be 500 characters or fewer.";
            return null;
        }

        [HttpPost("growth")]
        public async Task<IActionResult> AddGrowth([FromBody] GrowthRequest req)
        {
            var record = await _db.PatientRecords.AsNoTracking().FirstOrDefaultAsync(r => r.Id == req.RecordId);
            if (record == null) return BadRequest(new { error = "Open the patient's record first." });
            if (ValidateGrowth(req, record, out var on, out var notes) is { } error) return BadRequest(new { error });
            var same = await PatientIdentity.SamePatientRecordsAsync(_db, record);
            var now = DateTime.Now;
            var g = new GrowthMeasurement
            {
                PatientRecordId = RecordForDay(same, record, on), MeasuredOn = on, WeightKg = req.WeightKg, HeightCm = req.HeightCm,
                HeadCm = req.HeadCm, MuacCm = req.MuacCm, Notes = notes,
                CreatedAt = now, CreatedBy = CurrentUser, UpdatedAt = now, UpdatedBy = CurrentUser
            };
            _db.GrowthMeasurements.Add(g);
            await _db.SaveChangesAsync();
            return Ok(GrowthView(g, Birthday(record)));
        }

        [HttpPut("growth/{id:int}")]
        public async Task<IActionResult> EditGrowth(int id, [FromBody] GrowthRequest req)
        {
            var g = await _db.GrowthMeasurements.FirstOrDefaultAsync(x => x.Id == id);
            if (g == null) return NotFound(new { error = "Measurement not found." });
            if (ChangedSince(g.UpdatedAt, req.ExpectedUpdatedAt)) return Conflict(new { error = StaleMessage, stale = true });
            var record = await _db.PatientRecords.AsNoTracking().FirstAsync(r => r.Id == g.PatientRecordId);
            if (ValidateGrowth(req, record, out var on, out var notes) is { } error) return BadRequest(new { error });
            Audit("growth_measurement", g.Id, "edit", g);
            var same = await PatientIdentity.SamePatientRecordsAsync(_db, record);
            g.PatientRecordId = RecordForDay(same, record, on);
            g.MeasuredOn = on; g.WeightKg = req.WeightKg; g.HeightCm = req.HeightCm; g.HeadCm = req.HeadCm; g.MuacCm = req.MuacCm; g.Notes = notes;
            g.UpdatedAt = DateTime.Now; g.UpdatedBy = CurrentUser;
            await _db.SaveChangesAsync();
            return Ok(GrowthView(g, Birthday(record)));
        }

        // GET /api/immunization/history?entity=immunization_dose&id=5
        [HttpGet("history")]
        public async Task<IActionResult> History([FromQuery] string entity, [FromQuery] long id)
        {
            if (entity is not ("immunization_dose" or "growth_measurement" or "vaccine")) return BadRequest(new { error = "Unknown record type." });
            var rows = await _db.ClinicalAudits.AsNoTracking().Where(a => a.Entity == entity && a.EntityId == id)
                .OrderByDescending(a => a.At).ThenByDescending(a => a.Id).Take(100).ToListAsync();
            return Ok(rows.Select(a => new { a.Action, a.By, a.At, a.Reason, before = a.Before }));
        }

        // ---------------------------------------------------------------
        // Follow-up: doses due soon or overdue
        // ---------------------------------------------------------------

        // GET /api/immunization/due?q=santos&overdueOnly=false
        // For each patient and vaccine whose series is not complete: the next
        // due date staff set on the latest dose. Overdue = that date has passed.
        [HttpGet("due")]
        public async Task<IActionResult> Due([FromQuery] string? q, [FromQuery] bool overdueOnly = false)
        {
            var today = DateTime.Today;
            var soon = today.AddDays(DueSoonDays);
            var rows = await (from d in _db.ImmunizationDoses.AsNoTracking()
                              join r in _db.PatientRecords.AsNoTracking() on d.PatientRecordId equals r.Id
                              join v in _db.Vaccines.AsNoTracking() on d.VaccineId equals v.Id
                              where !d.IsVoided
                              select new { d, r, v }).Take(20000).ToListAsync();

            var items = rows
                .GroupBy(x => (Key: RecordsApiController.PatientKey(x.r), x.v.Id))
                .Select(g =>
                {
                    var latest = g.OrderByDescending(x => x.d.DateGiven).ThenByDescending(x => x.d.DoseNumber).First();
                    var doneCount = g.Select(x => x.d.DoseNumber).Distinct().Count();
                    var nextDose = Enumerable.Range(1, latest.v.DosesInSeries).FirstOrDefault(n => !g.Any(x => x.d.DoseNumber == n));
                    return new { latest, complete = doneCount >= latest.v.DosesInSeries, nextDose };
                })
                .Where(x => !x.complete && x.latest.d.NextDueDate.HasValue && x.latest.d.NextDueDate.Value <= soon)
                .Select(x => new
                {
                    recordId = x.latest.r.Id,
                    name = $"{x.latest.r.LastName}, {x.latest.r.FirstName}",
                    age = AgeText(Birthday(x.latest.r), today),
                    x.latest.r.Contact,
                    vaccine = x.latest.v.Name,
                    doseDue = x.nextDose,
                    dosesInSeries = x.latest.v.DosesInSeries,
                    lastGiven = x.latest.d.DateGiven.ToString("yyyy-MM-dd"),
                    dueDate = x.latest.d.NextDueDate!.Value.ToString("yyyy-MM-dd"),
                    overdue = x.latest.d.NextDueDate!.Value < today,
                    daysOverdue = x.latest.d.NextDueDate!.Value < today ? (int)(today - x.latest.d.NextDueDate!.Value).TotalDays : 0
                })
                .ToList();

            var summary = new { overdue = items.Count(i => i.overdue), dueSoon = items.Count(i => !i.overdue), dueSoonDays = DueSoonDays };
            if (overdueOnly) items = items.Where(i => i.overdue).ToList();
            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim().ToLowerInvariant();
                items = items.Where(i => i.name.ToLowerInvariant().Contains(term)).ToList();
            }
            return Ok(new { summary, items = items.OrderByDescending(i => i.overdue).ThenBy(i => i.dueDate).ToList() });
        }
    }
}
