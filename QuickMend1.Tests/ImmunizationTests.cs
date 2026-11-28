using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace QuickMend1.Tests;

// Child health: Admin-maintained vaccine list, doses, follow-up, void,
// audit and growth. Synthetic vaccines and patients only; no real schedule.
[Collection("app")]
public class ImmunizationTests(AppFixture app)
{
    private static int _n;
    private static string Day(int offset) => DateTime.Today.AddDays(offset).ToString("yyyy-MM-dd");

    private async Task<int> NewVaccine(int doses = 3)
    {
        using var admin = await app.Admin();
        var res = await admin.PostAsJsonAsync("/api/immunization/vaccines", new { name = $"Testvax {Interlocked.Increment(ref _n)}", dosesInSeries = doses });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await AppFixture.Json(res)).GetProperty("id").GetInt32();
    }

    private async Task<int> RecordOf(HttpClient c, string firstName)
    {
        await app.WalkIn(firstName);   // birthday 1990-01-01 (synthetic)
        var records = await AppFixture.Json(await c.GetAsync($"/api/records?date={app.Today}"));
        return records.EnumerateArray().First(r => r.GetProperty("firstName").GetString() == firstName).GetProperty("id").GetInt32();
    }

    private static Task<HttpResponseMessage> Give(HttpClient c, int record, int vaccine, int dose, string date, string? next = null) =>
        c.PostAsJsonAsync("/api/immunization/doses", new { recordId = record, vaccineId = vaccine, doseNumber = dose, dateGiven = date, nextDueDate = next, lotNo = "SYN-LOT" });

    private static async Task<JsonElement> Summary(HttpClient c, int record, int vaccine) =>
        (await AppFixture.Json(await c.GetAsync($"/api/immunization/patient?recordId={record}")))
            .GetProperty("summary").EnumerateArray().Single(s => s.GetProperty("vaccineId").GetInt32() == vaccine);

    [Fact]
    public async Task Only_admin_maintains_the_vaccine_list()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        Assert.Equal(HttpStatusCode.Forbidden, (await nurse.PostAsJsonAsync("/api/immunization/vaccines", new { name = "Nursevax", dosesInSeries = 1 })).StatusCode);
        var id = await NewVaccine(2);
        using var admin = await app.Admin();
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/immunization/vaccines", new { name = "Toomany", dosesInSeries = 11 })).StatusCode);
        var list = await AppFixture.Json(await nurse.GetAsync("/api/immunization/vaccines"));
        Assert.Contains(list.EnumerateArray(), v => v.GetProperty("id").GetInt32() == id);
    }

    [Fact]
    public async Task Doses_build_a_summary_and_duplicates_are_refused()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var vax = await NewVaccine(3);
        var rec = await RecordOf(nurse, "Immsummary");
        Assert.Equal(HttpStatusCode.OK, (await Give(nurse, rec, vax, 1, Day(-10), Day(18))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Give(nurse, rec, vax, 1, Day(-9))).StatusCode);

        var s = await Summary(nurse, rec, vax);
        Assert.Equal(new[] { 1 }, s.GetProperty("dosesGiven").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal(2, s.GetProperty("suggestedDose").GetInt32());
        Assert.Equal(Day(18), s.GetProperty("nextDue").GetString());
        Assert.False(s.GetProperty("complete").GetBoolean());
    }

    [Fact]
    public async Task The_same_dose_recorded_twice_at_once_is_saved_once()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var (doctor, _, _) = await app.NewStaff("Doctor", "Room 2");
        var vax = await NewVaccine(2);
        var rec = await RecordOf(nurse, "Immrace");
        var results = await Task.WhenAll(Give(nurse, rec, vax, 1, app.Today), Give(doctor, rec, vax, 1, app.Today));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Invalid_doses_are_refused()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var vax = await NewVaccine(2);
        var rec = await RecordOf(nurse, "Imminvalid");
        Assert.Equal(HttpStatusCode.BadRequest, (await Give(nurse, rec, vax, 3, app.Today)).StatusCode);            // series has 2
        Assert.Equal(HttpStatusCode.BadRequest, (await Give(nurse, rec, vax, 1, Day(1))).StatusCode);               // future
        Assert.Equal(HttpStatusCode.BadRequest, (await Give(nurse, rec, vax, 1, "1989-12-31")).StatusCode);         // before birthday
        Assert.Equal(HttpStatusCode.BadRequest, (await Give(nurse, rec, vax, 2, app.Today, Day(30))).StatusCode);   // last dose has no next
        Assert.Equal(HttpStatusCode.BadRequest, (await Give(nurse, rec, vax, 1, app.Today, Day(-1))).StatusCode);   // next before given
    }

    [Fact]
    public async Task Follow_up_lists_overdue_doses_until_the_next_one_is_given()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var vax = await NewVaccine(2);
        var rec = await RecordOf(nurse, "Immoverdue");
        await Give(nurse, rec, vax, 1, Day(-40), Day(-5));

        var due = await AppFixture.Json(await nurse.GetAsync("/api/immunization/due?overdueOnly=true&q=Immoverdue"));
        var item = due.GetProperty("items").EnumerateArray().Single();
        Assert.True(item.GetProperty("overdue").GetBoolean());
        Assert.Equal(5, item.GetProperty("daysOverdue").GetInt32());
        Assert.Equal(2, item.GetProperty("doseDue").GetInt32());

        Assert.Equal(HttpStatusCode.OK, (await Give(nurse, rec, vax, 2, app.Today)).StatusCode);
        var after = await AppFixture.Json(await nurse.GetAsync("/api/immunization/due?q=Immoverdue"));
        Assert.Empty(after.GetProperty("items").EnumerateArray());
        Assert.True((await Summary(nurse, rec, vax)).GetProperty("complete").GetBoolean());
    }

    [Fact]
    public async Task Only_admin_voids_a_dose_and_it_can_then_be_recorded_again()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        using var admin = await app.Admin();
        var vax = await NewVaccine(2);
        var rec = await RecordOf(nurse, "Immvoid");
        var doseId = (await AppFixture.Json(await Give(nurse, rec, vax, 1, app.Today))).GetProperty("id").GetInt32();

        Assert.Equal(HttpStatusCode.Forbidden, (await nurse.PostAsJsonAsync($"/api/immunization/doses/{doseId}/void", new { reason = "Mistake" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/immunization/doses/{doseId}/void", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/immunization/doses/{doseId}/void", new { reason = "Entered for the wrong child" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Give(nurse, rec, vax, 1, app.Today)).StatusCode);

        var view = await AppFixture.Json(await nurse.GetAsync($"/api/immunization/patient?recordId={rec}"));
        Assert.Equal(2, view.GetProperty("doses").EnumerateArray().Count(d => d.GetProperty("vaccineId").GetInt32() == vax));
        Assert.Single(view.GetProperty("doses").EnumerateArray(), d => d.GetProperty("isVoided").GetBoolean());
    }

    [Fact]
    public async Task Corrections_keep_history_and_stale_saves_are_refused()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var vax = await NewVaccine(3);
        var rec = await RecordOf(nurse, "Immaudit");
        var dose = await AppFixture.Json(await Give(nurse, rec, vax, 1, app.Today));
        var id = dose.GetProperty("id").GetInt32();
        var loaded = dose.GetProperty("updatedAt").GetDateTime();

        await Task.Delay(1100);
        var body = new { recordId = rec, vaccineId = vax, doseNumber = 1, dateGiven = app.Today, lotNo = "SYN-FIXED", expectedUpdatedAt = loaded };
        Assert.Equal(HttpStatusCode.OK, (await nurse.PutAsJsonAsync($"/api/immunization/doses/{id}", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await nurse.PutAsJsonAsync($"/api/immunization/doses/{id}", body)).StatusCode);
        var history = await AppFixture.Json(await nurse.GetAsync($"/api/immunization/history?entity=immunization_dose&id={id}"));
        Assert.Contains("SYN-LOT", history.EnumerateArray().Single().GetProperty("before").GetString());
    }

    [Fact]
    public async Task A_series_cannot_shrink_below_doses_already_given()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        using var admin = await app.Admin();
        var vax = await NewVaccine(3);
        var rec = await RecordOf(nurse, "Immshrink");
        await Give(nurse, rec, vax, 3, app.Today);
        var res = await admin.PutAsJsonAsync($"/api/immunization/vaccines/{vax}", new { name = $"Shrunk {vax}", dosesInSeries = 2 });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Growth_measurements_are_validated_and_listed()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var rec = await RecordOf(nurse, "Immgrowth");
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync("/api/immunization/growth", new { recordId = rec, measuredOn = app.Today })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync("/api/immunization/growth", new { recordId = rec, measuredOn = app.Today, weightKg = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await nurse.PostAsJsonAsync("/api/immunization/growth", new { recordId = rec, measuredOn = app.Today, weightKg = 9.4, heightCm = 74.5 })).StatusCode);
        var view = await AppFixture.Json(await nurse.GetAsync($"/api/immunization/patient?recordId={rec}"));
        Assert.Equal(9.4m, view.GetProperty("growth").EnumerateArray().Single().GetProperty("weightKg").GetDecimal());
    }

    [Fact]
    public async Task Receptionist_and_public_have_no_access()
    {
        var (recep, _, _) = await app.NewStaff("Receptionist");
        Assert.Equal(HttpStatusCode.Forbidden, (await recep.GetAsync("/api/immunization/due")).StatusCode);
        using var anon = app.Anonymous();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/immunization/vaccines")).StatusCode);
    }
}
