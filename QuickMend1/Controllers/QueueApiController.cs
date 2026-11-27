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

            // Online registration only: the day the patient plans to visit.
            // There is no time: a request does not reserve a time slot.
            public string? PreferredDate { get; set; }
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

            // How many patients CALL NEXT would serve before this one right
            // now (printed on the ticket). Priority patients or online
            // appointments arriving later can still change it.
            var waiting = await _db.QueueTickets.AsNoTracking()
                .Where(t => t.ServiceDate == ticket.ServiceDate && t.Status == Waiting)
                .ToListAsync();
            var ahead = Math.Max(0, OrderForCallNext(waiting, DateTime.Now).FindIndex(t => t.Id == ticket.Id));

            return Ok(new
            {
                ticket.QueueNum,
                ticket.TicketType,
                ticket.PatientCategory,
                ticket.Status,
                ticket.ServiceDate,
                ticket.CreatedAt,
                ahead
            });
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
                // Online requests wait for staff to check and confirm them,
                // then are checked in on arrival; walk-ins join the line directly.
                Status = type == "Online" ? Pending : Waiting,
                ServiceDate = serviceDate,
                PreferredDate = preferredDate,
                PreferredTime = null, // no time slots; column kept for older tickets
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

        // ---------------------------------------------------------------
        // Ticket statuses
        //   Walk-in : WAITING -> SERVED | NO_SHOW | CANCELLED
        //   Online  : PENDING -> CONFIRMED | DECLINED
        //             CONFIRMED -> WAITING (checked in on arrival) | NO_SHOW | CANCELLED
        //             WAITING -> SERVED | NO_SHOW | CANCELLED
        //   NO_SHOW / CANCELLED -> WAITING ("re-queue": the patient is here now)
        // Walk-in and online are separate lanes with their own numbering,
        // their own "now serving" and their own list.
        // ---------------------------------------------------------------
        private const string Pending = "PENDING", Confirmed = "CONFIRMED", Waiting = "WAITING",
            Served = "SERVED", NoShow = "NO_SHOW", Cancelled = "CANCELLED", Declined = "DECLINED";

        private static readonly string[] ClosedStatuses = { NoShow, Cancelled, Declined };

        public class StatusChangeRequest
        {
            public string? Reason { get; set; }
        }

        private static object PublicView(QueueTicket t) => new
        {
            t.QueueNum,
            t.TicketType,
            t.Status,
            t.ServiceDate,
            t.CreatedAt
        };

        // GET /api/queue?date=2026-09-02
        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> GetQueue([FromQuery] string? date)
        {
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });

            var tickets = await _db.QueueTickets
                .Where(t => t.ServiceDate == d && t.Status != Served)
                .ToListAsync();

            // Walk-in lane: priority patients first, then first come first served.
            var walkIn = tickets
                .Where(t => t.TicketType == "Walk-in" && t.Status == Waiting)
                .OrderBy(t => PriorityCategories.Contains(t.PatientCategory) ? 0 : 1)
                .ThenBy(t => t.CreatedAt)
                .ToList();

            // Online lane: checked-in patients first (by appointment time, or
            // arrival time if they came late); then confirmed appointments not
            // here yet, by appointment time; then requests the receptionist
            // still has to call and schedule, oldest first.
            var online = tickets
                .Where(t => t.TicketType == "Online" && (t.Status == Waiting || t.Status == Confirmed || t.Status == Pending))
                .OrderBy(t => t.Status == Waiting ? 0 : t.Status == Confirmed ? 1 : 2)
                .ThenBy(t => t.Status == Waiting ? EffectiveQueueTime(t)
                           : t.Status == Confirmed ? (ScheduledAt(t) ?? t.CreatedAt)
                           : t.CreatedAt)
                .ToList();

            // Logged-in staff (including the nurse's/doctor's read-only queue
            // panel) see names; the public display board only sees ticket
            // numbers of patients actually in line.
            var isStaff = User.IsInRole("Admin") || User.IsInRole("Receptionist") ||
                          User.IsInRole("Nurse") || User.IsInRole("Doctor");
            if (!isStaff)
            {
                return Ok(new
                {
                    walkIn = walkIn.Select(PublicView),
                    online = online.Where(t => t.Status == Waiting).Select(PublicView)
                });
            }

            var closed = tickets
                .Where(t => ClosedStatuses.Contains(t.Status))
                .OrderByDescending(t => t.StatusUpdatedAt ?? t.CreatedAt)
                .ToList();

            var details = await RegistrationDetailsAsync(tickets);
            return Ok(new
            {
                walkIn = walkIn.Select(t => StaffView(t, details)),
                online = online.Select(t => StaffView(t, details)),
                closed = closed.Select(t => StaffView(t, details))
            });
        }

        // A seven-day date overview for staff monitoring online requests.
        // It returns counts only; patient details remain in the selected day's queue.
        [HttpGet("appointments/summary")]
        public async Task<IActionResult> GetAppointmentSummary([FromQuery] string? from, [FromQuery] int days = 7)
        {
            if (!TryParseServiceDate(from, out var startDate))
                return BadRequest(new { error = "Start date must use the yyyy-MM-dd format." });
            if (days is < 1 or > 31)
                return BadRequest(new { error = "Days must be between 1 and 31." });

            var endDate = startDate.Date.AddDays(days);
            var pendingTotal = await _db.QueueTickets.AsNoTracking()
                .CountAsync(t => t.TicketType == "Online" && t.Status == Pending);
            var summary = await _db.QueueTickets.AsNoTracking()
                .Where(t => t.TicketType == "Online" &&
                            t.ServiceDate >= startDate.Date && t.ServiceDate < endDate &&
                            (t.Status == Pending || t.Status == Confirmed || t.Status == Waiting))
                .GroupBy(t => t.ServiceDate)
                .Select(group => new
                {
                    date = group.Key,
                    pending = group.Count(t => t.Status == Pending),
                    scheduled = group.Count(t => t.Status == Confirmed),
                    checkedIn = group.Count(t => t.Status == Waiting)
                })
                .OrderBy(day => day.date)
                .ToListAsync();

            return Ok(new
            {
                pendingTotal,
                days = summary.Select(day => new
                {
                    date = day.date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    day.pending,
                    day.scheduled,
                    day.checkedIn
                })
            });
        }

        // Contact number and reason for visit typed at registration live on
        // the patient's registration record; staff need them to call the
        // patient (e.g. to agree on an online appointment time).
        private async Task<Dictionary<(string, DateTime), (string? Contact, string? Reason)>> RegistrationDetailsAsync(
            IReadOnlyCollection<QueueTicket> tickets)
        {
            var result = new Dictionary<(string, DateTime), (string?, string?)>();
            if (tickets.Count == 0) return result;
            var nums = tickets.Select(t => t.QueueNum).Distinct().ToList();
            var dates = tickets.Select(t => t.ServiceDate.Date).Distinct().ToList();
            var rows = await _db.PatientRecords.AsNoTracking()
                .Where(r => r.FormType == "Registration" && r.QueueNum != null &&
                            nums.Contains(r.QueueNum) && dates.Contains(r.ServiceDate))
                .Select(r => new { r.QueueNum, r.ServiceDate, r.Contact, r.ChiefComplaint })
                .ToListAsync();
            foreach (var r in rows)
                result[(r.QueueNum!, r.ServiceDate.Date)] = (r.Contact, r.ChiefComplaint);
            return result;
        }

        private static object StaffView(QueueTicket t, Dictionary<(string, DateTime), (string? Contact, string? Reason)> details)
        {
            details.TryGetValue((t.QueueNum, t.ServiceDate.Date), out var d);
            return new
            {
                t.Id,
                t.QueueNum,
                t.TicketType,
                t.PatientName,
                t.PatientCategory,
                t.Status,
                t.ServiceDate,
                t.PreferredDate,
                t.ScheduledTime,
                t.CreatedAt,
                t.ServedAt,
                t.StatusUpdatedAt,
                t.StatusUpdatedBy,
                t.StatusNote,
                contact = d.Contact,
                reasonForVisit = d.Reason
            };
        }

        // GET /api/queue/stats?date=2026-09-02
        [HttpGet("stats")]
        [AllowAnonymous]
        public async Task<IActionResult> GetStats([FromQuery] string? date)
        {
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });

            var day = await _db.QueueTickets
                .Where(t => t.ServiceDate == d)
                .Select(t => new { t.TicketType, t.Status, t.CreatedAt, t.ServedAt, t.QueueNum })
                .ToListAsync();

            int Count(string type, params string[] statuses) =>
                day.Count(t => t.TicketType == type && statuses.Contains(t.Status));

            string NowServing(string type) => day
                .Where(t => t.TicketType == type && t.Status == Served && t.ServedAt != null)
                .OrderByDescending(t => t.ServedAt)
                .Select(t => t.QueueNum)
                .FirstOrDefault() ?? "--";

            // Average Waiting Time = total waiting time / number of patients,
            // using walk-ins served that day (registration -> called).
            // Online tickets are excluded: they are booked ahead of the visit,
            // so their registration time is not when they started waiting.
            var servedWalkIns = day
                .Where(t => t.TicketType == "Walk-in" && t.Status == Served && t.ServedAt != null)
                .ToList();
            double? avgWaitMinutes = servedWalkIns.Count == 0
                ? null
                : Math.Round(servedWalkIns.Average(t => Math.Max(0, (t.ServedAt!.Value - t.CreatedAt).TotalMinutes)), 1);

            var nowServingWalkIn = NowServing("Walk-in");
            var nowServingOnline = NowServing("Online");
            var latest = day
                .Where(t => t.Status == Served && t.ServedAt != null)
                .OrderByDescending(t => t.ServedAt)
                .Select(t => t.QueueNum)
                .FirstOrDefault();

            return Ok(new
            {
                total = day.Count(t => t.Status != Declined),
                pending = day.Count(t => t.Status == Waiting),
                awaitingConfirmation = Count("Online", Pending),
                walkIn = new
                {
                    waiting = Count("Walk-in", Waiting),
                    served = Count("Walk-in", Served),
                    nowServing = nowServingWalkIn
                },
                online = new
                {
                    toConfirm = Count("Online", Pending),
                    booked = Count("Online", Confirmed),
                    arrived = Count("Online", Waiting),
                    served = Count("Online", Served),
                    nowServing = nowServingOnline
                },
                noShow = day.Count(t => t.Status == NoShow),
                cancelled = day.Count(t => t.Status == Cancelled),
                avgWaitMinutes,
                servedCount = servedWalkIns.Count,
                nowServing = latest ?? "--"
            });
        }

        // Public monitor data contains ticket numbers only and follows the
        // same combined call order used by CALL NEXT.
        [HttpGet("monitor")]
        [AllowAnonymous]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public async Task<IActionResult> GetLiveMonitor([FromQuery] string? date)
        {
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });

            var day = await _db.QueueTickets.AsNoTracking()
                .Where(t => t.ServiceDate == d && (t.Status == Waiting || t.Status == Served))
                .ToListAsync();
            var nowServing = day
                .Where(t => t.Status == Served && t.ServedAt != null)
                .OrderByDescending(t => t.ServedAt)
                .Select(t => t.QueueNum)
                .FirstOrDefault() ?? "--";
            var now = DateTime.Now;
            var next = OrderForCallNext(day.Where(t => t.Status == Waiting), now)
                .Take(5)
                .Select(t => new { t.QueueNum })
                .ToList();

            return Ok(new
            {
                serviceDate = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                nowServing,
                next
            });
        }

        // GET /api/queue/search?q=dela cruz
        // For a patient who lost/forgot their ticket: finds tickets by family
        // name, first name or ticket number, from the last 7 days onward
        // (online bookings can be for a future date).
        [HttpGet("search")]
        public async Task<IActionResult> Search([FromQuery] string? q)
        {
            var term = (q ?? "").Trim();
            if (term.Length < 2)
                return BadRequest(new { error = "Type at least 2 letters of the name or ticket number." });
            if (term.Length > 100) term = term.Substring(0, 100);

            var from = DateTime.Today.AddDays(-7);
            var today = DateTime.Today;
            var words = term.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);

            var query = _db.QueueTickets.Where(t => t.ServiceDate >= from);
            // Every word must appear in the name (so "cruz juan" finds
            // "Dela Cruz, Juan"), or the whole term matches the ticket number.
            var upper = term.ToUpperInvariant();
            var byNumber = _db.QueueTickets.Where(t => t.ServiceDate >= from && t.QueueNum == upper);
            foreach (var w in words)
            {
                var word = w;
                query = query.Where(t => t.PatientName.Contains(word));
            }

            var matches = (await query.Take(50).ToListAsync())
                .Concat(await byNumber.ToListAsync())
                .GroupBy(t => t.Id).Select(g => g.First());

            // Today's tickets first, then upcoming bookings, then past days.
            var results = matches
                .OrderBy(t => t.ServiceDate == today ? 0 : t.ServiceDate > today ? 1 : 2)
                .ThenBy(t => t.ServiceDate)
                .ThenBy(t => t.QueueNum)
                .Take(50)
                .ToList();

            var details = await RegistrationDetailsAsync(results);
            return Ok(results.Select(t => StaffView(t, details)));
        }

        // How long after the time the receptionist set an online patient keeps
        // their slot. Checked in later than this, they line up by arrival.
        private static readonly TimeSpan OnlineGracePeriod = TimeSpan.FromMinutes(30);

        private static DateTime? ScheduledAt(QueueTicket t) =>
            t.ScheduledTime.HasValue ? t.ServiceDate.Date + t.ScheduledTime.Value : null;

        // When a patient "joined the line", for call-next ordering:
        //   Walk-in: when they registered (or were re-queued).
        //   Online, checked in on time or early: the time the receptionist
        //     set - they keep their appointment.
        //   Online, checked in late (after the grace period): the time they
        //     checked in - their slot went to whoever was waiting, so they do
        //     not jump ahead of patients who were already here.
        private static DateTime EffectiveQueueTime(QueueTicket t)
        {
            var joined = t.StatusUpdatedAt ?? t.CreatedAt; // check-in / re-queue time
            var scheduled = t.TicketType == "Online" ? ScheduledAt(t) : null;
            if (scheduled == null) return joined;
            return joined <= scheduled.Value + OnlineGracePeriod ? scheduled.Value : joined;
        }

        // Suggested order for the whole health centre (both lanes together):
        //   1. Patients whose turn has come, before online patients who came
        //      early for a later appointment.
        //   2. Among those, Senior Citizen / PWD / Pregnant first.
        //   3. Then the earliest time in line.
        // Walk-ins therefore fill the gaps between online appointments, and a
        // late or absent online patient never leaves the doctor idle: only
        // patients who are here (walk-ins, checked-in online) can be called.
        private static List<QueueTicket> OrderForCallNext(IEnumerable<QueueTicket> waiting, DateTime now) =>
            waiting
                .OrderBy(t => EffectiveQueueTime(t) > now ? 1 : 0)
                .ThenBy(t => PriorityCategories.Contains(t.PatientCategory) ? 0 : 1)
                .ThenBy(EffectiveQueueTime)
                .ThenBy(t => t.CreatedAt)
                .ToList();

        // GET /api/queue/next?date=2026-09-02 - who CALL NEXT would pick, and why.
        [HttpGet("next")]
        public async Task<IActionResult> PeekNext([FromQuery] string? date)
        {
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });
            var waiting = await _db.QueueTickets.AsNoTracking()
                .Where(t => t.ServiceDate == d && t.Status == Waiting)
                .ToListAsync();
            var now = DateTime.Now;
            var order = OrderForCallNext(waiting, now);
            return Ok(order.Take(5).Select(t => new
            {
                t.QueueNum,
                t.TicketType,
                t.PatientName,
                t.PatientCategory,
                reason = NextReason(t, now)
            }));
        }

        private static string NextReason(QueueTicket t, DateTime now)
        {
            var eff = EffectiveQueueTime(t);
            var at = eff.ToString("h:mm tt");
            var scheduled = t.TicketType == "Online" ? ScheduledAt(t) : null;
            string why;
            if (eff > now)
                why = $"early for {at} appointment - called now because no one else is waiting";
            else if (scheduled != null && eff == scheduled.Value)
                why = $"online appointment at {at}";
            else if (scheduled != null)
                why = $"late for {scheduled.Value:h:mm tt} appointment - in line since {at}";
            else
                why = $"{(t.TicketType == "Online" ? "online, checked in" : "walk-in")}, in line since {at}";
            return PriorityCategories.Contains(t.PatientCategory) && eff <= now
                ? $"Priority patient ({t.PatientCategory}); {why}"
                : char.ToUpperInvariant(why[0]) + why.Substring(1);
        }

        // POST /api/queue/call-next?date=2026-09-02
        // Calls the patient at the top of the combined order above.
        [HttpPost("call-next")]
        public async Task<IActionResult> CallNext([FromQuery] string? date)
        {
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });

            // Retry a couple of times in case another receptionist called the
            // same patient a moment earlier (the guarded update fails for one).
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var waiting = await _db.QueueTickets.AsNoTracking()
                    .Where(t => t.ServiceDate == d && t.Status == Waiting)
                    .ToListAsync();
                var now = DateTime.Now;
                var next = OrderForCallNext(waiting, now).FirstOrDefault();
                if (next == null)
                    return NotFound(new { error = "No patients are in line. Check in online patients when they arrive." });

                var reason = NextReason(next, now);
                var result = await ChangeStatusAsync(next.QueueNum, d.ToString("yyyy-MM-dd"), new[] { Waiting }, Served,
                    null, sameDayOnly: false, "already called");
                if (result is OkObjectResult ok)
                    return Ok(new { ticket = ok.Value, reason });
            }
            return Conflict(new { error = "The queue changed while calling. Please press CALL NEXT again." });
        }

        // POST /api/queue/call/W-01?date=2026-09-02
        [HttpPost("call/{queueNum}")]
        public Task<IActionResult> CallPatient(string queueNum, [FromQuery] string? date) =>
            ChangeStatusAsync(queueNum, date, new[] { Waiting }, Served, null, sameDayOnly: false,
                "Only patients who are in line (waiting) can be called. Confirm and check in online patients first.");

        public class ScheduleRequest
        {
            public string? Time { get; set; }   // HH:mm, set by the receptionist
            public string? Note { get; set; }
        }

        private static bool TryParseTime(string? value, out TimeSpan time) =>
            TimeSpan.TryParseExact(value, @"hh\:mm", CultureInfo.InvariantCulture, out time);

        // The receptionist called the patient and agreed on a time: the
        // request becomes an appointment at that time on the requested date.
        [HttpPost("confirm/{queueNum}")]
        public async Task<IActionResult> ConfirmOnline(string queueNum, [FromQuery] string? date, [FromBody] ScheduleRequest? req)
        {
            if (!TryParseTime(req?.Time, out var time))
                return BadRequest(new { error = "Set the appointment time (for example 09:30) before confirming." });
            if (!TryParseServiceDate(date, out var serviceDate))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });

            var now = DateTime.Now;
            var by = Trunc(User.Identity?.Name, 50);
            var note = Trunc(req?.Note, 255);
            var changed = await _db.QueueTickets
                .Where(t => t.QueueNum == queueNum && t.ServiceDate == serviceDate &&
                            t.TicketType == "Online" && t.Status == Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Status, Confirmed)
                    .SetProperty(t => t.ScheduledTime, time)
                    .SetProperty(t => t.StatusUpdatedAt, now)
                    .SetProperty(t => t.StatusUpdatedBy, by)
                    .SetProperty(t => t.StatusNote, note));

            if (changed == 0)
            {
                var existing = await _db.QueueTickets.AsNoTracking()
                    .Where(t => t.QueueNum == queueNum && t.ServiceDate == serviceDate)
                    .Select(t => new { t.TicketType })
                    .FirstOrDefaultAsync();
                if (existing == null) return NotFound(new { error = "Ticket not found for that date." });
                if (existing.TicketType != "Online")
                    return Conflict(new { error = "This action is only for online registrations." });
                return Conflict(new { error = "Only online requests awaiting confirmation can be confirmed." });
            }

            return Ok(new { success = true });
        }

        // Change the appointment time of a confirmed (or checked-in) online
        // patient, e.g. after calling them back. The status does not change.
        [HttpPost("reschedule/{queueNum}")]
        public async Task<IActionResult> Reschedule(string queueNum, [FromQuery] string? date, [FromBody] ScheduleRequest? req)
        {
            if (!TryParseTime(req?.Time, out var time))
                return BadRequest(new { error = "Enter the new appointment time (for example 14:00)." });
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });

            var now = DateTime.Now;
            var by = Trunc(User.Identity?.Name, 50);
            var note = Trunc(string.IsNullOrWhiteSpace(req?.Note) ? $"Time changed to {DateTime.Today.Add(time):h:mm tt}" : req!.Note, 255);
            var allowed = new List<string> { Confirmed, Waiting };
            var changed = await _db.QueueTickets
                .Where(t => t.QueueNum == queueNum && t.ServiceDate == d && t.TicketType == "Online" && allowed.Contains(t.Status))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.ScheduledTime, time)
                    .SetProperty(t => t.StatusNote, note)
                    .SetProperty(t => t.StatusUpdatedBy, by));
            // StatusUpdatedAt is left alone on purpose: for a checked-in patient
            // it is their check-in time, which the call order depends on.
            if (changed == 0)
                return Conflict(new { error = "Only confirmed online appointments can be given a new time." });
            var updated = await _db.QueueTickets.AsNoTracking().FirstAsync(t => t.QueueNum == queueNum && t.ServiceDate == d);
            return Ok(updated);
        }

        // Request is invalid or a duplicate: kept on file but never queued.
        [HttpPost("decline/{queueNum}")]
        public Task<IActionResult> DeclineOnline(string queueNum, [FromQuery] string? date, [FromBody] StatusChangeRequest? req) =>
            ChangeStatusAsync(queueNum, date, new[] { Pending }, Declined, req?.Reason, sameDayOnly: false,
                "Only online requests awaiting confirmation can be declined.", onlineOnly: true);

        // Online patient arrived at the health centre: they join the online lane.
        [HttpPost("checkin/{queueNum}")]
        public Task<IActionResult> CheckIn(string queueNum, [FromQuery] string? date) =>
            ChangeStatusAsync(queueNum, date, new[] { Confirmed }, Waiting, null, sameDayOnly: true,
                "Only confirmed online bookings can be checked in. Confirm the request first.", onlineOnly: true);

        // Patient did not come / did not answer when called.
        [HttpPost("noshow/{queueNum}")]
        public Task<IActionResult> MarkNoShow(string queueNum, [FromQuery] string? date, [FromBody] StatusChangeRequest? req) =>
            ChangeStatusAsync(queueNum, date, new[] { Waiting, Confirmed }, NoShow, req?.Reason, sameDayOnly: false,
                "Only patients still in line or booked can be marked as no-show.");

        // Patient (or staff on their behalf) cancelled the visit.
        [HttpPost("cancel/{queueNum}")]
        public Task<IActionResult> Cancel(string queueNum, [FromQuery] string? date, [FromBody] StatusChangeRequest? req) =>
            ChangeStatusAsync(queueNum, date, new[] { Pending, Confirmed, Waiting }, Cancelled, req?.Reason, sameDayOnly: false,
                "This ticket has already been served or closed.");

        // A no-show/cancelled patient turned up after all: back in line today.
        [HttpPost("restore/{queueNum}")]
        public Task<IActionResult> Restore(string queueNum, [FromQuery] string? date) =>
            ChangeStatusAsync(queueNum, date, new[] { NoShow, Cancelled }, Waiting, null, sameDayOnly: true,
                "Only no-show or cancelled tickets can be put back in line.");

        // One guarded state change. The UPDATE only matches while the ticket
        // is still in an allowed status, so two staff clicking at the same
        // time cannot both change it (e.g. call the same patient twice).
        private async Task<IActionResult> ChangeStatusAsync(string queueNum, string? date, string[] from, string to,
            string? reason, bool sameDayOnly, string conflictMessage, bool onlineOnly = false, TimeSpan? schedule = null)
        {
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });

            var ticket = await _db.QueueTickets.AsNoTracking()
                .FirstOrDefaultAsync(t => t.QueueNum == queueNum && t.ServiceDate == d);
            if (ticket == null) return NotFound(new { error = "Ticket not found for that date." });
            if (onlineOnly && ticket.TicketType != "Online")
                return Conflict(new { error = "This action is only for online registrations." });
            if (sameDayOnly && ticket.ServiceDate.Date != DateTime.Today)
                return Conflict(new { error = $"This ticket is for {ticket.ServiceDate:MMM d, yyyy}. Patients can only be put in line on the day of their visit." });

            var now = DateTime.Now;
            var by = Trunc(User.Identity?.Name, 50);
            var note = Trunc(reason, 255);
            var setServedAt = to == Served;
            var setSchedule = schedule.HasValue;

            var allowedFrom = from.ToList(); // List, not array: .NET 10 binds array.Contains to a Span overload EF cannot translate
            var changed = await _db.QueueTickets
                .Where(t => t.Id == ticket.Id && allowedFrom.Contains(t.Status))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Status, to)
                    .SetProperty(t => t.ServedAt, t => setServedAt ? now : t.ServedAt)
                    .SetProperty(t => t.ScheduledTime, t => setSchedule ? schedule : t.ScheduledTime)
                    .SetProperty(t => t.StatusUpdatedAt, now)
                    .SetProperty(t => t.StatusUpdatedBy, by)
                    .SetProperty(t => t.StatusNote, note));

            if (changed == 0) return Conflict(new { error = conflictMessage });

            var updated = await _db.QueueTickets.AsNoTracking().FirstAsync(t => t.Id == ticket.Id);
            return Ok(updated);
        }
    }
}
