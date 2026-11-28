using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace QuickMend1.Tests;

// NCD monitoring: monitoring is not a diagnosis (doctor-only assessment),
// readings validated but never classified, follow-up, stop/resume, void,
// audit and permissions. Synthetic patients and values only.
[Collection("app")]
public class NcdTests(AppFixture app)
{
    private static string Day(int offset) => DateTime.Today.AddDays(offset).ToString("yyyy-MM-dd");
    private static string Now(int minutes = 0) => DateTime.Now.AddMinutes(minutes).ToString("yyyy-MM-ddTHH:mm");

    private async Task<int> RecordOf(HttpClient c, string firstName)
    {
        await app.WalkIn(firstName);
        var records = await AppFixture.Json(await c.GetAsync($"/api/records?date={app.Today}"));
        return records.EnumerateArray().First(r => r.GetProperty("firstName").GetString() == firstName).GetProperty("id").GetInt32();
    }

    private static async Task<JsonElement> Start(HttpClient c, int rec, string condition = "HYPERTENSION", string? next = null)
    {
        var res = await c.PostAsJsonAsync("/api/ncd/conditions", new { recordId = rec, condition, currentMedicines = "As reported (synthetic)", nextFollowUp = next });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await AppFixture.Json(res);
    }

    [Fact]
    public async Task Monitoring_starts_as_monitoring_and_only_a_doctor_confirms()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var (doctor, _, _) = await app.NewStaff("Doctor", "Room 2");
        using var admin = await app.Admin();
        var rec = await RecordOf(nurse, "Ncdassess");
        var c = await Start(nurse, rec);
        Assert.Equal("MONITORING", c.GetProperty("status").GetString());
        var id = c.GetProperty("id").GetInt32();

        var body = new { status = "CONFIRMED", note = "Synthetic: confirmed on repeat readings" };
        Assert.Equal(HttpStatusCode.Forbidden, (await nurse.PostAsJsonAsync($"/api/ncd/conditions/{id}/assess", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync($"/api/ncd/conditions/{id}/assess", body)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await doctor.PostAsJsonAsync($"/api/ncd/conditions/{id}/assess", new { status = "CONFIRMED" })).StatusCode);
        var ok = await doctor.PostAsJsonAsync($"/api/ncd/conditions/{id}/assess", body);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("CONFIRMED", (await AppFixture.Json(ok)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task One_active_entry_per_condition_even_when_started_twice_at_once()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var (doctor, _, _) = await app.NewStaff("Doctor", "Room 2");
        var rec = await RecordOf(nurse, "Ncdtwice");
        var body = new { recordId = rec, condition = "DIABETES" };
        var results = await Task.WhenAll(nurse.PostAsJsonAsync("/api/ncd/conditions", body), doctor.PostAsJsonAsync("/api/ncd/conditions", body));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        // A different condition for the same patient is fine.
        await Start(nurse, rec, "HYPERTENSION");
    }

    [Fact]
    public async Task Readings_are_validated_and_stored_as_measured()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var rec = await RecordOf(nurse, "Ncdreadings");
        async Task<HttpStatusCode> Add(object body) => (await nurse.PostAsJsonAsync("/api/ncd/readings", body)).StatusCode;

        Assert.Equal(HttpStatusCode.BadRequest, await Add(new { recordId = rec, measuredAt = Now(), kind = "BP", systolic = 80, diastolic = 120 }));   // swapped
        Assert.Equal(HttpStatusCode.BadRequest, await Add(new { recordId = rec, measuredAt = Now(60), kind = "BP", systolic = 120, diastolic = 80 })); // future
        Assert.Equal(HttpStatusCode.BadRequest, await Add(new { recordId = rec, measuredAt = Now(), kind = "GLUCOSE", glucose = 110 }));               // no unit
        Assert.Equal(HttpStatusCode.BadRequest, await Add(new { recordId = rec, measuredAt = Now(), kind = "GLUCOSE", glucose = 110, glucoseUnit = "mmol/L", glucoseContext = "FASTING" })); // implausible for unit
        Assert.Equal(HttpStatusCode.OK, await Add(new { recordId = rec, measuredAt = Now(), kind = "BP", systolic = 150, diastolic = 95, pulse = 80 }));
        Assert.Equal(HttpStatusCode.OK, await Add(new { recordId = rec, measuredAt = Now(), kind = "GLUCOSE", glucose = 6.1, glucoseUnit = "mmol/L", glucoseContext = "FASTING" }));

        var view = await AppFixture.Json(await nurse.GetAsync($"/api/ncd/patient?recordId={rec}"));
        var text = view.GetRawText();
        Assert.Equal(2, view.GetProperty("readings").GetArrayLength());
        // The system never labels a reading.
        Assert.DoesNotContain("\"high", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"normal", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Registry_shows_latest_readings_and_overdue_follow_up()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var rec = await RecordOf(nurse, "Ncdregistry");
        var c = await Start(nurse, rec, "HYPERTENSION", Day(7));
        await nurse.PostAsJsonAsync("/api/ncd/readings", new { recordId = rec, measuredAt = Now(-120), kind = "BP", systolic = 140, diastolic = 90 });
        await nurse.PostAsJsonAsync("/api/ncd/readings", new { recordId = rec, measuredAt = Now(-1), kind = "BP", systolic = 132, diastolic = 84 });

        var reg = await AppFixture.Json(await nurse.GetAsync("/api/ncd/registry?q=Ncdregistry"));
        var row = reg.GetProperty("rows").EnumerateArray().Single();
        Assert.Equal("132/84", row.GetProperty("lastBp").GetString());
        Assert.False(row.GetProperty("overdue").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PutAsJsonAsync($"/api/ncd/conditions/{c.GetProperty("id").GetInt32()}",
            new { nextFollowUp = Day(-1) })).StatusCode);   // follow-up cannot be set in the past
    }

    [Fact]
    public async Task Stopping_and_resuming_keeps_a_confirmed_diagnosis()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var (doctor, _, _) = await app.NewStaff("Doctor", "Room 2");
        var rec = await RecordOf(nurse, "Ncdstop");
        var id = (await Start(nurse, rec, "DIABETES")).GetProperty("id").GetInt32();
        await doctor.PostAsJsonAsync($"/api/ncd/conditions/{id}/assess", new { status = "CONFIRMED", note = "Synthetic basis" });

        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync($"/api/ncd/conditions/{id}/stop", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await nurse.PostAsJsonAsync($"/api/ncd/conditions/{id}/stop", new { reason = "Moved away (synthetic)" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PutAsJsonAsync($"/api/ncd/conditions/{id}", new { history = "x" })).StatusCode);
        var resumed = await nurse.PostAsync($"/api/ncd/conditions/{id}/resume", null);
        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        Assert.Equal("CONFIRMED", (await AppFixture.Json(resumed)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Only_admin_voids_a_reading_and_corrections_keep_history()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        using var admin = await app.Admin();
        var rec = await RecordOf(nurse, "Ncdvoid");
        var reading = await AppFixture.Json(await nurse.PostAsJsonAsync("/api/ncd/readings", new { recordId = rec, measuredAt = Now(), kind = "BP", systolic = 128, diastolic = 82 }));
        var id = reading.GetProperty("id").GetInt32();
        var loaded = reading.GetProperty("updatedAt").GetDateTime();

        await Task.Delay(1100);
        var fix = new { recordId = rec, measuredAt = reading.GetProperty("measuredAt").GetString(), kind = "BP", systolic = 138, diastolic = 82, expectedUpdatedAt = loaded };
        Assert.Equal(HttpStatusCode.OK, (await nurse.PutAsJsonAsync($"/api/ncd/readings/{id}", fix)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await nurse.PutAsJsonAsync($"/api/ncd/readings/{id}", fix)).StatusCode);
        var history = await AppFixture.Json(await nurse.GetAsync($"/api/ncd/history?entity=ncd_reading&id={id}"));
        Assert.Contains("128", history.EnumerateArray().Single().GetProperty("before").GetString());

        Assert.Equal(HttpStatusCode.Forbidden, (await nurse.PostAsJsonAsync($"/api/ncd/readings/{id}/void", new { reason = "Mistake" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/ncd/readings/{id}/void", new { reason = "Wrong patient" })).StatusCode);
        var reg = await AppFixture.Json(await nurse.GetAsync($"/api/ncd/patient?recordId={rec}"));
        Assert.True(reg.GetProperty("readings").EnumerateArray().Single().GetProperty("isVoided").GetBoolean());
    }

    [Fact]
    public async Task Referral_needs_a_note_and_receptionist_has_no_access()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var (recep, _, _) = await app.NewStaff("Receptionist");
        var rec = await RecordOf(nurse, "Ncdrefer");
        var id = (await Start(nurse, rec)).GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PutAsJsonAsync($"/api/ncd/conditions/{id}", new { referralStatus = "REFERRED" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await nurse.PutAsJsonAsync($"/api/ncd/conditions/{id}", new { referralStatus = "REFERRED", referralNote = "Synthetic district hospital" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await recep.GetAsync("/api/ncd/registry")).StatusCode);
        using var anon = app.Anonymous();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/ncd/registry")).StatusCode);
    }
}
