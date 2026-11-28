using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace QuickMend1.Tests;

// Referrals: create, validation, double submit, edit only while pending,
// feedback, close, cancel, audit, patient view and permissions.
// Synthetic patients and facilities only.
[Collection("app")]
public class ReferralTests(AppFixture app)
{
    private static string Day(int offset) => DateTime.Today.AddDays(offset).ToString("yyyy-MM-dd");

    private async Task<int> RecordOf(HttpClient c, string firstName)
    {
        await app.WalkIn(firstName);
        var records = await AppFixture.Json(await c.GetAsync($"/api/records?date={app.Today}"));
        return records.EnumerateArray().First(r => r.GetProperty("firstName").GetString() == firstName).GetProperty("id").GetInt32();
    }

    private static object Body(int rec, string? date = null, string? requestId = null, string urgency = "ROUTINE") => new
    {
        recordId = rec, referralDate = date ?? DateTime.Today.ToString("yyyy-MM-dd"), receivingFacility = "Synthetic District Hospital",
        urgency, reason = "Synthetic reason for referral", clinicalSummary = "Synthetic summary", requestId
    };

    private static async Task<JsonElement> Create(HttpClient c, int rec, string? date = null, string urgency = "ROUTINE")
    {
        var res = await c.PostAsJsonAsync("/api/referrals", Body(rec, date, null, urgency));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await AppFixture.Json(res);
    }

    [Fact]
    public async Task A_referral_goes_from_pending_to_feedback_to_closed()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var rec = await RecordOf(nurse, "Reflife");
        var r = await Create(nurse, rec, urgency: "URGENT");
        var id = r.GetProperty("id").GetInt32();
        Assert.Equal("PENDING", r.GetProperty("status").GetString());

        var fb = await nurse.PostAsJsonAsync($"/api/referrals/{id}/feedback", new
        {
            feedbackDate = app.Today, feedbackFrom = "Synthetic OPD", notes = "Synthetic outcome as reported", returnVisitDate = Day(7)
        });
        Assert.Equal(HttpStatusCode.OK, fb.StatusCode);
        Assert.Equal("FEEDBACK", (await AppFixture.Json(fb)).GetProperty("status").GetString());
        // Once feedback is in, the referral itself can no longer be edited (feedback can).
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PutAsJsonAsync($"/api/referrals/{id}", Body(rec))).StatusCode);

        var closed = await nurse.PostAsJsonAsync($"/api/referrals/{id}/close", new { note = "Patient came back" });
        Assert.Equal(HttpStatusCode.OK, closed.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await nurse.PostAsJsonAsync($"/api/referrals/{id}/close", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync($"/api/referrals/{id}/feedback", new { feedbackDate = app.Today, notes = "x" })).StatusCode);

        var history = await AppFixture.Json(await nurse.GetAsync($"/api/referrals/{id}/history"));
        Assert.Equal(new[] { "close", "feedback" }, history.EnumerateArray().Select(h => h.GetProperty("action").GetString()));
    }

    [Fact]
    public async Task Invalid_referrals_are_refused()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var rec = await RecordOf(nurse, "Refinvalid");
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync("/api/referrals", Body(rec, Day(1)))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync("/api/referrals", new { recordId = rec, referralDate = app.Today, reason = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync("/api/referrals", new { recordId = rec, referralDate = app.Today, receivingFacility = "X" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync("/api/referrals", Body(rec, urgency: "WHENEVER"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync("/api/referrals", Body(999999))).StatusCode);

        var id = (await Create(nurse, rec, Day(-3))).GetProperty("id").GetInt32();
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync($"/api/referrals/{id}/feedback", new { feedbackDate = Day(-5), notes = "Before the referral" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync($"/api/referrals/{id}/feedback", new { feedbackDate = app.Today })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync($"/api/referrals/{id}/close", new { })).StatusCode); // no feedback, no note
    }

    [Fact]
    public async Task The_same_form_sent_twice_creates_one_referral()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var rec = await RecordOf(nurse, "Refdouble");
        var rid = Guid.NewGuid().ToString();
        var results = await Task.WhenAll(nurse.PostAsJsonAsync("/api/referrals", Body(rec, null, rid)), nurse.PostAsJsonAsync("/api/referrals", Body(rec, null, rid)));
        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var ids = new List<int>();
        foreach (var r in results) ids.Add((await AppFixture.Json(r)).GetProperty("id").GetInt32());
        Assert.Single(ids.Distinct());
        var mine = await AppFixture.Json(await nurse.GetAsync($"/api/referrals/patient?recordId={rec}"));
        Assert.Single(mine.GetProperty("referrals").EnumerateArray());
    }

    [Fact]
    public async Task Pending_referrals_can_be_edited_with_stale_protection_or_cancelled()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var rec = await RecordOf(nurse, "Refedit");
        var r = await Create(nurse, rec);
        var id = r.GetProperty("id").GetInt32();
        var loaded = r.GetProperty("updatedAt").GetDateTime();

        await Task.Delay(1100);
        var edit = new { referralDate = app.Today, receivingFacility = "Synthetic Medical Center", reason = "Updated synthetic reason", urgency = "ROUTINE", expectedUpdatedAt = loaded };
        Assert.Equal(HttpStatusCode.OK, (await nurse.PutAsJsonAsync($"/api/referrals/{id}", edit)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await nurse.PutAsJsonAsync($"/api/referrals/{id}", edit)).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync($"/api/referrals/{id}/cancel", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await nurse.PostAsJsonAsync($"/api/referrals/{id}/cancel", new { reason = "Patient declined (synthetic)" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await nurse.PostAsJsonAsync($"/api/referrals/{id}/cancel", new { reason = "Again" })).StatusCode);
    }

    [Fact]
    public async Task The_list_flags_overdue_feedback_and_follows_the_patient()
    {
        var (doctor, _, _) = await app.NewStaff("Doctor", "Room 2");
        var rec = await RecordOf(doctor, "Refoverdue");
        var id = (await Create(doctor, rec, Day(-20))).GetProperty("id").GetInt32();
        var list = await AppFixture.Json(await doctor.GetAsync("/api/referrals?overdue=true&q=Refoverdue"));
        var row = list.GetProperty("rows").EnumerateArray().Single();
        Assert.Equal(id, row.GetProperty("id").GetInt32());
        Assert.True(row.GetProperty("feedbackOverdue").GetBoolean());
        Assert.True(list.GetProperty("summary").GetProperty("feedbackOverdue").GetInt32() >= 1);

        var one = await AppFixture.Json(await doctor.GetAsync($"/api/referrals/{id}"));
        Assert.Equal("Refoverdue", one.GetProperty("patient").GetProperty("firstName").GetString());
    }

    [Fact]
    public async Task Receptionist_and_public_have_no_access()
    {
        var (recep, _, _) = await app.NewStaff("Receptionist");
        Assert.Equal(HttpStatusCode.Forbidden, (await recep.GetAsync("/api/referrals")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await recep.PostAsJsonAsync("/api/referrals", Body(1))).StatusCode);
        using var anon = app.Anonymous();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/referrals/1")).StatusCode);
    }
}
