using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using QuickMend1.Controllers;

namespace QuickMend1.Tests;

// Role boundaries and what the public can see.
[Collection("app")]
public class AccessTests(AppFixture app)
{
    [Fact]
    public async Task WalkIn_without_or_with_wrong_device_key_is_refused()
    {
        using var client = app.Anonymous();
        var body = new { lastName = "X", firstName = "Y", bday = "1990-01-01", gender = "Male", patientCategory = "Regular", contact = "09170000000", address = "A", reasonForVisit = "B" };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/queue/walkin", body)).StatusCode);

        var wrong = new HttpRequestMessage(HttpMethod.Post, "/api/queue/walkin") { Content = JsonContent.Create(body) };
        wrong.Headers.Add("X-QuickMend-Kiosk-Key", "wrong-key-wrong-key-wrong-key-wrong-key");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(wrong)).StatusCode);
    }

    [Fact]
    public async Task Public_queue_and_monitor_never_show_patient_names_or_reasons()
    {
        await app.WalkIn("Privacycheck", "Secret reason for visit");
        using var client = app.Anonymous();
        var queue = await (await client.GetAsync($"/api/queue?date={app.Today}")).Content.ReadAsStringAsync();
        var monitor = await (await client.GetAsync($"/api/queue/monitor?date={app.Today}")).Content.ReadAsStringAsync();
        foreach (var text in new[] { queue, monitor })
        {
            Assert.DoesNotContain("Privacycheck", text);
            Assert.DoesNotContain("Testcase", text);
            Assert.DoesNotContain("Secret reason", text);
        }
    }

    [Fact]
    public async Task Public_cannot_read_other_days()
    {
        using var client = app.Anonymous();
        var res = await client.GetAsync($"/api/queue?date={DateTime.Today.AddDays(-1):yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task Receptionist_and_anonymous_cannot_read_patient_records()
    {
        var (recep, _, _) = await app.NewStaff("Receptionist");
        Assert.Equal(HttpStatusCode.Forbidden, (await recep.GetAsync($"/api/records?date={app.Today}")).StatusCode);
        using var anon = app.Anonymous();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync($"/api/records?date={app.Today}")).StatusCode);
    }

    [Fact]
    public async Task Only_the_doctor_can_write_the_diagnosis()
    {
        await app.WalkIn("Diagnosis");
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var (doctor, _, _) = await app.NewStaff("Doctor", "Room 2");
        var records = await AppFixture.Json(await doctor.GetAsync($"/api/records?date={app.Today}"));
        var id = records.EnumerateArray().First(r => r.GetProperty("firstName").GetString() == "Diagnosis").GetProperty("id").GetInt32();

        var byNurse = await nurse.PutAsJsonAsync($"/api/records/{id}", new { diagnosis = "Nurse wrote this" });
        Assert.Equal(HttpStatusCode.Forbidden, byNurse.StatusCode);
        var nurseVitals = await nurse.PutAsJsonAsync($"/api/records/{id}", new { bloodPressure = "120/80" });
        Assert.Equal(HttpStatusCode.OK, nurseVitals.StatusCode);
        var byDoctor = await doctor.PutAsJsonAsync($"/api/records/{id}", new { bloodPressure = "120/80", diagnosis = "Synthetic test diagnosis" });
        Assert.Equal(HttpStatusCode.OK, byDoctor.StatusCode);
    }

    [Fact]
    public async Task Stale_profile_save_is_refused_instead_of_overwriting()
    {
        await app.WalkIn("Concurrency");
        var (doctor, _, _) = await app.NewStaff("Doctor", "Room 2");
        var records = await AppFixture.Json(await doctor.GetAsync($"/api/records?date={app.Today}"));
        var rec = records.EnumerateArray().First(r => r.GetProperty("firstName").GetString() == "Concurrency");
        var id = rec.GetProperty("id").GetInt32();
        var loaded = rec.GetProperty("updatedAt").GetDateTime();

        await Task.Delay(1100); // MySQL DATETIME keeps whole seconds
        Assert.Equal(HttpStatusCode.OK, (await doctor.PutAsJsonAsync($"/api/records/{id}", new { temperature = "37.0", expectedUpdatedAt = loaded })).StatusCode);
        var second = await doctor.PutAsJsonAsync($"/api/records/{id}", new { temperature = "38.0", expectedUpdatedAt = loaded });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task Only_admin_manages_accounts_and_reads_time_in_records()
    {
        var (doctor, _, _) = await app.NewStaff("Doctor", "Room 1");
        Assert.Equal(HttpStatusCode.Forbidden, (await doctor.GetAsync("/api/auth/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await doctor.GetAsync("/api/auth/duty-log")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await doctor.PostAsJsonAsync("/api/auth/users",
            new { username = "sneaky", password = "Sneaky-Password-1", role = "Admin" })).StatusCode);
    }

    [Theory]
    [InlineData(null, 12)]
    [InlineData("8", 8)]
    [InlineData("0", 12)]
    [InlineData("99", 12)]
    [InlineData("abc", 12)]
    public void Session_length_is_one_shift_by_default(string? setting, int expected)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Auth:SessionHours"] = setting })
            .Build();
        Assert.Equal(expected, AuthApiController.SessionHours(config));
    }
}
