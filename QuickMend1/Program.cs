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
});

// --- Authentication ---
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "QuickMendAuth";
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
            var db = context.HttpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
            var user = await db.StaffUsers.AsNoTracking()
                .SingleOrDefaultAsync(staff => staff.Username == username);

            if (user == null || !user.IsActive || user.Role != role)
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
    });
builder.Services.AddAuthorization();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();

app.UseAuthentication();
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

    var requiredColumns = new[]
    {
        (Table: "patient_records", Column: "form_data", Definition: "LONGTEXT NULL"),
        (Table: "patient_records", Column: "is_deleted", Definition: "TINYINT(1) NOT NULL DEFAULT 0"),
        (Table: "patient_records", Column: "deleted_at", Definition: "DATETIME NULL"),
        (Table: "patient_records", Column: "deleted_by", Definition: "VARCHAR(50) NULL"),
        (Table: "queue_tickets", Column: "status_updated_at", Definition: "DATETIME NULL"),
        (Table: "queue_tickets", Column: "status_updated_by", Definition: "VARCHAR(50) NULL"),
        (Table: "queue_tickets", Column: "status_note", Definition: "VARCHAR(255) NULL"),
        (Table: "queue_tickets", Column: "scheduled_time", Definition: "TIME NULL")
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
    await conn.CloseAsync();

    if (!await db.StaffUsers.AnyAsync())
    {
        var username = builder.Configuration["InitialAdmin:Username"];
        var password = builder.Configuration["InitialAdmin:Password"];
        if (string.IsNullOrWhiteSpace(username) || !QuickMend1.Controllers.AuthApiController.IsValidPassword(password))
            throw new InvalidOperationException(
                "No staff account exists. Set InitialAdmin:Username and InitialAdmin:Password (at least 8 letters/numbers only) once, then remove those bootstrap settings.");

        var hasher = new Microsoft.AspNetCore.Identity.PasswordHasher<StaffUser>();
        var admin = new StaffUser
        {
            Username = username.Trim(),
            FullName = "Administrator",
            Role = "Admin",
            IsActive = true,
            CreatedAt = DateTime.Now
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