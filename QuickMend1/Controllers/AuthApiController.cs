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
using System.Data;

namespace QuickMend1.Controllers
{
    [ApiController]
    [Route("api/auth")]
    public class AuthApiController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        private static readonly PasswordHasher<StaffUser> Hasher = new();
        public static readonly string[] ValidRoles = { "Admin", "Receptionist", "Nurse", "Doctor" };
        public const int MinPasswordLength = 8;
        public const string PasswordRule = "Password must be at least 8 characters and use letters and numbers only.";

        // Shared password rule: letters (A-Z, a-z) and digits only, minimum length.
        public static bool IsValidPassword([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? password) =>
            !string.IsNullOrEmpty(password) &&
            password.Length >= MinPasswordLength &&
            password.All(char.IsAsciiLetterOrDigit);

        public AuthApiController(ApplicationDbContext db)
        {
            _db = db;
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
            var user = await _db.StaffUsers
                .FirstOrDefaultAsync(u => u.Username == req.Username && u.IsActive);

            // Same generic error either way - don't reveal whether the
            // username exists.
            if (user == null)
                return Unauthorized(new { error = "Invalid username or password." });

            var verify = Hasher.VerifyHashedPassword(user, user.PasswordHash, req.Password);
            if (verify == PasswordVerificationResult.Failed)
                return Unauthorized(new { error = "Invalid username or password." });

            var claims = new List<Claim>
            {
                new Claim(ClaimTypes.Name, user.Username),
                new Claim(ClaimTypes.Role, user.Role),
                new Claim("FullName", user.FullName ?? user.Username)
            };
            var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            await HttpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(identity),
                new AuthenticationProperties { IsPersistent = true, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(12) });

            return Ok(new { username = user.Username, role = user.Role, fullName = user.FullName ?? user.Username });
        }

        [HttpPost("logout")]
        [AllowAnonymous]
        public async Task<IActionResult> Logout()
        {
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Ok();
        }

        // Lets the page check "am I still logged in?" after a refresh,
        // since the cookie survives a reload even though the JS state doesn't.
        [HttpGet("me")]
        [AllowAnonymous]
        public IActionResult Me()
        {
            if (User.Identity?.IsAuthenticated != true)
                return NoContent();

            return Ok(new
            {
                username = User.Identity?.Name,
                role = User.FindFirstValue(ClaimTypes.Role),
                fullName = User.FindFirstValue("FullName")
            });
        }

        public class CreateUserRequest
        {
            public string Username { get; set; } = "";
            public string Password { get; set; } = "";
            public string? FullName { get; set; }
            public string Role { get; set; } = "";
        }

        // Admin-only: create a new staff account. This is how you add
        // Receptionist/Nurse/Doctor logins - there's no SQL script for
        // this on purpose, because passwords must go through the hasher.
        [HttpPost("users")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> CreateUser([FromBody] CreateUserRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
                return BadRequest(new { error = "Username and password are required." });
            if (!IsValidPassword(req.Password))
                return BadRequest(new { error = PasswordRule });
            if (!ValidRoles.Contains(req.Role))
                return BadRequest(new { error = "Role must be one of: " + string.Join(", ", ValidRoles) });
            if (await _db.StaffUsers.AnyAsync(u => u.Username == req.Username))
                return Conflict(new { error = "That username is already taken." });

            var user = new StaffUser
            {
                Username = req.Username,
                FullName = req.FullName,
                Role = req.Role,
                IsActive = true,
                CreatedAt = DateTime.Now
            };
            user.PasswordHash = Hasher.HashPassword(user, req.Password);

            _db.StaffUsers.Add(user);
            await _db.SaveChangesAsync();
            return Ok(new { user.Id, user.Username, user.FullName, user.Role });
        }

        [HttpGet("users")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> ListUsers()
        {
            var users = await _db.StaffUsers
                .OrderBy(u => u.Username)
                .Select(u => new { u.Id, u.Username, u.FullName, u.Role, u.IsActive, u.CreatedAt })
                .ToListAsync();
            return Ok(users);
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
            await _db.SaveChangesAsync();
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