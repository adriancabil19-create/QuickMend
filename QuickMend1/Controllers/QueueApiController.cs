using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MySqlConnector;
using QuickMend1.Data;
using QuickMend1.Models;
using System.Globalization;

namespace QuickMend1.Controllers
{
    // Receptionist "controls the queuing" - Admin can do everything too.
    // GetQueue/GetStats are also read by the public-facing display board
    // and the online-booking page, so those two actions are opened back
    // up with [AllowAnonymous] below.
    [ApiController]
    [Route("api/queue")]
    [Authorize(Roles = "Admin,Receptionist")]
    public class QueueApiController : ControllerBase
    {
        private readonly ApplicationDbContext _db;

        // Patients get priority-lane treatment, same rule the JS used to apply client-side.
        private static readonly string[] PriorityCategories = { "Senior Citizen", "PWD", "Pregnant" };
        private static readonly string[] ValidPatientCategories = { "Regular", "Senior Citizen", "PWD", "Pregnant" };

        public QueueApiController(ApplicationDbContext db)
        {
            _db = db;
        }

        public class NewTicketRequest
        {
            // Name: the registration forms send the three parts separately.
            // PatientName is only a fallback for older clients ("Last, First, M.I.").
            public string? LastName { get; set; }
            public string? FirstName { get; set; }
            public string? MiddleName { get; set; }
            public string? PatientName { get; set; }

            public string PatientCategory { get; set; } = "Regular";

            // Basic info typed on the registration form. This is saved
            // into the patient's record (Patient Records) automatically.
            public string? Bday { get; set; }       // yyyy-MM-dd
            public string? Age { get; set; }
            public string? Gender { get; set; }
            public string? Contact { get; set; }
            public string? Address { get; set; }
            public string? ReasonForVisit { get; set; }

            // Online registration only
            public string? PreferredDate { get; set; }
            public string? PreferredTime { get; set; }
        }

        private static string? Trunc(string? value, int max)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim();
            return value.Length <= max ? value : value.Substring(0, max);
        }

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

        // Fallback for the old single "Last Name, First Name, M.I." box.
        private static (string? last, string? first, string? middle) ParseName(string fullName)
        {
            var parts = fullName.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3) return (parts[0], parts[1], string.Join(" ", parts.Skip(2)));
            if (parts.Length == 2) return (parts[0], parts[1], null);
            return (fullName.Trim(), null, null);
        }

        private static (string last, string first, string? middle) ResolveName(NewTicketRequest req)
        {
            var last = Trunc(req.LastName, 100);
            var first = Trunc(req.FirstName, 100);
            var middle = Trunc(req.MiddleName, 100);
            if (last == null && first == null && !string.IsNullOrWhiteSpace(req.PatientName))
            {
                var parsed = ParseName(req.PatientName);
                last = Trunc(parsed.last, 100);
                first = Trunc(parsed.first, 100);
                middle = Trunc(parsed.middle, 100);
            }
            return (last ?? "", first ?? "", middle);
        }

        // Date of birth must be a real past date; returns it as yyyy-MM-dd.
        private static string? CleanBday(string? bday)
        {
            if (!DateTime.TryParseExact(bday, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var d)) return null;
            if (d.Date > DateTime.Today) return null;
            return d.ToString("yyyy-MM-dd");
        }

        private static string? ComputeAge(string? cleanBday)
        {
            if (cleanBday == null || !DateTime.TryParse(cleanBday, out var b)) return null;
            var today = DateTime.Today;
            var age = today.Year - b.Year;
            if (b.Date > today.AddYears(-age)) age--;
            return age < 0 ? null : age.ToString();
        }

        [HttpPost("walkin")]
        [AllowAnonymous]
        public async Task<IActionResult> AddWalkIn([FromBody] NewTicketRequest req)
        {
            var (last, first, _) = ResolveName(req);
            if (last == "" || first == "")
                return BadRequest(new { error = "Last name and first name are required." });
            if (!ValidPatientCategories.Contains(req.PatientCategory))
                return BadRequest(new { error = "Choose a valid patient category." });
            var ticket = await CreateTicketAsync("Walk-in", req);
            return Ok(ticket);
        }

        [HttpPost("online")]
        [AllowAnonymous]
        public async Task<IActionResult> AddOnline([FromBody] NewTicketRequest req)
        {
            var (last, first, _) = ResolveName(req);
            if (last == "" || first == "")
                return BadRequest(new { error = "Last name and first name are required." });
            if (!ValidPatientCategories.Contains(req.PatientCategory))
                return BadRequest(new { error = "Choose a valid patient category." });
            if (!DateTime.TryParseExact(req.PreferredDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var preferredDate) ||
                preferredDate.Date < DateTime.Today)
                return BadRequest(new { error = "Choose a valid visit date that is today or later." });
            if (!TimeSpan.TryParseExact(req.PreferredTime, @"hh\:mm", CultureInfo.InvariantCulture,
                    out _))
                return BadRequest(new { error = "Choose a valid preferred visit time." });

            var ticket = await CreateTicketAsync("Online", req);
            return Ok(ticket);
        }

        private async Task<QueueTicket> CreateTicketAsync(string type, NewTicketRequest req)
        {
            var prefix = type == "Walk-in" ? "W" : "ON";

            // Walk-ins are always for today. An online ticket belongs to the
            // day the patient picked (if it's today or later), so it shows
            // up in that day's queue list with its own numbering.
            var serviceDate = DateTime.Today;
            DateTime? preferredDate = DateTime.TryParseExact(req.PreferredDate, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var pd) ? pd.Date : null;
            if (type == "Online" && preferredDate.HasValue && preferredDate.Value >= DateTime.Today)
                serviceDate = preferredDate.Value;

            TimeSpan? preferredTime = TimeSpan.TryParseExact(req.PreferredTime, @"hh\:mm",
                CultureInfo.InvariantCulture, out var pt) ? pt : null;

            // Atomically bump the per-day, per-type counter. This single
            // statement is what actually prevents duplicate ticket numbers
            // (the bug the old localStorage-only version had) - MySQL
            // row-locks the counter row for the duration of the UPSERT, so
            // two requests arriving at the same instant, even from two
            // different PCs, still get different numbers.
            var conn = (MySqlConnection)_db.Database.GetDbConnection();
            await using var tx = await _db.Database.BeginTransactionAsync();
            var mysqlTransaction = (MySqlTransaction)tx.GetDbTransaction();

            int number;
            using (var upsert = new MySqlCommand(@"
                INSERT INTO daily_counters (service_date, ticket_type, last_number)
                VALUES (@date, @type, 1)
                ON DUPLICATE KEY UPDATE last_number = last_number + 1;",
                conn, mysqlTransaction))
            {
                upsert.Parameters.AddWithValue("@date", serviceDate);
                upsert.Parameters.AddWithValue("@type", type);
                await upsert.ExecuteNonQueryAsync();
            }

            using (var select = new MySqlCommand(@"
                SELECT last_number FROM daily_counters
                WHERE service_date = @date AND ticket_type = @type;",
                conn, mysqlTransaction))
            {
                select.Parameters.AddWithValue("@date", serviceDate);
                select.Parameters.AddWithValue("@type", type);
                number = Convert.ToInt32(await select.ExecuteScalarAsync());
            }

            var (last, first, middle) = ResolveName(req);
            var displayName = $"{last}, {first}" + (middle != null ? " " + middle : "");
            if (displayName.Length > 150) displayName = displayName.Substring(0, 150);

            var category = string.IsNullOrWhiteSpace(req.PatientCategory) ? "Regular" : req.PatientCategory;

            var ticket = new QueueTicket
            {
                QueueNum = $"{prefix}-{number:D2}",
                TicketType = type,
                PatientName = displayName,
                PatientCategory = category,
                Status = "WAITING",
                ServiceDate = serviceDate,
                PreferredDate = preferredDate,
                PreferredTime = preferredTime,
                CreatedAt = DateTime.Now
            };
            _db.QueueTickets.Add(ticket);

            // Save the patient's basic info as a record right away, so it
            // shows up in Patient Records. The hospital case number is left
            // empty on purpose - the nurse/doctor types it on the profile.
            // The reason for visit becomes the Chief Complaint.
            // (Ticket + record are saved together in one transaction.)
            var bday = CleanBday(req.Bday);
            _db.PatientRecords.Add(new PatientRecord
            {
                CaseNo = null,
                QueueNum = ticket.QueueNum,
                ServiceDate = serviceDate,
                FormType = "Registration",
                PatientType = Trunc(category, 30),
                LastName = last,
                FirstName = first,
                MiddleName = middle,
                Gender = Trunc(req.Gender, 20),
                Age = Trunc(req.Age, 10) ?? ComputeAge(bday),
                Bday = bday,
                Contact = Trunc(req.Contact, 30),
                Address = Trunc(req.Address, 255),
                ChiefComplaint = Trunc(req.ReasonForVisit, 2000),
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            });

            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return ticket;
        }

        // GET /api/queue?date=2026-09-02
        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> GetQueue([FromQuery] string? date)
        {
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });

            var tickets = await _db.QueueTickets
                .Where(t => t.ServiceDate == d && t.Status == "WAITING")
                .OrderBy(t => t.CreatedAt)
                .ToListAsync();

            // Walk-ins: priority lane first, then first come first served.
            var walkIn = tickets
                .Where(t => t.TicketType == "Walk-in")
                .OrderBy(t => PriorityCategories.Contains(t.PatientCategory) ? 0 : 1)
                .ThenBy(t => t.CreatedAt);

            // Online: in the order of the time the patient asked for, so the
            // receptionist knows who to call at what time.
            var online = tickets
                .Where(t => t.TicketType == "Online")
                .OrderBy(t => t.PreferredTime ?? TimeSpan.MaxValue)
                .ThenBy(t => t.CreatedAt);

            if (!User.IsInRole("Admin") && !User.IsInRole("Receptionist"))
            {
                return Ok(new
                {
                    walkIn = walkIn.Select(t => new
                    {
                        t.QueueNum,
                        t.TicketType,
                        t.Status,
                        t.ServiceDate,
                        t.CreatedAt
                    }),
                    online = online.Select(t => new
                    {
                        t.QueueNum,
                        t.TicketType,
                        t.Status,
                        t.ServiceDate,
                        t.PreferredDate,
                        t.PreferredTime,
                        t.CreatedAt
                    })
                });
            }

            return Ok(new { walkIn, online });
        }

        // GET /api/queue/stats?date=2026-09-02
        [HttpGet("stats")]
        [AllowAnonymous]
        public async Task<IActionResult> GetStats([FromQuery] string? date)
        {
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });
            var total = await _db.QueueTickets.CountAsync(t => t.ServiceDate == d);
            var pending = await _db.QueueTickets.CountAsync(t => t.ServiceDate == d && t.Status == "WAITING");
            var nowServing = await _db.QueueTickets
                .Where(t => t.ServiceDate == d && t.Status == "SERVED")
                .OrderByDescending(t => t.ServedAt)
                .Select(t => t.QueueNum)
                .FirstOrDefaultAsync();

            return Ok(new { total, pending, nowServing = nowServing ?? "--" });
        }

        // POST /api/queue/call/W-01?date=2026-09-02
        [HttpPost("call/{queueNum}")]
        public async Task<IActionResult> CallPatient(string queueNum, [FromQuery] string? date)
        {
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });
            var ticket = await _db.QueueTickets
                .FirstOrDefaultAsync(t => t.QueueNum == queueNum && t.ServiceDate == d);
            if (ticket == null) return NotFound(new { error = "Ticket not found for that date." });

            ticket.Status = "SERVED";
            ticket.ServedAt = DateTime.Now;
            await _db.SaveChangesAsync();
            return Ok(ticket);
        }
    }
}