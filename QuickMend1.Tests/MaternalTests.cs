using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace QuickMend1.Tests;

// Prenatal care: pregnancy records, visits, follow-up registry, audit and
// permissions. Synthetic patients only; no clinical values are judged.
[Collection("app")]
public class MaternalTests(AppFixture app)
{
    private static string Day(int offset) => DateTime.Today.AddDays(offset).ToString("yyyy-MM-dd");

    private async Task<int> RecordOf(HttpClient c, string firstName)
    {
        await app.WalkIn(firstName);
        var records = await AppFixture.Json(await c.GetAsync($"/api/records?date={app.Today}"));
        return records.EnumerateArray().First(r => r.GetProperty("firstName").GetString() == firstName).GetProperty("id").GetInt32();
    }

    private static async Task<JsonElement> Start(HttpClient c, int recordId, object? extra = null)
    {
        var res = await c.PostAsJsonAsync("/api/maternal/episodes", extra ?? new { recordId, lmp = Day(-70), edd = Day(210), gravida = 2, para = 1 });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await AppFixture.Json(res);
    }

    [Fact]
    public async Task A_pregnancy_follows_the_patient_and_links_visits_to_that_days_record()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var first = await RecordOf(nurse, "Prenatalone");
        var ep = await Start(nurse, first);
        var epId = ep.GetProperty("id").GetInt32();

        var visit = await nurse.PostAsJsonAsync($"/api/maternal/episodes/{epId}/visits", new
        {
            visitDate = app.Today, gaWeeks = 10, gaDays = 2, bloodPressure = "110/70", weightKg = 55.5, fundalHeightCm = 10, fetalHeartRate = 150,
            findings = "Synthetic findings", careGiven = "Synthetic care", nextVisitDate = Day(28)
        });
        Assert.Equal(HttpStatusCode.OK, visit.StatusCode);
        Assert.Equal(first, (await AppFixture.Json(visit)).GetProperty("patientRecordId").GetInt32());

        // Another visit record of the same patient (same name and birthday,
        // saved yesterday) sees the same pregnancy, and a visit on that day links to it.
        var earlier = await nurse.PostAsJsonAsync("/api/records", new
        {
            serviceDate = Day(-1), caseNo = "SYN-" + Guid.NewGuid().ToString("N")[..8], formType = "Case Investigation", lastName = "Testcase", firstName = "Prenatalone",
            bday = "1990-01-01", gender = "Female", formData = "[]"
        });
        Assert.Equal(HttpStatusCode.OK, earlier.StatusCode);
        var earlierId = (await AppFixture.Json(earlier)).GetProperty("id").GetInt32();
        var view = await AppFixture.Json(await nurse.GetAsync($"/api/maternal/patient?recordId={earlierId}"));
        var episode = view.GetProperty("episodes").EnumerateArray().Single();
        Assert.Equal(epId, episode.GetProperty("id").GetInt32());
        Assert.Single(episode.GetProperty("visits").EnumerateArray());
        var yesterday = await nurse.PostAsJsonAsync($"/api/maternal/episodes/{epId}/visits", new { visitDate = Day(-1) });
        Assert.Equal(earlierId, (await AppFixture.Json(yesterday)).GetProperty("patientRecordId").GetInt32());

        // A different person with the same name but another birthday does not.
        var other = await nurse.PostAsJsonAsync("/api/records", new
        {
            serviceDate = Day(-2), caseNo = "SYN-" + Guid.NewGuid().ToString("N")[..8], formType = "Case Investigation", lastName = "Testcase", firstName = "Prenatalone",
            bday = "1995-05-05", gender = "Female", formData = "[]"
        });
        var otherId = (await AppFixture.Json(other)).GetProperty("id").GetInt32();
        var otherView = await AppFixture.Json(await nurse.GetAsync($"/api/maternal/patient?recordId={otherId}"));
        Assert.Empty(otherView.GetProperty("episodes").EnumerateArray());
    }

    [Fact]
    public async Task Only_one_active_pregnancy_per_patient_even_when_started_twice_at_once()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var (doctor, _, _) = await app.NewStaff("Doctor", "Room 2");
        var rec = await RecordOf(nurse, "Prenataltwice");
        var body = new { recordId = rec, lmp = Day(-60) };
        var results = await Task.WhenAll(nurse.PostAsJsonAsync("/api/maternal/episodes", body), doctor.PostAsJsonAsync("/api/maternal/episodes", body));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Invalid_entries_are_refused()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var rec = await RecordOf(nurse, "Prenatalinvalid");
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync("/api/maternal/episodes", new { recordId = rec, lmp = Day(5) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync("/api/maternal/episodes", new { recordId = rec, gravida = 1, para = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync("/api/maternal/episodes", new { recordId = rec, highRisk = true })).StatusCode);
        var epId = (await Start(nurse, rec)).GetProperty("id").GetInt32();
        var url = $"/api/maternal/episodes/{epId}/visits";
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync(url, new { visitDate = Day(1) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync(url, new { visitDate = app.Today, bloodPressure = "high" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync(url, new { visitDate = app.Today, nextVisitDate = Day(-1) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync(url, new { visitDate = app.Today, gaWeeks = 60 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await nurse.PostAsJsonAsync(url, new { visitDate = app.Today })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await nurse.PostAsJsonAsync(url, new { visitDate = app.Today })).StatusCode);
    }

    [Fact]
    public async Task A_male_record_cannot_start_a_pregnancy()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var rec = await RecordOf(nurse, "Prenatalmale");
        Assert.Equal(HttpStatusCode.OK, (await nurse.PutAsJsonAsync($"/api/records/{rec}", new { gender = "Male" })).StatusCode);
        var res = await nurse.PostAsJsonAsync("/api/maternal/episodes", new { recordId = rec });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Edits_keep_the_previous_version_and_stale_saves_are_refused()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var rec = await RecordOf(nurse, "Prenatalaudit");
        var epId = (await Start(nurse, rec)).GetProperty("id").GetInt32();
        var visit = await AppFixture.Json(await nurse.PostAsJsonAsync($"/api/maternal/episodes/{epId}/visits", new { visitDate = app.Today, bloodPressure = "100/60" }));
        var id = visit.GetProperty("id").GetInt32();
        var loaded = visit.GetProperty("updatedAt").GetDateTime();

        await Task.Delay(1100);
        Assert.Equal(HttpStatusCode.OK, (await nurse.PutAsJsonAsync($"/api/maternal/visits/{id}", new { visitDate = app.Today, bloodPressure = "110/70", expectedUpdatedAt = loaded })).StatusCode);
        var stale = await nurse.PutAsJsonAsync($"/api/maternal/visits/{id}", new { visitDate = app.Today, bloodPressure = "120/80", expectedUpdatedAt = loaded });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        var history = await AppFixture.Json(await nurse.GetAsync($"/api/maternal/history?entity=prenatal_visit&id={id}"));
        var before = history.EnumerateArray().Single();
        Assert.Contains("100/60", before.GetProperty("before").GetString());
    }

    [Fact]
    public async Task Closing_locks_the_record_and_only_admin_reopens()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        using var admin = await app.Admin();
        var rec = await RecordOf(nurse, "Prenatalclose");
        var epId = (await Start(nurse, rec)).GetProperty("id").GetInt32();

        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync($"/api/maternal/episodes/{epId}/close", new { status = "DELIVERED", outcome = "Made up", outcomeDate = app.Today })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync($"/api/maternal/episodes/{epId}/close", new { status = "DELIVERED", outcome = "Live birth", outcomeDate = Day(2) })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await nurse.PostAsJsonAsync($"/api/maternal/episodes/{epId}/close", new { status = "DELIVERED", outcome = "Live birth", outcomeDate = app.Today, place = "Synthetic hospital" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync($"/api/maternal/episodes/{epId}/visits", new { visitDate = app.Today })).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await nurse.PostAsJsonAsync($"/api/maternal/episodes/{epId}/reopen", new { reason = "Mistake" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/maternal/episodes/{epId}/reopen", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/maternal/episodes/{epId}/reopen", new { reason = "Closed on the wrong patient" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await nurse.PostAsJsonAsync($"/api/maternal/episodes/{epId}/visits", new { visitDate = app.Today })).StatusCode);
    }

    [Fact]
    public async Task Registry_lists_overdue_follow_ups()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var rec = await RecordOf(nurse, "Prenataloverdue");
        var epId = (await Start(nurse, rec, new { recordId = rec, lmp = Day(-100), edd = Day(20), highRisk = true, riskNotes = "Synthetic risk note" })).GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.OK, (await nurse.PostAsJsonAsync($"/api/maternal/episodes/{epId}/visits", new { visitDate = Day(-30), nextVisitDate = Day(-3) })).StatusCode);

        var reg = await AppFixture.Json(await nurse.GetAsync("/api/maternal/registry?overdue=true"));
        var row = reg.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("episodeId").GetInt32() == epId);
        Assert.True(row.GetProperty("overdue").GetBoolean());
        Assert.Equal(3, row.GetProperty("daysOverdue").GetInt32());
        Assert.True(row.GetProperty("highRisk").GetBoolean());
        Assert.True(reg.GetProperty("summary").GetProperty("overdue").GetInt32() >= 1);
        Assert.True(reg.GetProperty("summary").GetProperty("dueWithin30Days").GetInt32() >= 1);

        // A newer visit clears the overdue flag.
        await nurse.PostAsJsonAsync($"/api/maternal/episodes/{epId}/visits", new { visitDate = app.Today, nextVisitDate = Day(14) });
        var after = await AppFixture.Json(await nurse.GetAsync("/api/maternal/registry?overdue=true"));
        Assert.DoesNotContain(after.GetProperty("rows").EnumerateArray(), r => r.GetProperty("episodeId").GetInt32() == epId);
    }

    [Fact]
    public async Task Receptionist_and_public_have_no_access()
    {
        var (recep, _, _) = await app.NewStaff("Receptionist");
        Assert.Equal(HttpStatusCode.Forbidden, (await recep.GetAsync("/api/maternal/registry")).StatusCode);
        using var anon = app.Anonymous();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/maternal/registry")).StatusCode);
    }
}
