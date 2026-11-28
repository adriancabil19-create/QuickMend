using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using QuickMend1.Data;
using QuickMend1.Models;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

var hostingPort = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(hostingPort))
{
    if (!int.TryParse(hostingPort, out var port) || port is < 1 or > 65535)
        throw new InvalidOperationException("The PORT environment variable must be a valid TCP port.");
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

builder.Services.AddControllersWithViews();

// --- Database ---
var connectionString = builder.Configuration.GetConnectionString("QuickMend");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("Configure the ConnectionStrings:QuickMend database connection.");

if (!builder.Environment.IsDevelopment())
{
    var connection = new MySqlConnectionStringBuilder(connectionString);
    if (string.IsNullOrWhiteSpace(connection.Password) ||
        string.Equals(connection.UserID, "root", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Production requires a least-privilege database user and a non-empty password.");
}

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseMySql(
        connectionString,
        ServerVersion.AutoDetect(connectionString)
    ));

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    // Anonymous online visit requests: a few per device, so a script
    // cannot bury the real requests. Signed-in staff and the kiosk app
    // (device key) are limited per account/kiosk instead, generously.
    options.AddPolicy("register", context =>
    {
        var user = context.User.Identity?.IsAuthenticated == true ? context.User.Identity.Name
            : QuickMend1.Services.KioskDevice.IsKioskDevice(context) ? "#kiosk-device" : null;
        return user != null
            ? RateLimitPartition.GetFixedWindowLimiter("user:" + user, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            })
            : RateLimitPartition.GetFixedWindowLimiter("ip:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown"), _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(10),
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });
});

// --- Authentication ---
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "QuickMendAuth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
        options.ExpireTimeSpan = TimeSpan.FromDays(36500);
        options.SlidingExpiration = false;
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
        options.Events.OnValidatePrincipal = async context =>
        {
            var username = context.Principal?.Identity?.Name;
            var role = context.Principal?.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value;
            var stamp = context.Principal?.FindFirst(QuickMend1.Controllers.AuthApiController.StampClaim)?.Value;
            var db = context.HttpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
            var user = await db.StaffUsers.AsNoTracking()
                .SingleOrDefaultAsync(staff => staff.Username == username);

            // A password reset changes the stamp, which signs out every
            // session that was opened with the old password.
            if (user == null || !user.IsActive || user.Role != role ||
                !string.Equals(user.SecurityStamp ?? "", stamp ?? "", StringComparison.Ordinal))
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddHostedService<QuickMend1.Services.QueueHousekeeping>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();

// Basic hardening headers: the staff portal must not be framed by another
// site (clickjacking), and browsers must not guess content types.
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Frame-Options"] = "SAMEORIGIN";
    headers["X-Content-Type-Options"] = "nosniff";
    headers["Referrer-Policy"] = "same-origin";
    headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    await next();
});
app.UseStaticFiles();
app.UseRouting();

app.UseAuthentication();
// After authentication, so the "register" limit can tell a signed-in kiosk
// (limited per account) from an anonymous device (limited per IP).
app.UseRateLimiter();
app.UseAuthorization();

// Initialize empty databases from the EF model. Existing databases are kept
// intact and should be upgraded with the SQL scripts in ../database.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    await db.Database.EnsureCreatedAsync();
    await db.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS `daily_counters` (
            `service_date` DATE NOT NULL,
            `ticket_type` VARCHAR(16) NOT NULL,
            `last_number` INT NOT NULL DEFAULT 0,
            PRIMARY KEY (`service_date`, `ticket_type`)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
        """);
    await db.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS `queue_ticket_events` (
            `id` BIGINT NOT NULL AUTO_INCREMENT,
            `ticket_id` INT NOT NULL,
            `queue_num` VARCHAR(10) NOT NULL,
            `service_date` DATE NOT NULL,
            `action` VARCHAR(32) NOT NULL,
            `from_status` VARCHAR(16) NULL,
            `to_status` VARCHAR(16) NULL,
            `old_time` TIME NULL,
            `new_time` TIME NULL,
            `note` VARCHAR(255) NULL,
            `by_user` VARCHAR(50) NULL,
            `at` DATETIME NOT NULL,
            PRIMARY KEY (`id`),
            KEY `ix_queue_ticket_events_ticket` (`ticket_id`)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
        """);
    await db.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS `consult_rooms` (
            `name` VARCHAR(30) NOT NULL,
            `is_ready` TINYINT(1) NOT NULL DEFAULT 1,
            `ready_since` DATETIME NULL,
            `ready_by` VARCHAR(50) NULL,
            `current_ticket_id` INT NULL,
            PRIMARY KEY (`name`)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
        """);
    // Rooms come from Clinic:Rooms ("Room 1,Room 2" by default); new names
    // are added as ready, existing rows keep their state.
    foreach (var roomName in QuickMend1.Controllers.QueueApiController.ConfiguredRooms(builder.Configuration))
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT IGNORE INTO consult_rooms (name, is_ready, ready_since) VALUES ({roomName}, 1, {DateTime.Now})");
    await db.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS `patient_record_audit` (
            `id` BIGINT NOT NULL AUTO_INCREMENT,
            `record_id` INT NOT NULL,
            `action` VARCHAR(16) NOT NULL,
            `by_user` VARCHAR(50) NULL,
            `at` DATETIME NOT NULL,
            `reason` VARCHAR(255) NULL,
            `before_json` LONGTEXT NULL,
            PRIMARY KEY (`id`),
            KEY `ix_patient_record_audit_record` (`record_id`)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
        """);

    await db.Database.ExecuteSqlRawAsync(
        """
        CREATE TABLE IF NOT EXISTS `staff_duty_log` (
            `id` BIGINT NOT NULL AUTO_INCREMENT,
            `staff_user_id` INT NOT NULL,
            `username` VARCHAR(50) NOT NULL,
            `full_name` VARCHAR(100) NULL,
            `role` VARCHAR(20) NOT NULL,
            `room` VARCHAR(30) NULL,
            `is_in` TINYINT(1) NOT NULL,
            `reason` VARCHAR(40) NOT NULL,
            `at` DATETIME NOT NULL,
            `by_user` VARCHAR(50) NULL,
            PRIMARY KEY (`id`),
            KEY `ix_staff_duty_log_at` (`at`),
            KEY `ix_staff_duty_log_user` (`staff_user_id`, `at`)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
        """);

    var requiredColumns = new[]
    {
        (Table: "patient_records", Column: "form_data", Definition: "LONGTEXT NULL"),
        (Table: "patient_records", Column: "is_deleted", Definition: "TINYINT(1) NOT NULL DEFAULT 0"),
        (Table: "patient_records", Column: "deleted_at", Definition: "DATETIME NULL"),
        (Table: "patient_records", Column: "deleted_by", Definition: "VARCHAR(50) NULL"),
        (Table: "queue_tickets", Column: "status_updated_at", Definition: "DATETIME NULL"),
        (Table: "queue_tickets", Column: "status_updated_by", Definition: "VARCHAR(50) NULL"),
        (Table: "queue_tickets", Column: "status_note", Definition: "VARCHAR(255) NULL"),
        (Table: "queue_tickets", Column: "scheduled_time", Definition: "TIME NULL"),
        (Table: "queue_tickets", Column: "queued_at", Definition: "DATETIME NULL"),
        (Table: "queue_tickets", Column: "priority_verified", Definition: "TINYINT(1) NOT NULL DEFAULT 0"),
        (Table: "queue_tickets", Column: "priority_verified_by", Definition: "VARCHAR(50) NULL"),
        (Table: "queue_tickets", Column: "room", Definition: "VARCHAR(30) NULL"),
        (Table: "queue_tickets", Column: "consult_done_at", Definition: "DATETIME NULL"),
        (Table: "patient_records", Column: "deleted_reason", Definition: "VARCHAR(255) NULL"),
        (Table: "patient_records", Column: "updated_by", Definition: "VARCHAR(50) NULL"),
        (Table: "staff_users", Column: "security_stamp", Definition: "VARCHAR(64) NULL"),
        (Table: "staff_users", Column: "assigned_room", Definition: "VARCHAR(30) NULL"),
        (Table: "staff_users", Column: "on_duty", Definition: "TINYINT(1) NOT NULL DEFAULT 0"),
        (Table: "staff_users", Column: "on_duty_since", Definition: "DATETIME NULL")
    };

    var conn = db.Database.GetDbConnection();
    await conn.OpenAsync();
    foreach (var column in requiredColumns)
    {
        using var check = conn.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @tableName AND COLUMN_NAME = @columnName";
        var tableParam = check.CreateParameter();
        tableParam.ParameterName = "@tableName";
        tableParam.Value = column.Table;
        check.Parameters.Add(tableParam);
        var columnParam = check.CreateParameter();
        columnParam.ParameterName = "@columnName";
        columnParam.Value = column.Column;
        check.Parameters.Add(columnParam);

        var exists = Convert.ToInt32(await check.ExecuteScalarAsync()) > 0;
        if (!exists)
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE `{column.Table}` ADD COLUMN `{column.Column}` {column.Definition}";
            await alter.ExecuteNonQueryAsync();
            Console.WriteLine($"Added {column.Table}.{column.Column}.");
        }
    }

    // Older databases stored queue status as ENUM('WAITING','SERVED').
    // Widen it to text for the PENDING/CONFIRMED/NO_SHOW/CANCELLED/DECLINED statuses.
    // Existing values are kept as they are.
    using (var statusType = conn.CreateCommand())
    {
        statusType.CommandText = "SELECT DATA_TYPE FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'queue_tickets' AND COLUMN_NAME = 'status'";
        if (string.Equals(await statusType.ExecuteScalarAsync() as string, "enum", StringComparison.OrdinalIgnoreCase))
        {
            using var widen = conn.CreateCommand();
            widen.CommandText = "ALTER TABLE `queue_tickets` MODIFY COLUMN `status` VARCHAR(16) NOT NULL DEFAULT 'WAITING'";
            await widen.ExecuteNonQueryAsync();
            Console.WriteLine("Widened queue_tickets.status to VARCHAR(16).");
        }
    }

    // Databases created from quickmend_schema.sql stored role as an ENUM
    // without the Kiosk role. Widen it to text; existing roles are kept.
    using (var roleType = conn.CreateCommand())
    {
        roleType.CommandText = "SELECT DATA_TYPE FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'staff_users' AND COLUMN_NAME = 'role'";
        if (string.Equals(await roleType.ExecuteScalarAsync() as string, "enum", StringComparison.OrdinalIgnoreCase))
        {
            using var widen = conn.CreateCommand();
            widen.CommandText = "ALTER TABLE `staff_users` MODIFY COLUMN `role` VARCHAR(20) NOT NULL";
            await widen.ExecuteNonQueryAsync();
            Console.WriteLine("Widened staff_users.role to VARCHAR(20).");
        }
    }
    await conn.CloseAsync();

    if (!await db.StaffUsers.AnyAsync())
    {
        var username = builder.Configuration["InitialAdmin:Username"];
        var password = builder.Configuration["InitialAdmin:Password"];
        if (string.IsNullOrWhiteSpace(username) || !QuickMend1.Controllers.AuthApiController.IsValidPassword(password))
            throw new InvalidOperationException(
                "No staff account exists. Set InitialAdmin:Username and InitialAdmin:Password once, then remove those bootstrap settings. " + QuickMend1.Controllers.AuthApiController.PasswordRule);

        var hasher = new Microsoft.AspNetCore.Identity.PasswordHasher<StaffUser>();
        var admin = new StaffUser
        {
            Username = username.Trim(),
            FullName = "Administrator",
            Role = "Admin",
            IsActive = true,
            CreatedAt = DateTime.Now,
            SecurityStamp = Guid.NewGuid().ToString("N")
        };
        admin.PasswordHash = hasher.HashPassword(admin, password);
        db.StaffUsers.Add(admin);
        await db.SaveChangesAsync();
        Console.WriteLine($"Seeded initial administrator account '{admin.Username}'. Remove the bootstrap password from configuration.");
    }
}

app.MapControllers();
app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();