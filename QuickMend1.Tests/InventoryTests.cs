using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace QuickMend1.Tests;

// Medicine inventory: ledger-based stock, FEFO dispensing, permissions,
// double-submit protection and reversals. Synthetic medicines only.
[Collection("app")]
public class InventoryTests(AppFixture app)
{
    private static int _n;
    private static string Day(int offset) => DateTime.Today.AddDays(offset).ToString("yyyy-MM-dd");

    private async Task<int> NewMedicine(HttpClient client, int reorderLevel = 10)
    {
        var res = await client.PostAsJsonAsync("/api/inventory/medicines", new
        {
            name = $"Testamol {Interlocked.Increment(ref _n)}", form = "tablet", strength = "500 mg", unit = "tablet", reorderLevel
        });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await AppFixture.Json(res)).GetProperty("id").GetInt32();
    }

    private static Task<HttpResponseMessage> ReceiveStock(HttpClient c, int med, string lot, string expiry, int qty, string? requestId = null) =>
        c.PostAsJsonAsync($"/api/inventory/medicines/{med}/receive", new { lotNo = lot, expiryDate = expiry, source = "Test supply", quantity = qty, requestId });

    private async Task<JsonElement> Stock(HttpClient c, int med) =>
        (await AppFixture.Json(await c.GetAsync("/api/inventory/medicines?includeInactive=true")))
            .GetProperty("medicines").EnumerateArray().Single(m => m.GetProperty("id").GetInt32() == med);

    private async Task<int> PatientRecordId(HttpClient c, string firstName)
    {
        await app.WalkIn(firstName);
        var records = await AppFixture.Json(await c.GetAsync($"/api/records?date={app.Today}"));
        return records.EnumerateArray().First(r => r.GetProperty("firstName").GetString() == firstName).GetProperty("id").GetInt32();
    }

    [Fact]
    public async Task Dispensing_takes_the_earliest_expiring_lot_first_and_never_expired_stock()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var med = await NewMedicine(nurse);
        Assert.Equal(HttpStatusCode.OK, (await ReceiveStock(nurse, med, "LATE", Day(300), 50)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ReceiveStock(nurse, med, "EARLY", Day(40), 5)).StatusCode);
        var patient = await PatientRecordId(nurse, "Fefo");

        var res = await nurse.PostAsJsonAsync($"/api/inventory/medicines/{med}/dispense", new { quantity = 8, patientRecordId = patient, note = "1 tab 3x a day" });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var lots = (await AppFixture.Json(res)).GetProperty("lots").EnumerateArray().Select(l => l.GetProperty("quantity").GetInt32()).ToList();
        Assert.Equal(new[] { 5, 3 }, lots);           // all 5 of the early lot, then 3 of the late lot

        var stock = await Stock(nurse, med);
        Assert.Equal(47, stock.GetProperty("onHand").GetInt32());
        Assert.Equal(Day(300), stock.GetProperty("nearestExpiry").GetString());

        var given = await AppFixture.Json(await nurse.GetAsync($"/api/inventory/dispensed?patientRecordId={patient}"));
        Assert.Equal(-8, given.EnumerateArray().Sum(e => e.GetProperty("quantityChange").GetInt32()));
    }

    [Fact]
    public async Task Cannot_dispense_more_than_is_in_stock_or_without_a_patient()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var med = await NewMedicine(nurse);
        await ReceiveStock(nurse, med, "L1", Day(100), 3);
        var patient = await PatientRecordId(nurse, "Short");
        Assert.Equal(HttpStatusCode.Conflict, (await nurse.PostAsJsonAsync($"/api/inventory/medicines/{med}/dispense", new { quantity = 4, patientRecordId = patient })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync($"/api/inventory/medicines/{med}/dispense", new { quantity = 1, patientRecordId = 999999 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await nurse.PostAsJsonAsync($"/api/inventory/medicines/{med}/dispense", new { quantity = 0, patientRecordId = patient })).StatusCode);
        Assert.Equal(3, (await Stock(nurse, med)).GetProperty("onHand").GetInt32());
    }

    [Fact]
    public async Task Expired_stock_is_refused_on_receipt()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var med = await NewMedicine(nurse);
        Assert.Equal(HttpStatusCode.BadRequest, (await ReceiveStock(nurse, med, "OLD", Day(-1), 10)).StatusCode);
    }

    [Fact]
    public async Task The_same_form_sent_twice_moves_stock_once()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var med = await NewMedicine(nurse);
        var requestId = Guid.NewGuid().ToString();
        var first = ReceiveStock(nurse, med, "DUP", Day(200), 10, requestId);
        var second = ReceiveStock(nurse, med, "DUP", Day(200), 10, requestId);
        var results = await Task.WhenAll(first, second);
        foreach (var r in results)
            Assert.True(r.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict, $"{(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        Assert.Equal(10, (await Stock(nurse, med)).GetProperty("onHand").GetInt32());
    }

    [Fact]
    public async Task Parallel_dispensing_never_goes_below_zero()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var med = await NewMedicine(nurse);
        await ReceiveStock(nurse, med, "RACE", Day(200), 5);
        var patient = await PatientRecordId(nurse, "Race");
        var attempts = Enumerable.Range(0, 4).Select(_ =>
            nurse.PostAsJsonAsync($"/api/inventory/medicines/{med}/dispense", new { quantity = 2, patientRecordId = patient }));
        var results = await Task.WhenAll(attempts);
        Assert.Equal(2, results.Count(r => r.StatusCode == HttpStatusCode.OK));       // 2 + 2 = 4 of 5
        Assert.Equal(1, (await Stock(nurse, med)).GetProperty("onHand").GetInt32());
    }

    [Fact]
    public async Task Only_admin_adjusts_or_reverses_and_a_reason_is_required()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        using var admin = await app.Admin();
        var med = await NewMedicine(nurse);
        var batchId = (await AppFixture.Json(await ReceiveStock(nurse, med, "ADJ", Day(200), 20))).GetProperty("batchId").GetInt32();

        Assert.Equal(HttpStatusCode.Forbidden, (await nurse.PostAsJsonAsync($"/api/inventory/batches/{batchId}/adjust", new { quantityChange = -2, reason = "Count" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/inventory/batches/{batchId}/adjust", new { quantityChange = -2 })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/inventory/batches/{batchId}/adjust", new { quantityChange = -21, reason = "Too many" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/inventory/batches/{batchId}/adjust", new { quantityChange = 2, type = "DISPOSE", reason = "Damaged" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/inventory/batches/{batchId}/adjust", new { quantityChange = -3, type = "DISPOSE", reason = "Damaged in storage" })).StatusCode);
        Assert.Equal(17, (await Stock(nurse, med)).GetProperty("onHand").GetInt32());

        // Reverse the disposal once; a second reversal is refused.
        var detail = await AppFixture.Json(await admin.GetAsync($"/api/inventory/medicines/{med}"));
        var disposeId = detail.GetProperty("transactions").EnumerateArray().First(t => t.GetProperty("type").GetString() == "DISPOSE").GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.Forbidden, (await nurse.PostAsJsonAsync($"/api/inventory/transactions/{disposeId}/reverse", new { reason = "Mistake" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/inventory/transactions/{disposeId}/reverse", new { reason = "Entered on the wrong lot" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/inventory/transactions/{disposeId}/reverse", new { reason = "Again" })).StatusCode);
        Assert.Equal(20, (await Stock(nurse, med)).GetProperty("onHand").GetInt32());
    }

    [Fact]
    public async Task Ledger_balances_match_the_stock_on_hand()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var med = await NewMedicine(nurse);
        await ReceiveStock(nurse, med, "SUM", Day(200), 30);
        var patient = await PatientRecordId(nurse, "Ledger");
        await nurse.PostAsJsonAsync($"/api/inventory/medicines/{med}/dispense", new { quantity = 7, patientRecordId = patient });
        var detail = await AppFixture.Json(await nurse.GetAsync($"/api/inventory/medicines/{med}"));
        var ledgerSum = detail.GetProperty("transactions").EnumerateArray().Sum(t => t.GetProperty("quantityChange").GetInt32());
        var batchSum = detail.GetProperty("batches").EnumerateArray().Sum(b => b.GetProperty("quantityOnHand").GetInt32());
        Assert.Equal(23, ledgerSum);
        Assert.Equal(ledgerSum, batchSum);
    }

    [Fact]
    public async Task Low_stock_and_near_expiry_are_flagged()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var med = await NewMedicine(nurse, reorderLevel: 10);
        await ReceiveStock(nurse, med, "SOON", Day(30), 6);
        var stock = await Stock(nurse, med);
        Assert.Equal("low", stock.GetProperty("status").GetString());
        Assert.Equal(6, stock.GetProperty("nearExpiryQty").GetInt32());

        var empty = await NewMedicine(nurse);
        Assert.Equal("out", (await Stock(nurse, empty)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Doctor_can_dispense_but_not_receive_and_receptionist_has_no_access()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var (doctor, _, _) = await app.NewStaff("Doctor", "Room 2");
        var (recep, _, _) = await app.NewStaff("Receptionist");
        var med = await NewMedicine(nurse);
        await ReceiveStock(nurse, med, "DOC", Day(200), 10);
        var patient = await PatientRecordId(nurse, "Doctorgive");

        Assert.Equal(HttpStatusCode.OK, (await doctor.PostAsJsonAsync($"/api/inventory/medicines/{med}/dispense", new { quantity = 1, patientRecordId = patient })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ReceiveStock(doctor, med, "DOC2", Day(200), 10)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await recep.GetAsync("/api/inventory/medicines")).StatusCode);
        using var anon = app.Anonymous();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/inventory/medicines")).StatusCode);
    }

    [Fact]
    public async Task Duplicate_medicines_are_refused()
    {
        var (nurse, _, _) = await app.NewStaff("Nurse", "Room 2");
        var body = new { name = "Uniquemol", form = "syrup", strength = "250 mg/5 mL", unit = "bottle", reorderLevel = 2 };
        Assert.Equal(HttpStatusCode.OK, (await nurse.PostAsJsonAsync("/api/inventory/medicines", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await nurse.PostAsJsonAsync("/api/inventory/medicines", body)).StatusCode);
    }
}
