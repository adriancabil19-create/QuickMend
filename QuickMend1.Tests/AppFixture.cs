using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using MySqlConnector;

namespace QuickMend1.Tests;

// Starts the real app against a throwaway MySQL database (synthetic data
// only) and drops it afterwards. The server comes from QUICKMEND_TEST_MYSQL
// (a connection string without Database=), default local XAMPP root.
public sealed class AppFixture : IAsyncLifetime
{
    public const string AdminUser = "testadmin";
    public const string AdminPassword = "TestAdmin-Password-1";
    public const string KioskKey = "test-device-key-0123456789-abcdefghijklmn";

    private readonly string _server =
        Environment.GetEnvironmentVariable("QUICKMEND_TEST_MYSQL") ?? "Server=localhost;Port=3306;User=root;Password=;";
    private readonly string _database = "quickmend_test_" + Guid.NewGuid().ToString("N")[..12];
    private WebApplicationFactory<Program>? _factory;

    public string Today => DateTime.Today.ToString("yyyy-MM-dd");

    public async Task InitializeAsync()
    {
        // Program reads configuration while it builds, so settings go in
        // through environment variables before the host starts.
        Environment.SetEnvironmentVariable("ConnectionStrings__QuickMend", $"{_server.TrimEnd(';')};Database={_database};");
        Environment.SetEnvironmentVariable("InitialAdmin__Username", AdminUser);
        Environment.SetEnvironmentVariable("InitialAdmin__Password", AdminPassword);
        Environment.SetEnvironmentVariable("Kiosk__DeviceKey", KioskKey);
        Environment.SetEnvironmentVariable("Clinic__Rooms", "Room 1,Room 2");
        Environment.SetEnvironmentVariable("RateLimits__LoginPerMinute", "1000");
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseEnvironment("Development"));
        using var warmup = _factory.CreateClient();
        (await warmup.GetAsync("/")).EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync()
    {
        if (_factory != null) await _factory.DisposeAsync();
        await using var conn = new MySqlConnection(_server);
        await conn.OpenAsync();
        await using var cmd = new MySqlCommand($"DROP DATABASE IF EXISTS `{_database}`", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    // A client with its own cookie jar (one signed-in person).
    public HttpClient Anonymous() =>
        _factory!.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true, AllowAutoRedirect = false });

    public async Task<HttpClient> SignIn(string username, string password)
    {
        var client = Anonymous();
        var res = await client.PostAsJsonAsync("/api/auth/login", new { username, password });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return client;
    }

    public Task<HttpClient> Admin() => SignIn(AdminUser, AdminPassword);

    private static int _seq;
    // Creates an account with a unique username and returns it signed in.
    public async Task<(HttpClient Client, string Username, int Id)> NewStaff(string role, string? room = null)
    {
        var username = $"{role.ToLowerInvariant()}{Interlocked.Increment(ref _seq)}";
        const string password = "Staff-Password-123";
        using var admin = await Admin();
        var res = await admin.PostAsJsonAsync("/api/auth/users", new { username, fullName = $"Test {role} {_seq}", password, role, assignedRoom = room });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var id = (await Json(res)).GetProperty("id").GetInt32();
        return (await SignIn(username, password), username, id);
    }

    public async Task<JsonElement> WalkIn(string firstName, string reason = "Check-up")
    {
        using var kiosk = Anonymous();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/queue/walkin")
        {
            Content = JsonContent.Create(new
            {
                lastName = "Testcase", firstName, bday = "1990-01-01", gender = "Female",
                patientCategory = "Regular", contact = "09170000000", address = "Purok 1, Buaya", reasonForVisit = reason
            })
        };
        req.Headers.Add("X-QuickMend-Kiosk-Key", KioskKey);
        var res = await kiosk.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await Json(res);
    }

    public static async Task<JsonElement> Json(HttpResponseMessage res)
    {
        var text = await res.Content.ReadAsStringAsync();
        try { return JsonDocument.Parse(text).RootElement.Clone(); }
        catch (JsonException) { throw new InvalidOperationException($"{(int)res.StatusCode} not JSON: {text[..Math.Min(600, text.Length)]}"); }
    }
}

[CollectionDefinition("app")]
public class AppCollection : ICollectionFixture<AppFixture> { }
