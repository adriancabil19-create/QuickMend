using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace QuickMend1.Tests;

// Rooms, Time in / Time out, My patients and the Admin's Time in records.
// Each test uses its own room name so tests do not affect each other.
[Collection("app")]
public class RoomTests(AppFixture app)
{
    private static string Esc(string room) => Uri.EscapeDataString(room);

    [Fact]
    public async Task Room_whose_staff_are_all_Out_gets_no_patients()
    {
        const string room = "Room Out";
        await app.WalkIn("Outtest");
        var (doctor, _, _) = await app.NewStaff("Doctor", room);
        var (recep, _, _) = await app.NewStaff("Receptionist");

        var refused = await recep.PostAsync($"/api/queue/call-next?date={app.Today}&room={Esc(room)}", null);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await doctor.PostAsJsonAsync("/api/auth/me/duty", new { onDuty = true })).StatusCode);
        var called = await recep.PostAsync($"/api/queue/call-next?date={app.Today}&room={Esc(room)}", null);
        Assert.Equal(HttpStatusCode.OK, called.StatusCode);

        // Signing out sets Out, which closes the room again.
        await doctor.PostAsync("/api/auth/logout", null);
        var afterLogout = await recep.PostAsync($"/api/queue/call-next?date={app.Today}&room={Esc(room)}", null);
        Assert.Equal(HttpStatusCode.Conflict, afterLogout.StatusCode);
    }

    [Fact]
    public async Task My_patients_shows_only_the_callers_own_room()
    {
        const string room = "Room Mine", other = "Room Other";
        await app.WalkIn("Mineone", "Fever and cough");
        var (doctor, _, _) = await app.NewStaff("Doctor", room);
        var (nurse, _, _) = await app.NewStaff("Nurse", room);
        var (stranger, _, _) = await app.NewStaff("Doctor", other);
        var (recep, _, _) = await app.NewStaff("Receptionist");
        await doctor.PostAsJsonAsync("/api/auth/me/duty", new { onDuty = true });
        Assert.Equal(HttpStatusCode.OK, (await recep.PostAsync($"/api/queue/call-next?date={app.Today}&room={Esc(room)}", null)).StatusCode);

        var mine = await AppFixture.Json(await doctor.GetAsync("/api/queue/my-patients"));
        Assert.Equal(room, mine.GetProperty("room").GetString());
        var current = mine.GetProperty("patients").EnumerateArray().Single(p => p.GetProperty("isCurrent").GetBoolean());
        Assert.Equal(JsonValueKind.Object, current.GetProperty("record").ValueKind);

        // The nurse in the same room sees the same patient; another room sees none.
        var nurseView = await AppFixture.Json(await nurse.GetAsync("/api/queue/my-patients"));
        Assert.Equal(current.GetProperty("queueNum").GetString(),
            nurseView.GetProperty("patients").EnumerateArray().Single(p => p.GetProperty("isCurrent").GetBoolean()).GetProperty("queueNum").GetString());
        var strangerView = await AppFixture.Json(await stranger.GetAsync("/api/queue/my-patients"));
        Assert.Empty(strangerView.GetProperty("patients").EnumerateArray());

        // Done: the patient moves to "seen", with a finished time.
        Assert.Equal(HttpStatusCode.OK, (await doctor.PostAsync($"/api/queue/rooms/{Esc(room)}/done", null)).StatusCode);
        var after = await AppFixture.Json(await doctor.GetAsync("/api/queue/my-patients"));
        var seen = after.GetProperty("patients").EnumerateArray().Single();
        Assert.False(seen.GetProperty("isCurrent").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, seen.GetProperty("consultDoneAt").ValueKind);

        // Nobody else may press Done for this room.
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.PostAsync($"/api/queue/rooms/{Esc(room)}/done", null)).StatusCode);
    }

    [Fact]
    public async Task My_patients_is_only_for_doctors_and_nurses()
    {
        var (recep, _, _) = await app.NewStaff("Receptionist");
        Assert.Equal(HttpStatusCode.Forbidden, (await recep.GetAsync("/api/queue/my-patients")).StatusCode);
        using var admin = await app.Admin();
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/queue/my-patients")).StatusCode);
        using var anon = app.Anonymous();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/queue/my-patients")).StatusCode);
    }

    [Fact]
    public async Task Time_in_records_include_automatic_outs()
    {
        var (doctor, username, id) = await app.NewStaff("Doctor", "Room Duty A");
        using var admin = await app.Admin();
        await doctor.PostAsJsonAsync("/api/auth/me/duty", new { onDuty = true });
        await doctor.PostAsJsonAsync("/api/auth/me/duty", new { onDuty = false });
        await doctor.PostAsJsonAsync("/api/auth/me/duty", new { onDuty = true });
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/auth/users/{id}/room", new { room = "Room Duty B" })).StatusCode);
        await doctor.PostAsync("/api/auth/logout", null);

        var log = await AppFixture.Json(await admin.GetAsync($"/api/auth/duty-log?from={app.Today}&to={app.Today}&userId={id}"));
        var sessions = log.GetProperty("sessions").EnumerateArray()
            .OrderBy(s => s.GetProperty("timeIn").GetDateTime()).ToList();
        Assert.Equal(new[] { "Time out", "Room changed", "Signed out" }, sessions.Select(s => s.GetProperty("outReason").GetString()));
        Assert.Equal(new[] { "Room Duty A", "Room Duty A", "Room Duty B" }, sessions.Select(s => s.GetProperty("room").GetString()));
        Assert.All(sessions, s => Assert.Equal(username, s.GetProperty("username").GetString()));
    }

    [Fact]
    public async Task Time_in_records_reject_bad_ranges()
    {
        using var admin = await app.Admin();
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/auth/duty-log?from=2026-01-01&to=2026-12-31")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/auth/duty-log?from=29-11-2026")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/auth/duty-log?from=2026-11-10&to=2026-11-01")).StatusCode);
    }

    [Fact]
    public async Task Doctor_and_nurse_accounts_need_a_room()
    {
        using var admin = await app.Admin();
        var res = await admin.PostAsJsonAsync("/api/auth/users", new { username = "noroomdoc", password = "Doctor-Password-1", role = "Doctor" });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var bad = await admin.PostAsJsonAsync("/api/auth/users", new { username = "badroomdoc", password = "Doctor-Password-1", role = "Doctor", assignedRoom = "<b>x</b>" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }
}
