using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MySqlConnector;
using QuickMend1.Data;
using QuickMend1.Models;
using QuickMend1.Services;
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

        private readonly IConfiguration _config;

        public QueueApiController(ApplicationDbContext db, IConfiguration config)
        {
            _db = db;
            _config = config;
        }

        // Consultation rooms, from Clinic:Rooms (comma separated). Default:
        // two rooms. One name means a single-room clinic.
        public static List<string> ConfiguredRooms(IConfiguration config) =>
            (config["Clinic:Rooms"] ?? "Room 1,Room 2")
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(r => r.Length > 30 ? r[..30] : r)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        // All consultation rooms: the configured ones, plus any room the Admin
        // assigned to an active doctor or nurse account (a new doctor can get
        // a new room, e.g. "Room 3"). Configured rooms keep their order.
        public static async Task<List<string>> AllRoomsAsync(ApplicationDbContext db, IConfiguration config)
        {
            var rooms = ConfiguredRooms(config);
            var assigned = await db.StaffUsers.AsNoTracking()
                .Where(u => u.IsActive && u.AssignedRoom != null && (u.Role == "Doctor" || u.Role == "Nurse"))
                .Select(u => u.AssignedRoom!)
                .Distinct()
                .ToListAsync();
            foreach (var r in assigned.OrderBy(r => r.Length).ThenBy(r => r, StringComparer.OrdinalIgnoreCase))
                if (!rooms.Contains(r, StringComparer.OrdinalIgnoreCase)) rooms.Add(r);
            return rooms;
        }

        private Task<List<string>> GetRoomsAsync() => AllRoomsAsync(_db, _config);

        // Room names: 1-30 letters, numbers, spaces, '-', '.', '#'.
        public static string? CleanRoomName(string? value)
        {
            var name = string.Join(' ', (value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (name.Length is 0 or > 30) return null;
            return name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '.' or '#') ? name : null;
        }

        // The room assigned to the signed-in doctor/nurse (read from the
        // database each time, so a change by the Admin applies at once).
        private async Task<string?> MyAssignedRoomAsync()
        {
            var me = User.Identity?.Name;
            if (string.IsNullOrEmpty(me)) return null;
            return await _db.StaffUsers.AsNoTracking()
                .Where(u => u.Username == me).Select(u => u.AssignedRoom).FirstOrDefaultAsync();
        }

        // Doctors/nurses assigned to each room and whether they are In.
        private async Task<Dictionary<string, List<(string Name, string Role, bool OnDuty, DateTime? Since)>>> RoomStaffAsync()
        {
            var staff = await _db.StaffUsers.AsNoTracking()
                .Where(u => u.IsActive && u.AssignedRoom != null && (u.Role == "Doctor" || u.Role == "Nurse"))
                .Select(u => new { u.Username, u.FullName, u.Role, u.AssignedRoom, u.OnDuty, u.OnDutySince })
                .ToListAsync();
            return staff
                .GroupBy(u => u.AssignedRoom!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g
                    .OrderByDescending(u => u.Role == "Doctor").ThenBy(u => u.FullName ?? u.Username)
                    .Select(u => (u.FullName ?? u.Username, u.Role, u.OnDuty, u.OnDutySince)).ToList(),
                    StringComparer.OrdinalIgnoreCase);
        }

        // A room with assigned doctors/nurses takes patients only while at
        // least one of them is In. Rooms nobody is assigned to work as before.
        private static bool IsRoomAvailable(Dictionary<string, List<(string Name, string Role, bool OnDuty, DateTime? Since)>> staff, string room) =>
            !staff.TryGetValue(room, out var people) || people.Count == 0 || people.Any(p => p.OnDuty);

        private async Task<string?> RoomClosedErrorAsync(string? room)
        {
            if (room == null) return null;
            return IsRoomAvailable(await RoomStaffAsync(), room) ? null
                : $"Nobody is In for {room} right now (the doctor/nurse is Out). Choose another room.";
        }

        // The room a call goes to: the one asked for, or the only room.
        private static string? ResolveRoom(List<string> rooms, string? requested, out string? error)
        {
            error = null;
            if (!string.IsNullOrWhiteSpace(requested))
            {
                var match = rooms.FirstOrDefault(r => string.Equals(r, requested.Trim(), StringComparison.OrdinalIgnoreCase));
                if (match == null) error = "That room does not exist. Refresh the page and choose a room.";
                return match;
            }
            if (rooms.Count == 1) return rooms[0];
            if (rooms.Count > 1) error = "Choose which room the patient should go to.";
            return null;
        }

        // Room status for staff screens: who is in each room, or since when it is free.
        private async Task<List<object>> RoomStatusAsync()
        {
            var rooms = await GetRoomsAsync();
            var rows = await _db.ConsultRooms.AsNoTracking().Where(r => rooms.Contains(r.Name)).ToListAsync();
            var staff = await RoomStaffAsync();
            var ids = rows.Where(r => r.CurrentTicketId != null).Select(r => r.CurrentTicketId!.Value).ToList();
            var current = await _db.QueueTickets.AsNoTracking().Where(t => ids.Contains(t.Id)).ToListAsync();
            return rooms.Select(name =>
            {
                var row = rows.FirstOrDefault(r => r.Name == name);
                var t = row?.CurrentTicketId is int id ? current.FirstOrDefault(x => x.Id == id) : null;
                // A patient called on an earlier day no longer counts as in the room.
                if (t != null && (t.Status != Served || t.ServiceDate.Date != DateTime.Today)) t = null;
                return (object)new
                {
                    name,
                    ready = row == null || row.IsReady,
                    row?.ReadySince,
                    row?.ReadyBy,
                    current = t == null ? null : new { t.QueueNum, t.PatientName, t.ServedAt, t.TicketType },
                    // Who works in this room and who is In; closed rooms get no patients.
                    available = IsRoomAvailable(staff, name),
                    staff = (staff.TryGetValue(name, out var people) ? people : new())
                        .Select(p => new { name = p.Name, role = p.Role, onDuty = p.OnDuty, since = p.Since })
                };
            }).ToList();
        }

        // After a call: the room is busy with this patient. The previous
        // patient in that room counts as finished if the doctor never pressed Done.
        private async Task OccupyRoomAsync(string room, QueueTicket ticket, DateTime now)
        {
            var row = await _db.ConsultRooms.FirstOrDefaultAsync(r => r.Name == room);
            if (row == null) { row = new ConsultRoom { Name = room }; _db.ConsultRooms.Add(row); }
            if (row.CurrentTicketId is int prev && prev != ticket.Id)
            {
                var before = await _db.QueueTickets.FirstOrDefaultAsync(t => t.Id == prev && t.Status == Served && t.ConsultDoneAt == null);
                if (before != null) before.ConsultDoneAt = now;
            }
            row.IsReady = false;
            row.ReadySince = null;
            row.ReadyBy = null;
            row.CurrentTicketId = ticket.Id;
            await _db.SaveChangesAsync();
        }

        // Undo / missed: the room this patient was called to is free again.
        private async Task FreeRoomOfAsync(int ticketId, string? by, DateTime now)
        {
            var row = await _db.ConsultRooms.FirstOrDefaultAsync(r => r.CurrentTicketId == ticketId);
            if (row == null) return;
            row.IsReady = true;
            row.ReadySince = now;
            row.ReadyBy = by;
            row.CurrentTicketId = null;
            await _db.SaveChangesAsync();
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
            if (d.Date > DateTime.Today || d.Date < DateTime.Today.AddYears(-130)) return null;
            return d.ToString("yyyy-MM-dd");
        }

        // Online requests can be made at most this far ahead.
        private const int MaxDaysAhead = 60;
        private const int SeniorCitizenAge = 60;
        private static readonly System.Text.RegularExpressions.Regex MobileNumber =
            new(@"^09\d{9}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        // The registration forms require these fields; the server enforces
        // the same rules so a script cannot skip them. Returns an error
        // message, or null when the request is valid.
        private static string? ValidateRegistration(NewTicketRequest req)
        {
            var (last, first, _) = ResolveName(req);
            if (last == "" || first == "")
                return "Last name and first name are required.";
            if (!ValidPatientCategories.Contains(req.PatientCategory))
                return "Choose a valid patient category.";
            var bday = CleanBday(req.Bday);
            if (bday == null)
                return "Enter a valid date of birth.";
            if (req.Gender is not ("Male" or "Female"))
                return "Choose the patient's sex.";
            var contact = (req.Contact ?? "").Replace(" ", "").Replace("-", "");
            if (!MobileNumber.IsMatch(contact))
                return "Enter an 11-digit mobile number that starts with 09, for example 09171234567.";
            req.Contact = contact;
            if (string.IsNullOrWhiteSpace(req.Address))
                return "Enter the patient's address.";
            if (string.IsNullOrWhiteSpace(req.ReasonForVisit))
                return "Enter the reason for the visit.";
            if (req.PatientCategory == "Senior Citizen" && int.TryParse(ComputeAge(bday), out var age) && age < SeniorCitizenAge)
                return $"Senior Citizen priority is for patients aged {SeniorCitizenAge} or older. Check the date of birth or choose another type.";
            return null;
        }

        // One active ticket per patient per day: the same name cannot hold
        // two places in line (or flood the request list) at once.
        private async Task<QueueTicket?> FindActiveDuplicateAsync(NewTicketRequest req, DateTime serviceDate)
        {
            var (last, first, middle) = ResolveName(req);
            var displayName = DisplayName(last, first, middle);
            var active = new List<string> { Pending, Confirmed, Waiting };
            return await _db.QueueTickets.AsNoTracking()
                .Where(t => t.ServiceDate == serviceDate && t.PatientName == displayName && active.Contains(t.Status))
                .FirstOrDefaultAsync();
        }

        private static string DisplayName(string last, string first, string? middle)
        {
            var name = $"{last}, {first}" + (middle != null ? " " + middle : "");
            return name.Length > 150 ? name.Substring(0, 150) : name;
        }

        // Priority ordering only applies once staff have verified the claim.
        private static bool IsPriority(QueueTicket t) =>
            t.PriorityVerified && PriorityCategories.Contains(t.PatientCategory);

        private string? CurrentUser => Trunc(User.Identity?.Name, 50);

        private static QueueTicketEvent NewEvent(QueueTicket t, string action, string? from, string? to, string? by, DateTime at,
            string? note = null, TimeSpan? oldTime = null, TimeSpan? newTime = null) => new()
        {
            TicketId = t.Id,
            QueueNum = t.QueueNum,
            ServiceDate = t.ServiceDate,
            Action = action,
            FromStatus = from,
            ToStatus = to,
            OldTime = oldTime,
            NewTime = newTime,
            Note = Trunc(note, 255),
            By = by,
            At = at
        };

        private static string? ComputeAge(string? cleanBday)
        {
            if (cleanBday == null || !DateTime.TryParse(cleanBday, out var b)) return null;
            var today = DateTime.Today;
            var age = today.Year - b.Year;
            if (b.Date > today.AddYears(-age)) age--;
            return age < 0 ? null : age.ToString();
        }

        // Walk-ins can only be registered from the clinic's kiosk app (which
        // sends the kiosk device key, see Services/KioskDevice) or by signed-in
        // staff (Kiosk/Receptionist/Admin). An anonymous phone at home cannot
        // take a place in today's line before the patient has arrived.
        // (The class-level Admin,Receptionist rule would also block the kiosk,
        // so the check is done here explicitly.)
        [HttpPost("walkin")]
        [AllowAnonymous]
        [EnableRateLimiting("register")]
        public async Task<IActionResult> AddWalkIn([FromBody] NewTicketRequest req)
        {
            var fromKiosk = KioskDevice.IsKioskDevice(HttpContext);
            if (!fromKiosk && User.Identity?.IsAuthenticated != true)
                return Unauthorized(new { error = "Walk-in tickets can only be taken on the clinic's registration kiosk." });
            if (!fromKiosk && !(User.IsInRole("Kiosk") || User.IsInRole("Receptionist") || User.IsInRole("Admin")))
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "This account cannot register walk-in patients." });
            var invalid = ValidateRegistration(req);
            if (invalid != null) return BadRequest(new { error = invalid });
            var duplicate = await FindActiveDuplicateAsync(req, DateTime.Today);
            if (duplicate != null)
                return Conflict(new { error = $"This patient already has ticket {duplicate.QueueNum} for today. Ask the receptionist if the ticket was lost.", queueNum = duplicate.QueueNum });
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
                ahead,
                priorityPending = PriorityCategories.Contains(ticket.PatientCategory)
            });
        }

        [HttpPost("online")]
        [AllowAnonymous]
        [EnableRateLimiting("register")]
        public async Task<IActionResult> AddOnline([FromBody] NewTicketRequest req)
        {
            var invalid = ValidateRegistration(req);
            if (invalid != null) return BadRequest(new { error = invalid });
            if (!DateTime.TryParseExact(req.PreferredDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var preferredDate) ||
                preferredDate.Date < DateTime.Today || preferredDate.Date > DateTime.Today.AddDays(MaxDaysAhead))
                return BadRequest(new { error = $"Choose a visit date from today up to {MaxDaysAhead} days ahead." });
            var duplicate = await FindActiveDuplicateAsync(req, preferredDate.Date);
            if (duplicate != null)
                return Conflict(new { error = $"A request for this patient on that date already exists ({duplicate.QueueNum}). The receptionist will call you about it.", queueNum = duplicate.QueueNum });

            var ticket = await CreateTicketAsync("Online", req);
            // Only what the patient needs; staff fields stay private.
            return Ok(new
            {
                ticket.QueueNum,
                ticket.TicketType,
                ticket.PatientCategory,
                ticket.Status,
                ticket.ServiceDate,
                ticket.PreferredDate,
                ticket.CreatedAt
            });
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
            var displayName = DisplayName(last, first, middle);

            var category = string.IsNullOrWhiteSpace(req.PatientCategory) ? "Regular" : req.PatientCategory;
            var now = DateTime.Now;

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
                CreatedAt = now,
                QueuedAt = type == "Online" ? null : now,
                PriorityVerified = false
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
                Age = ComputeAge(bday), // always from the date of birth, never the client's value
                Bday = bday,
                Contact = Trunc(req.Contact, 30),
                Address = Trunc(req.Address, 255),
                ChiefComplaint = Trunc(req.ReasonForVisit, 2000),
                CreatedAt = DateTime.Now,
                UpdatedAt = DateTime.Now
            });

            await _db.SaveChangesAsync();
            _db.QueueTicketEvents.Add(NewEvent(ticket, "register", null, ticket.Status,
                User.Identity?.IsAuthenticated == true ? CurrentUser : (KioskDevice.IsKioskDevice(HttpContext) ? "kiosk" : "patient"), now,
                PriorityCategories.Contains(category) ? $"Claims {category} priority (not yet verified)" : null));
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
            // The public (and the kiosk) may only read today's line.
            if (!IsStaffReader() && d.Date != DateTime.Today)
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only today's queue is public." });

            var tickets = await _db.QueueTickets
                .Where(t => t.ServiceDate == d && t.Status != Served)
                .ToListAsync();

            // Walk-in lane: verified priority patients first, then first come first served.
            var walkIn = tickets
                .Where(t => t.TicketType == "Walk-in" && t.Status == Waiting)
                .OrderBy(t => IsPriority(t) ? 0 : 1)
                .ThenBy(EffectiveQueueTime)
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
            if (!IsStaffReader())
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

            // The last few patients called, so a mistaken call can be undone
            // or a patient who did not come in can be marked as missed.
            var recentlyCalled = await _db.QueueTickets.AsNoTracking()
                .Where(t => t.ServiceDate == d && t.Status == Served && t.ServedAt != null)
                .OrderByDescending(t => t.ServedAt).ThenByDescending(t => t.Id)
                .Take(5)
                .ToListAsync();

            var details = await RegistrationDetailsAsync(tickets);
            return Ok(new
            {
                walkIn = walkIn.Select(t => StaffView(t, details)),
                online = online.Select(t => StaffView(t, details)),
                closed = closed.Select(t => StaffView(t, details)),
                recentlyCalled = recentlyCalled.Select(t => new
                {
                    t.QueueNum,
                    t.TicketType,
                    t.PatientName,
                    t.ServiceDate,
                    t.ServedAt,
                    t.StatusUpdatedBy,
                    t.Room,
                    t.ConsultDoneAt,
                    canUndo = t.ServedAt >= DateTime.Now - UndoCallWindow
                }),
                undoCallMinutes = (int)UndoCallWindow.TotalMinutes,
                rooms = await RoomStatusAsync(),
                // Doctor/Nurse: the room the Admin assigned them (null = none yet).
                myRoom = User.IsInRole("Doctor") || User.IsInRole("Nurse") ? await MyAssignedRoomAsync() : null,
                myOnDuty = User.IsInRole("Doctor") || User.IsInRole("Nurse")
                    ? await _db.StaffUsers.AsNoTracking().Where(u => u.Username == User.Identity!.Name).Select(u => u.OnDuty).FirstOrDefaultAsync()
                    : false
            });
        }

        // Signed-in clinical staff see names and any date; the kiosk and the
        // public see ticket numbers for today only.
        private bool IsStaffReader() =>
            User.IsInRole("Admin") || User.IsInRole("Receptionist") ||
            User.IsInRole("Nurse") || User.IsInRole("Doctor");

        // How long after CALL the receptionist can still put the patient back.
        private static readonly TimeSpan UndoCallWindow = TimeSpan.FromMinutes(10);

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
            // Requests for days that have ended are closed by housekeeping
            // and never count as waiting for confirmation.
            var today = DateTime.Today;
            var pendingTotal = await _db.QueueTickets.AsNoTracking()
                .CountAsync(t => t.TicketType == "Online" && t.Status == Pending && t.ServiceDate >= today);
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
                t.QueuedAt,
                t.PriorityVerified,
                t.PriorityVerifiedBy,
                priorityClaimed = PriorityCategories.Contains(t.PatientCategory),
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
            if (!IsStaffReader() && d.Date != DateTime.Today)
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only today's figures are public." });

            var day = await _db.QueueTickets
                .Where(t => t.ServiceDate == d)
                .Select(t => new { t.Id, t.TicketType, t.Status, t.CreatedAt, t.ServedAt, t.QueueNum, t.ConsultDoneAt })
                .ToListAsync();

            int Count(string type, params string[] statuses) =>
                day.Count(t => t.TicketType == type && statuses.Contains(t.Status));

            string NowServing(string type) => day
                .Where(t => t.TicketType == type && t.Status == Served && t.ServedAt != null)
                .OrderByDescending(t => t.ServedAt).ThenByDescending(t => t.Id)
                .Select(t => t.QueueNum)
                .FirstOrDefault() ?? "--";

            // Average Waiting Time = total waiting time / number of patients,
            // using walk-ins served that day (registration -> called).
            // Online tickets are excluded: they are booked ahead of the visit,
            // so their registration time is not when they started waiting.
            // Consultation time = called -> doctor pressed Done (or the next
            // patient was called to the same room).
            var consults = day.Where(t => t.Status == Served && t.ServedAt != null && t.ConsultDoneAt != null).ToList();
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
                .OrderByDescending(t => t.ServedAt).ThenByDescending(t => t.Id)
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
                avgConsultMinutes = consults.Count == 0 ? (double?)null
                    : Math.Round(consults.Average(t => Math.Max(0, (t.ConsultDoneAt!.Value - t.ServedAt!.Value).TotalMinutes)), 1),
                consultCount = consults.Count,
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
            // Always today by the server's (Asia/Manila) clock. The display's
            // own clock may be wrong, and other days are not public.
            _ = date;
            var d = DateTime.Today;

            var day = await _db.QueueTickets.AsNoTracking()
                .Where(t => t.ServiceDate == d && (t.Status == Waiting || t.Status == Served))
                .ToListAsync();
            var nowServing = day
                .Where(t => t.Status == Served && t.ServedAt != null)
                .OrderByDescending(t => t.ServedAt).ThenByDescending(t => t.Id)
                .Select(t => t.QueueNum)
                .FirstOrDefault() ?? "--";
            var now = DateTime.Now;
            // Ticket numbers only, plus why a ticket is placed where it is
            // (verified priority, or an online appointment time), so people
            // waiting can see the order is fair. No names or reasons.
            var next = OrderForCallNext(day.Where(t => t.Status == Waiting), now)
                .Take(5)
                .Select(t =>
                {
                    var scheduled = t.TicketType == "Online" ? ScheduledAt(t) : null;
                    var keepsSlot = scheduled != null && EffectiveQueueTime(t) == scheduled.Value;
                    return new
                    {
                        t.QueueNum,
                        lane = t.TicketType == "Online" ? "online" : "walk-in",
                        priority = IsPriority(t),
                        appointment = keepsSlot ? scheduled!.Value.ToString("h:mm tt", CultureInfo.InvariantCulture) : null
                    };
                })
                .ToList();

            return Ok(new
            {
                serviceDate = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                nowServing,
                // The room only matters while that consultation is still going.
                nowServingRoom = day.Where(t => t.Status == Served && t.ServedAt != null)
                    .OrderByDescending(t => t.ServedAt).ThenByDescending(t => t.Id)
                    .Select(t => t.ConsultDoneAt == null ? t.Room : null).FirstOrDefault(),
                nowServingDone = day.Where(t => t.Status == Served && t.ServedAt != null)
                    .OrderByDescending(t => t.ServedAt).ThenByDescending(t => t.Id)
                    .Select(t => t.ConsultDoneAt != null).FirstOrDefault(),
                rooms = (await GetRoomsAsync()).Select(r => new
                {
                    name = r,
                    queueNum = day.Where(t => t.Status == Served && t.Room == r && t.ConsultDoneAt == null && t.ServedAt != null)
                        .OrderByDescending(t => t.ServedAt).ThenByDescending(t => t.Id).Select(t => t.QueueNum).FirstOrDefault()
                }),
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
            // Check-in / re-queue time. QueuedAt is only set when the patient
            // takes a place in line; older tickets fall back to the last status change.
            var joined = t.QueuedAt ?? t.StatusUpdatedAt ?? t.CreatedAt;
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
                .ThenBy(t => IsPriority(t) ? 0 : 1)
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
            if (IsPriority(t) && eff <= now)
                return $"Priority patient ({t.PatientCategory}, verified); {why}";
            if (PriorityCategories.Contains(t.PatientCategory) && !t.PriorityVerified)
                why += $"; {t.PatientCategory} priority not verified yet, so queued as regular";
            return char.ToUpperInvariant(why[0]) + why.Substring(1);
        }

        // POST /api/queue/call-next?date=2026-09-02
        // Calls the patient at the top of the combined order above.
        [HttpPost("call-next")]
        public async Task<IActionResult> CallNext([FromQuery] string? date, [FromQuery] string? room)
        {
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });
            var target = ResolveRoom(await GetRoomsAsync(), room, out var roomError);
            if (roomError != null) return BadRequest(new { error = roomError });
            var closed = await RoomClosedErrorAsync(target);
            if (closed != null) return Conflict(new { error = closed });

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
                    target != null ? $"Called to {target}" : null, sameDayOnly: false, "already called", room: target);
                if (result is OkObjectResult ok)
                    return Ok(new { ticket = ok.Value, reason, room = target });
            }
            return Conflict(new { error = "The queue changed while calling. Please press CALL NEXT again." });
        }

        // POST /api/queue/call/W-01?date=2026-09-02
        [HttpPost("call/{queueNum}")]
        public async Task<IActionResult> CallPatient(string queueNum, [FromQuery] string? date, [FromQuery] string? room)
        {
            var target = ResolveRoom(await GetRoomsAsync(), room, out var roomError);
            if (roomError != null) return BadRequest(new { error = roomError });
            var closed = await RoomClosedErrorAsync(target);
            if (closed != null) return Conflict(new { error = closed });
            return await ChangeStatusAsync(queueNum, date, new[] { Waiting }, Served,
                target != null ? $"Called to {target} (out of order)" : null, sameDayOnly: false,
                "Only patients who are in line (waiting) can be called. Confirm and check in online patients first.", room: target);
        }

        // The doctor or nurse in a room finished with their patient and is
        // ready for the next one. The desk sees the room as ready and calls.
        [HttpPost("rooms/{room}/done")]
        [AllowAnonymous]
        public async Task<IActionResult> RoomDone(string room)
        {
            if (User.Identity?.IsAuthenticated != true) return Unauthorized();
            // Only the doctor or nurse in the room says when it is free; the
            // desk then calls the next patient to it.
            if (!(User.IsInRole("Doctor") || User.IsInRole("Nurse")))
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only the doctor or nurse in the room can mark it as done." });
            var name = (await GetRoomsAsync()).FirstOrDefault(r => string.Equals(r, room, StringComparison.OrdinalIgnoreCase));
            if (name == null) return NotFound(new { error = "That room does not exist." });
            // Each doctor/nurse manages only the room the Admin assigned them.
            var mine = await MyAssignedRoomAsync();
            if (mine == null)
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "You have no room assigned yet. Ask the Admin to assign your room." });
            if (!string.Equals(mine, name, StringComparison.OrdinalIgnoreCase))
                return StatusCode(StatusCodes.Status403Forbidden, new { error = $"You are assigned to {mine}, so you can only mark {mine} as done." });

            var now = DateTime.Now;
            var row = await _db.ConsultRooms.FirstOrDefaultAsync(r => r.Name == name);
            if (row == null) { row = new ConsultRoom { Name = name }; _db.ConsultRooms.Add(row); }
            if (row.IsReady) return Ok(new { success = true, alreadyReady = true });

            if (row.CurrentTicketId is int id)
            {
                var t = await _db.QueueTickets.FirstOrDefaultAsync(x => x.Id == id);
                if (t != null && t.Status == Served && t.ConsultDoneAt == null)
                {
                    t.ConsultDoneAt = now;
                    _db.QueueTicketEvents.Add(NewEvent(t, "consult-done", Served, Served, CurrentUser, now, $"Done in {name}"));
                }
            }
            row.IsReady = true;
            row.ReadySince = now;
            row.ReadyBy = CurrentUser;
            row.CurrentTicketId = null;
            await _db.SaveChangesAsync();
            return Ok(new { success = true });
        }

        // GET /api/queue/my-patients?date=2026-11-29
        // Doctor/Nurse "My patients": everyone the desk called to the room the
        // Admin assigned them, newest first, with the patient record each
        // ticket created at registration. Other rooms' patients are never
        // returned (the room comes from the database, not the request).
        [HttpGet("my-patients")]
        [AllowAnonymous]
        public async Task<IActionResult> MyPatients([FromQuery] string? date)
        {
            if (User.Identity?.IsAuthenticated != true) return Unauthorized();
            if (!(User.IsInRole("Doctor") || User.IsInRole("Nurse")))
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Only doctors and nurses have a patient list." });
            var d = DateTime.Today;
            if (!string.IsNullOrEmpty(date) && !TryParseServiceDate(date, out d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });

            var me = await _db.StaffUsers.AsNoTracking()
                .Where(u => u.Username == User.Identity!.Name)
                .Select(u => new { u.AssignedRoom, u.OnDuty })
                .FirstOrDefaultAsync();
            var room = me?.AssignedRoom;
            if (room == null)
                return Ok(new { room = (string?)null, onDuty = false, serviceDate = d.ToString("yyyy-MM-dd"), patients = Array.Empty<object>() });

            var tickets = await _db.QueueTickets.AsNoTracking()
                .Where(t => t.ServiceDate == d && t.Room == room && t.Status == Served)
                .OrderByDescending(t => t.ServedAt)
                .ToListAsync();
            var currentId = await _db.ConsultRooms.AsNoTracking()
                .Where(r => r.Name == room).Select(r => r.CurrentTicketId).FirstOrDefaultAsync();
            var nums = tickets.Select(t => t.QueueNum).ToList();
            var records = await _db.PatientRecords.AsNoTracking()
                .Where(r => r.ServiceDate == d && r.QueueNum != null && nums.Contains(r.QueueNum))
                .ToListAsync();

            static List<string> FormsSaved(string? json)
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(json) &&
                        System.Text.Json.Nodes.JsonNode.Parse(json) is System.Text.Json.Nodes.JsonObject o)
                        return o.Select(kv => kv.Key).ToList();
                }
                catch (System.Text.Json.JsonException) { }
                return new List<string>();
            }

            var patients = tickets.Select(t =>
            {
                var r = records.Where(x => x.QueueNum == t.QueueNum).OrderByDescending(x => x.CreatedAt).FirstOrDefault();
                return new
                {
                    t.QueueNum,
                    t.TicketType,
                    t.PatientName,
                    t.PatientCategory,
                    t.PriorityVerified,
                    t.ServedAt,
                    t.ConsultDoneAt,
                    // The one the room is attending right now ("Assisting").
                    isCurrent = currentId == t.Id && t.ConsultDoneAt == null,
                    record = r == null ? null : new
                    {
                        r.Id,
                        r.CaseNo,
                        r.LastName,
                        r.FirstName,
                        r.MiddleName,
                        r.Gender,
                        r.Age,
                        r.Bday,
                        r.Contact,
                        r.Address,
                        r.ChiefComplaint,
                        r.BloodPressure,
                        r.Temperature,
                        r.HeartRate,
                        r.Weight,
                        r.Height,
                        hasVitals = !string.IsNullOrWhiteSpace(r.BloodPressure) || !string.IsNullOrWhiteSpace(r.Temperature) ||
                                    !string.IsNullOrWhiteSpace(r.HeartRate) || !string.IsNullOrWhiteSpace(r.Weight),
                        hasDiagnosis = !string.IsNullOrWhiteSpace(r.Diagnosis),
                        forms = FormsSaved(r.FormData)
                    }
                };
            }).ToList();

            return Ok(new { room, onDuty = me!.OnDuty, serviceDate = d.ToString("yyyy-MM-dd"), patients });
        }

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
            var by = CurrentUser;
            var note = Trunc(req?.Note, 255);
            if (serviceDate.Date < DateTime.Today || (serviceDate.Date == DateTime.Today && serviceDate.Date + time < now.AddMinutes(-OnlineGracePeriod.TotalMinutes)))
                return BadRequest(new { error = "That appointment time has already passed. Choose a later time." });
            var changed = await _db.QueueTickets
                .Where(t => t.QueueNum == queueNum && t.ServiceDate == serviceDate &&
                            t.TicketType == "Online" && t.Status == Pending)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Status, Confirmed)
                    .SetProperty(t => t.ScheduledTime, time)
                    .SetProperty(t => t.StatusUpdatedAt, now)
                    .SetProperty(t => t.StatusUpdatedBy, by)
                    .SetProperty(t => t.StatusNote, note));
            if (changed > 0)
            {
                var confirmed = await _db.QueueTickets.AsNoTracking()
                    .FirstAsync(t => t.QueueNum == queueNum && t.ServiceDate == serviceDate);
                _db.QueueTicketEvents.Add(NewEvent(confirmed, "confirm", Pending, Confirmed, by, now, note, null, time));
                await _db.SaveChangesAsync();
            }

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
            var by = CurrentUser;
            var note = Trunc(string.IsNullOrWhiteSpace(req?.Note) ? $"Time changed to {DateTime.Today.Add(time):h:mm tt}" : req!.Note, 255);
            // Only appointments not yet checked in: changing the time of a
            // patient already in line would move them past people waiting.
            var before = await _db.QueueTickets.AsNoTracking()
                .FirstOrDefaultAsync(t => t.QueueNum == queueNum && t.ServiceDate == d && t.TicketType == "Online" && t.Status == Confirmed);
            if (before == null)
                return Conflict(new { error = "Only confirmed appointments that have not checked in can be given a new time." });
            var changed = await _db.QueueTickets
                .Where(t => t.Id == before.Id && t.Status == Confirmed && t.ScheduledTime == before.ScheduledTime)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.ScheduledTime, time)
                    .SetProperty(t => t.StatusNote, note)
                    .SetProperty(t => t.StatusUpdatedBy, by)
                    .SetProperty(t => t.StatusUpdatedAt, now));
            if (changed == 0)
                return Conflict(new { error = "This appointment changed while you were editing it. Refresh and try again." });
            _db.QueueTicketEvents.Add(NewEvent(before, "reschedule", Confirmed, Confirmed, by, now, note, before.ScheduledTime, time));
            await _db.SaveChangesAsync();
            var updated = await _db.QueueTickets.AsNoTracking().FirstAsync(t => t.Id == before.Id);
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
                "Only confirmed online bookings can be checked in. Confirm the request first.", onlineOnly: true,
                setQueuedAt: true, action: "check-in");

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
                "Only no-show or cancelled tickets can be put back in line.", setQueuedAt: true, action: "re-queue");

        // A patient was called by mistake: put them back in line within a few
        // minutes, keeping their original place (QueuedAt is not touched).
        [HttpPost("undo-call/{queueNum}")]
        public async Task<IActionResult> UndoCall(string queueNum, [FromQuery] string? date, [FromBody] StatusChangeRequest? req)
        {
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });
            var t = await _db.QueueTickets.AsNoTracking().FirstOrDefaultAsync(x => x.QueueNum == queueNum && x.ServiceDate == d);
            if (t == null) return NotFound(new { error = "Ticket not found for that date." });
            if (t.ConsultDoneAt != null)
                return Conflict(new { error = "This consultation is already finished, so the call cannot be undone." });
            if (t.Status != Served || t.ServedAt == null || t.ServedAt < DateTime.Now - UndoCallWindow)
                return Conflict(new { error = $"A call can only be undone within {(int)UndoCallWindow.TotalMinutes} minutes." });
            return await ChangeStatusAsync(queueNum, date, new[] { Served }, Waiting,
                string.IsNullOrWhiteSpace(req?.Reason) ? "Call undone" : req!.Reason, sameDayOnly: true,
                "This patient is no longer marked as called.", clearServedAt: true, action: "undo-call");
        }

        // The called patient did not come in: record a no-show instead of
        // counting them as served.
        [HttpPost("missed/{queueNum}")]
        public async Task<IActionResult> MarkMissed(string queueNum, [FromQuery] string? date, [FromBody] StatusChangeRequest? req)
        {
            if (TryParseServiceDate(date, out var md) &&
                await _db.QueueTickets.AsNoTracking().AnyAsync(t => t.QueueNum == queueNum && t.ServiceDate == md && t.ConsultDoneAt != null))
                return Conflict(new { error = "The doctor already finished with this patient, so they cannot be marked as missed." });
            return await ChangeStatusAsync(queueNum, date, new[] { Served }, NoShow,
                string.IsNullOrWhiteSpace(req?.Reason) ? "Did not come in when called" : req!.Reason, sameDayOnly: true,
                "Only a patient who was called today can be marked as missed.", clearServedAt: true, action: "missed");
        }

        // The receptionist saw the Senior Citizen / PWD ID or the patient:
        // the priority claim now counts in the call order.
        [HttpPost("priority/{queueNum}/verify")]
        public async Task<IActionResult> VerifyPriority(string queueNum, [FromQuery] string? date)
        {
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });
            var t = await _db.QueueTickets.FirstOrDefaultAsync(x => x.QueueNum == queueNum && x.ServiceDate == d);
            if (t == null) return NotFound(new { error = "Ticket not found for that date." });
            if (!PriorityCategories.Contains(t.PatientCategory))
                return Conflict(new { error = "This patient did not claim priority." });
            if (t.PriorityVerified) return Ok(new { success = true });
            var now = DateTime.Now;
            t.PriorityVerified = true;
            t.PriorityVerifiedBy = CurrentUser;
            _db.QueueTicketEvents.Add(NewEvent(t, "verify-priority", t.Status, t.Status, CurrentUser, now, $"{t.PatientCategory} verified"));
            await _db.SaveChangesAsync();
            return Ok(new { success = true });
        }

        // The claim could not be verified: the patient stays in line as Regular.
        [HttpPost("priority/{queueNum}/reject")]
        public async Task<IActionResult> RejectPriority(string queueNum, [FromQuery] string? date, [FromBody] StatusChangeRequest? req)
        {
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });
            var t = await _db.QueueTickets.FirstOrDefaultAsync(x => x.QueueNum == queueNum && x.ServiceDate == d);
            if (t == null) return NotFound(new { error = "Ticket not found for that date." });
            if (!PriorityCategories.Contains(t.PatientCategory))
                return Conflict(new { error = "This patient did not claim priority." });
            var now = DateTime.Now;
            var claimed = t.PatientCategory;
            t.PatientCategory = "Regular";
            t.PriorityVerified = false;
            t.PriorityVerifiedBy = CurrentUser;
            _db.QueueTicketEvents.Add(NewEvent(t, "reject-priority", t.Status, t.Status, CurrentUser, now,
                $"{claimed} not verified" + (string.IsNullOrWhiteSpace(req?.Reason) ? "" : ": " + req!.Reason)));
            await _db.SaveChangesAsync();
            return Ok(new { success = true });
        }

        // Full history of one ticket, oldest first.
        [HttpGet("history/{queueNum}")]
        public async Task<IActionResult> History(string queueNum, [FromQuery] string? date)
        {
            if (!TryParseServiceDate(date, out var d))
                return BadRequest(new { error = "Date must use the yyyy-MM-dd format." });
            var events = await _db.QueueTicketEvents.AsNoTracking()
                .Where(e => e.QueueNum == queueNum && e.ServiceDate == d)
                .OrderBy(e => e.At).ThenBy(e => e.Id)
                .Select(e => new { e.Action, e.FromStatus, e.ToStatus, e.OldTime, e.NewTime, e.Note, e.By, e.At })
                .ToListAsync();
            return Ok(events);
        }

        // One guarded state change. The UPDATE only matches while the ticket
        // is still in an allowed status, so two staff clicking at the same
        // time cannot both change it (e.g. call the same patient twice).
        // Every successful change is also written to queue_ticket_events.
        private async Task<IActionResult> ChangeStatusAsync(string queueNum, string? date, string[] from, string to,
            string? reason, bool sameDayOnly, string conflictMessage, bool onlineOnly = false, TimeSpan? schedule = null,
            bool setQueuedAt = false, bool clearServedAt = false, string? action = null, string? room = null)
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
            var by = CurrentUser;
            var note = Trunc(reason, 255);
            var setServedAt = to == Served;
            var setSchedule = schedule.HasValue;
            DateTime? noTime = null;

            var allowedFrom = from.ToList(); // List, not array: .NET 10 binds array.Contains to a Span overload EF cannot translate
            var changed = await _db.QueueTickets
                .Where(t => t.Id == ticket.Id && allowedFrom.Contains(t.Status))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.Status, to)
                    .SetProperty(t => t.ServedAt, t => setServedAt ? now : clearServedAt ? noTime : t.ServedAt)
                    .SetProperty(t => t.ScheduledTime, t => setSchedule ? schedule : t.ScheduledTime)
                    .SetProperty(t => t.QueuedAt, t => setQueuedAt ? now : t.QueuedAt)
                    .SetProperty(t => t.Room, t => setServedAt ? room : clearServedAt ? null : t.Room)
                    .SetProperty(t => t.StatusUpdatedAt, now)
                    .SetProperty(t => t.StatusUpdatedBy, by)
                    .SetProperty(t => t.StatusNote, note));

            if (changed == 0) return Conflict(new { error = conflictMessage });

            var actionName = action ?? to switch
            {
                Served => "call",
                NoShow => "no-show",
                Cancelled => "cancel",
                Declined => "decline",
                _ => to.ToLowerInvariant()
            };
            _db.QueueTicketEvents.Add(NewEvent(ticket, actionName, ticket.Status, to, by, now, note));
            await _db.SaveChangesAsync();
            if (setServedAt && room != null) await OccupyRoomAsync(room, ticket, now);
            if (clearServedAt) await FreeRoomOfAsync(ticket.Id, by, now);

            var updated = await _db.QueueTickets.AsNoTracking().FirstAsync(t => t.Id == ticket.Id);
            return Ok(updated);
        }
    }
}
