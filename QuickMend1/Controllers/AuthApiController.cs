using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using QuickMend1.Data;
using QuickMend1.Models;
using System.Security.Claims;
using System.Collections.Concurrent;
using System.Data;

namespace QuickMend1.Controllers
{
    [ApiController]
    [Route("api/auth")]
    public class AuthApiController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        private static readonly PasswordHasher<StaffUser> Hasher = new();
        // Kiosk: the clinic's self-registration PC/tablet. It can only create
        // walk-in tickets, which is what proves the patient is physically here.
        public static readonly string[] ValidRoles = { "Admin", "Receptionist", "Nurse", "Doctor", "Kiosk" };
        public const int MinPasswordLength = 10;
        public const int MaxPasswordLength = 128;
        public const string PasswordRule = "Password must be 10 to 128 characters. Letters, numbers, spaces and symbols are all allowed.";
        public const string StampClaim = "qm:stamp";

        // Shared password rule: length only, any printable characters.
        public static bool IsValidPassword([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? password) =>
            !string.IsNullOrEmpty(password) &&
            password.Length >= MinPasswordLength &&
            password.Length <= MaxPasswordLength &&
            !password.Any(char.IsControl);

        // How long one sign-in lasts (Auth:SessionHours, 1 to 24, default 12).
        public static int SessionHours(IConfiguration config) =>
            int.TryParse(config["Auth:SessionHours"], out var h) && h is >= 1 and <= 24 ? h : 12;

        private static string NewStamp() => Guid.NewGuid().ToString("N");

        // Verifying against this when the username does not exist makes a
        // wrong username take as long as a wrong password, so response
        // timing does not reveal which usernames exist.
        private static readonly string DummyHash = Hasher.HashPassword(new StaffUser(), "not-a-real-password-" + Guid.NewGuid());

        // Per-account lockout on top of the per-IP rate limit: 10 failures
        // within 15 minutes lock that username for 15 minutes.
        private const int MaxFailures = 10;
        private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);
        private static readonly ConcurrentDictionary<string, (int Count, DateTime First)> Failures = new(StringComparer.OrdinalIgnoreCase);

        private static bool IsLockedOut(string username) =>
            Failures.TryGetValue(username, out var f) && f.Count >= MaxFailures && DateTime.UtcNow - f.First < FailureWindow;

        private static void RecordFailure(string username) =>
            Failures.AddOrUpdate(username, _ => (1, DateTime.UtcNow),
                (_, f) => DateTime.UtcNow - f.First >= FailureWindow ? (1, DateTime.UtcNow) : (f.Count + 1, f.First));

        private readonly IConfiguration _config;

        public AuthApiController(ApplicationDbContext db, IConfiguration config)
        {
            _db = db;
            _config = config;
        }

        private static bool IsClinicianRole(string? role) => role is "Doctor" or "Nurse";

        // Validates a room for a doctor/nurse account. An existing room is
        // matched regardless of case (so "room 1" becomes "Room 1"); any other
        // valid name creates a new room.
        private async Task<(string? room, string? error)> ResolveAssignedRoomAsync(string? requested)
        {
            if (string.IsNullOrWhiteSpace(requested))
                return (null, "Choose the room this doctor or nurse works in (for example Room 1).");
            var clean = QueueApiController.CleanRoomName(requested);
            if (clean == null)
                return (null, "Room name must be 1 to 30 letters, numbers or spaces (for example Room 3).");
            var existing = (await QueueApiController.AllRoomsAsync(_db, _config))
                .FirstOrDefault(x => string.Equals(x, clean, StringComparison.OrdinalIgnoreCase));
            return (existing ?? clean, null);
        }

        public class LoginRequest
        {
            public string Username { get; set; } = "";
            public string Password { get; set; } = "";
        }

        [HttpPost("login")]
        [EnableRateLimiting("login")]
        public async Task<IActionResult> Login([FromBody] LoginRequest req)
        {
            var username = (req.Username ?? "").Trim();
            if (username.Length == 0 || username.Length > 50 || string.IsNullOrEmpty(req.Password) || req.Password.Length > MaxPasswordLength)
                return Unauthorized(new { error = "Invalid username or password." });
            if (IsLockedOut(username))
                return StatusCode(StatusCodes.Status429TooManyRequests,
                    new { error = "Too many failed sign-ins for this account. Wait 15 minutes, or ask an administrator to reset the password." });

            var user = await _db.StaffUsers
                .FirstOrDefaultAsync(u => u.Username == username && u.IsActive);

            // Same generic error and the same hashing work either way, so
            // neither the message nor the timing reveals whether the
            // username exists.
            var verify = Hasher.VerifyHashedPassword(user ?? new StaffUser(), user?.PasswordHash ?? DummyHash, req.Password);
            if (user == null || verify == PasswordVerificationResult.Failed)
            {
                RecordFailure(username);
                return Unauthorized(new { error = "Invalid username or password." });
            }
            Failures.TryRemove(username, out _);

            if (string.IsNullOrEmpty(user.SecurityStamp) || verify == PasswordVerificationResult.SuccessRehashNeeded)
            {
                if (string.IsNullOrEmpty(user.SecurityStamp)) user.SecurityStamp = NewStamp();
                if (verify == PasswordVerificationResult.SuccessRehashNeeded) user.PasswordHash = Hasher.HashPassword(user, req.Password);
                await _db.SaveChangesAsync();
            }

            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.Name, user.Username),
                new Claim(ClaimTypes.Role, user.Role),
                new Claim("FullName", user.FullName ?? user.Username),
                new Claim(StampClaim, user.SecurityStamp ?? "")
            };
            var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            await HttpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(identity),
                new AuthenticationProperties { IsPersistent = false, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(SessionHours(_config)) });

            return Ok(new { username = user.Username, role = user.Role, fullName = user.FullName ?? user.Username });
        }

        [HttpPost("logout")]
        [AllowAnonymous]
        public async Task<IActionResult> Logout()
        {
            // A doctor/nurse who signs out is Out: their room gets no new patients.
            if (User.Identity?.IsAuthenticated == true && IsClinicianRole(User.FindFirstValue(ClaimTypes.Role)))
            {
                var me = await _db.StaffUsers.FirstOrDefaultAsync(u => u.Username == User.Identity!.Name);
                if (me != null && me.OnDuty) { SetOnDuty(me, false, "Signed out"); await _db.SaveChangesAsync(); }
            }
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Ok();
        }

        // Lets the page check "am I still logged in?" after a refresh,
        // since the cookie survives a reload even though the JS state doesn't.
        [HttpGet("me")]
        [AllowAnonymous]
        public async Task<IActionResult> Me()
        {
            if (User.Identity?.IsAuthenticated != true)
                return NoContent();

            var role = User.FindFirstValue(ClaimTypes.Role);
            var name = User.Identity?.Name;
            var duty = IsClinicianRole(role)
                ? await _db.StaffUsers.AsNoTracking().Where(u => u.Username == name)
                    .Select(u => new { u.AssignedRoom, u.OnDuty, u.OnDutySince }).FirstOrDefaultAsync()
                : null;
            return Ok(new
            {
                username = name,
                role,
                fullName = User.FindFirstValue("FullName"),
                assignedRoom = duty?.AssignedRoom,
                onDuty = duty?.OnDuty ?? false,
                onDutySince = duty?.OnDutySince
            });
        }

        public class DutyRequest
        {
            public bool OnDuty { get; set; }
        }

        // Doctor/Nurse: "Time in" / "Time out" for their room. While nobody
        // assigned to a room is In, the desk cannot send patients there.
        [HttpPost("me/duty")]
        [Authorize(Roles = "Doctor,Nurse")]
        public async Task<IActionResult> SetDuty([FromBody] DutyRequest req)
        {
            var me = await _db.StaffUsers.FirstOrDefaultAsync(u => u.Username == User.Identity!.Name);
            if (me == null) return NotFound(new { error = "Account not found." });
            if (req.OnDuty && me.AssignedRoom == null)
                return BadRequest(new { error = "You have no room assigned yet. Ask the Admin to assign your room." });
            if (me.OnDuty != req.OnDuty)
            {
                SetOnDuty(me, req.OnDuty, req.OnDuty ? "Time in" : "Time out");
                await _db.SaveChangesAsync();
            }
            return Ok(new { onDuty = me.OnDuty, onDutySince = me.OnDutySince, assignedRoom = me.AssignedRoom });
        }

        // Every In/Out change goes through here so the Admin's Time in
        // records are complete. The caller saves.
        private void SetOnDuty(StaffUser user, bool onDuty, string reason)
        {
            var now = DateTime.Now;
            user.OnDuty = onDuty;
            user.OnDutySince = onDuty ? now : null;
            _db.StaffDutyLogs.Add(new StaffDutyLog
            {
                StaffUserId = user.Id,
                Username = user.Username,
                FullName = user.FullName,
                Role = user.Role,
                Room = user.AssignedRoom,
                IsIn = onDuty,
                Reason = reason,
                At = now,
                By = User.Identity?.Name is { } by ? (by.Length > 50 ? by[..50] : by) : null
            });
        }

        // GET /api/auth/duty-log?from=2026-11-01&to=2026-11-30&userId=5
        // Admin: doctor/nurse Time in records as sessions (in -> out) with
        // the hours worked, plus totals per person. At most 92 days.
        [HttpGet("duty-log")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> DutyLog([FromQuery] string? from, [FromQuery] string? to, [FromQuery] int? userId)
        {
            static bool ParseDay(string? v, out DateTime d) =>
                DateTime.TryParseExact(v, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out d);
            var start = DateTime.Today;
            var end = DateTime.Today;
            if (!string.IsNullOrEmpty(from) && !ParseDay(from, out start))
                return BadRequest(new { error = "Dates must use the yyyy-MM-dd format." });
            if (!string.IsNullOrEmpty(to) && !ParseDay(to, out end))
                return BadRequest(new { error = "Dates must use the yyyy-MM-dd format." });
            if (string.IsNullOrEmpty(to) && !string.IsNullOrEmpty(from)) end = start;
            if (end < start) return BadRequest(new { error = "The end date is before the start date." });
            if ((end - start).TotalDays > 92) return BadRequest(new { error = "Choose a range of at most 92 days." });
            var endExclusive = end.AddDays(1);

            // The last entry before the range tells whether someone was
            // already In when it started (a shift that crosses midnight).
            var q = _db.StaffDutyLogs.AsNoTracking();
            if (userId is int uid) q = q.Where(l => l.StaffUserId == uid);
            var inRange = await q.Where(l => l.At >= start && l.At < endExclusive).OrderBy(l => l.At).ThenBy(l => l.Id).ToListAsync();
            var before = await q.Where(l => l.At < start)
                .GroupBy(l => l.StaffUserId)
                .Select(g => g.OrderByDescending(l => l.At).ThenByDescending(l => l.Id).First())
                .ToListAsync();

            var now = DateTime.Now;
            var sessions = new List<DutySession>();
            foreach (var group in before.Where(l => l.IsIn).Concat(inRange).GroupBy(l => l.StaffUserId))
            {
                DutySession? open = null;
                foreach (var log in group.OrderBy(l => l.At).ThenBy(l => l.Id))
                {
                    if (log.IsIn)
                    {
                        if (open != null) { open.OutReason = "No Time out recorded"; sessions.Add(open); }
                        open = new DutySession(log.StaffUserId, log.Username, log.FullName, log.Role, log.Room, log.At, log.Reason);
                    }
                    else
                    {
                        var s = open ?? new DutySession(log.StaffUserId, log.Username, log.FullName, log.Role, log.Room, null, null);
                        s.Out = log.At;
                        s.OutReason = log.Reason;
                        s.OutBy = log.By;
                        sessions.Add(s);
                        open = null;
                    }
                }
                if (open != null) sessions.Add(open);
            }

            // Minutes counted only inside the chosen range; an open session
            // counts up to now.
            foreach (var s in sessions)
            {
                var a = s.In ?? start;
                var b = s.Out ?? (now < endExclusive ? now : endExclusive);
                if (a < start) a = start;
                if (b > endExclusive) b = endExclusive;
                s.Minutes = b > a ? (int)Math.Round((b - a).TotalMinutes) : 0;
            }

            var ordered = sessions.OrderByDescending(s => s.In ?? s.Out).ToList();
            var totals = sessions.GroupBy(s => s.StaffUserId).Select(g => new
            {
                staffUserId = g.Key,
                username = g.First().Username,
                fullName = g.First().FullName,
                role = g.First().Role,
                sessions = g.Count(),
                minutes = g.Sum(s => s.Minutes),
                stillIn = g.Any(s => s.Out == null)
            }).OrderBy(t => t.fullName ?? t.username).ToList();

            return Ok(new
            {
                from = start.ToString("yyyy-MM-dd"),
                to = end.ToString("yyyy-MM-dd"),
                totals,
                sessions = ordered.Select(s => new
                {
                    s.StaffUserId, s.Username, s.FullName, s.Role, s.Room,
                    timeIn = s.In, inReason = s.InReason,
                    timeOut = s.Out, outReason = s.OutReason, outBy = s.OutBy,
                    s.Minutes, stillIn = s.Out == null && s.OutReason == null
                })
            });
        }

        private sealed class DutySession(int staffUserId, string username, string? fullName, string role, string? room, DateTime? timeIn, string? inReason)
        {
            public int StaffUserId { get; } = staffUserId;
            public string Username { get; } = username;
            public string? FullName { get; } = fullName;
            public string Role { get; } = role;
            public string? Room { get; } = room;
            public DateTime? In { get; } = timeIn;
            public string? InReason { get; } = inReason;
            public DateTime? Out { get; set; }
            public string? OutReason { get; set; }
            public string? OutBy { get; set; }
            public int Minutes { get; set; }
        }

        public class CreateUserRequest
        {
            public string Username { get; set; } = "";
            public string Password { get; set; } = "";
            public string? FullName { get; set; }
            public string Role { get; set; } = "";
            public string? AssignedRoom { get; set; }   // Doctor/Nurse only
        }

        // Admin-only: create a new staff account. This is how you add
        // Receptionist/Nurse/Doctor logins - there's no SQL script for
        // this on purpose, because passwords must go through the hasher.
        [HttpPost("users")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> CreateUser([FromBody] CreateUserRequest req)
        {
            req.Username = (req.Username ?? "").Trim();
            req.FullName = string.IsNullOrWhiteSpace(req.FullName) ? null : req.FullName.Trim();
            if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
                return BadRequest(new { error = "Username and password are required." });
            if (req.Username.Length > 50 || !req.Username.All(c => char.IsAsciiLetterOrDigit(c) || c == '.' || c == '_' || c == '-'))
                return BadRequest(new { error = "Username must be up to 50 letters, numbers, dots, dashes or underscores." });
            if (req.FullName is { Length: > 100 })
                return BadRequest(new { error = "Full name must be 100 characters or fewer." });
            if (!IsValidPassword(req.Password))
                return BadRequest(new { error = PasswordRule });
            if (!ValidRoles.Contains(req.Role))
                return BadRequest(new { error = "Role must be one of: " + string.Join(", ", ValidRoles) });
            if (await _db.StaffUsers.AnyAsync(u => u.Username == req.Username))
                return Conflict(new { error = "That username is already taken." });
            string? room = null;
            if (IsClinicianRole(req.Role))
            {
                var (resolved, roomError) = await ResolveAssignedRoomAsync(req.AssignedRoom);
                if (roomError != null) return BadRequest(new { error = roomError });
                room = resolved;
            }

            var user = new StaffUser
            {
                Username = req.Username,
                FullName = req.FullName,
                Role = req.Role,
                IsActive = true,
                CreatedAt = DateTime.Now,
                SecurityStamp = NewStamp(),
                AssignedRoom = room
            };
            user.PasswordHash = Hasher.HashPassword(user, req.Password);

            _db.StaffUsers.Add(user);
            await _db.SaveChangesAsync();
            return Ok(new { user.Id, user.Username, user.FullName, user.Role, user.AssignedRoom });
        }

        [HttpGet("users")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> ListUsers()
        {
            var users = await _db.StaffUsers
                .OrderBy(u => u.Username)
                .Select(u => new { u.Id, u.Username, u.FullName, u.Role, u.IsActive, u.CreatedAt, u.AssignedRoom, u.OnDuty })
                .ToListAsync();
            return Ok(users);
        }

        // Admin-only: the rooms that exist now (for the room picker).
        [HttpGet("rooms")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> ListRooms() =>
            Ok(await QueueApiController.AllRoomsAsync(_db, _config));

        public class AssignRoomRequest
        {
            public string? Room { get; set; }
        }

        // Admin-only: move a doctor/nurse to another room (or a new one).
        [HttpPost("users/{id:int}/room")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> AssignRoom(int id, [FromBody] AssignRoomRequest req)
        {
            var user = await _db.StaffUsers.FindAsync(id);
            if (user == null) return NotFound(new { error = "Account not found." });
            if (!IsClinicianRole(user.Role))
                return BadRequest(new { error = "Only doctor and nurse accounts have a room." });
            var (room, roomError) = await ResolveAssignedRoomAsync(req.Room);
            if (roomError != null) return BadRequest(new { error = roomError });
            if (user.OnDuty && !string.Equals(user.AssignedRoom, room, StringComparison.OrdinalIgnoreCase))
            {
                SetOnDuty(user, false, "Room changed");
                user.AssignedRoom = room;
                SetOnDuty(user, true, "Room changed");
            }
            user.AssignedRoom = room;
            await _db.SaveChangesAsync();
            return Ok(new { user.Id, user.AssignedRoom });
        }

        private bool IsCurrentUser(StaffUser user) =>
            string.Equals(user.Username, User.Identity?.Name, StringComparison.OrdinalIgnoreCase);

        // True if turning off / removing this account would leave the system
        // without any active Admin (nobody could manage accounts anymore).
        private async Task<List<StaffUser>> LockActiveAdminsAsync() =>
            await _db.StaffUsers
                .FromSqlRaw("SELECT * FROM staff_users WHERE role = 'Admin' AND is_active = 1 FOR UPDATE")
                .ToListAsync();

        // Admin-only: turn an account off without deleting it (the person
        // can't log in, but the account can be turned back on later).
        [HttpPost("users/{id:int}/deactivate")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Deactivate(int id)
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var activeAdmins = await LockActiveAdminsAsync();
            var user = await _db.StaffUsers.FindAsync(id);
            if (user == null) return NotFound(new { error = "Account not found." });
            if (IsCurrentUser(user))
                return BadRequest(new { error = "You can't deactivate the account you are logged in with." });
            if (user.Role == "Admin" && user.IsActive && activeAdmins.Count <= 1)
                return BadRequest(new { error = "This is the last active Admin account, so it can't be deactivated." });

            user.IsActive = false;
            if (user.OnDuty) SetOnDuty(user, false, "Account deactivated");
            await _db.SaveChangesAsync();
            await transaction.CommitAsync();
            return Ok();
        }

        [HttpPost("users/{id:int}/activate")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Activate(int id)
        {
            var user = await _db.StaffUsers.FindAsync(id);
            if (user == null) return NotFound(new { error = "Account not found." });
            user.IsActive = true;
            await _db.SaveChangesAsync();
            return Ok();
        }

        public class ResetPasswordRequest
        {
            public string NewPassword { get; set; } = "";
        }

        // Admin-only: set a new password for someone who forgot theirs.
        // (The old password can never be read back - only replaced.)
        [HttpPost("users/{id:int}/reset-password")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> ResetPassword(int id, [FromBody] ResetPasswordRequest req)
        {
            var user = await _db.StaffUsers.FindAsync(id);
            if (user == null) return NotFound(new { error = "Account not found." });
            if (!IsValidPassword(req.NewPassword))
                return BadRequest(new { error = PasswordRule });

            user.PasswordHash = Hasher.HashPassword(user, req.NewPassword);
            // New stamp: every session opened with the old password ends.
            user.SecurityStamp = NewStamp();
            await _db.SaveChangesAsync();
            Failures.TryRemove(user.Username, out _);
            return Ok();
        }

        // Admin-only: remove an account permanently.
        [HttpDelete("users/{id:int}")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> RemoveUser(int id)
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var activeAdmins = await LockActiveAdminsAsync();
            var user = await _db.StaffUsers.FindAsync(id);
            if (user == null) return NotFound(new { error = "Account not found." });
            if (IsCurrentUser(user))
                return BadRequest(new { error = "You can't remove the account you are logged in with." });
            if (user.Role == "Admin" && user.IsActive && activeAdmins.Count <= 1)
                return BadRequest(new { error = "This is the last active Admin account, so it can't be removed." });

            _db.StaffUsers.Remove(user);
            await _db.SaveChangesAsync();
            await transaction.CommitAsync();
            return Ok();
        }
    }
}