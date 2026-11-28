using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using QuickMend1.Data;
using QuickMend1.Models;

namespace QuickMend1.Controllers
{
    // Medicine inventory and dispensing.
    //   View stock, dispense to a patient ...... Admin, Nurse, Doctor
    //   Add/edit medicines, receive stock ...... Admin, Nurse
    //   Adjust, dispose, reverse an entry ...... Admin only (reason required)
    // Stock only changes through ledger entries (inventory_transactions);
    // nothing is overwritten or deleted. Batches are locked (FOR UPDATE)
    // while stock moves, so two people cannot dispense the same tablets.
    [ApiController]
    [Route("api/inventory")]
    [Authorize(Roles = "Admin,Nurse,Doctor")]
    public class InventoryApiController : ControllerBase
    {
        private readonly ApplicationDbContext _db;
        private readonly IConfiguration _config;

        public InventoryApiController(ApplicationDbContext db, IConfiguration config)
        {
            _db = db;
            _config = config;
        }

        public const string Receive = "RECEIVE", Dispense = "DISPENSE", Adjust = "ADJUST", Dispose = "DISPOSE", Reversal = "REVERSAL";
        private const int MaxQuantity = 1_000_000;

        // A batch is "near expiry" this many days ahead (Inventory:NearExpiryDays, default 90).
        private int NearExpiryDays =>
            int.TryParse(_config["Inventory:NearExpiryDays"], out var d) && d is >= 1 and <= 730 ? d : 90;

        private string? CurrentUser =>
            User.Identity?.Name is { } name ? (name.Length > 50 ? name[..50] : name) : null;

        private static string? Clean(string? v, int max) =>
            string.IsNullOrWhiteSpace(v) ? null : (v.Trim().Length > max ? null : v.Trim());

        private static bool TooLong(string? v, int max) => v != null && v.Trim().Length > max;

        private static bool TryDay(string? v, out DateTime d) =>
            DateTime.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d);

        private static bool ValidRequestId(string? id) => id == null || Guid.TryParse(id, out _);

        // ---------------------------------------------------------------
        // Medicines and stock levels
        // ---------------------------------------------------------------

        // GET /api/inventory/medicines?q=para&includeInactive=false
        [HttpGet("medicines")]
        public async Task<IActionResult> List([FromQuery] string? q, [FromQuery] bool includeInactive = false)
        {
            var today = DateTime.Today;
            var soon = today.AddDays(NearExpiryDays);
            var meds = _db.Medicines.AsNoTracking();
            if (!includeInactive) meds = meds.Where(m => m.IsActive);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var term = q.Trim();
                meds = meds.Where(m => m.Name.Contains(term) || (m.Brand != null && m.Brand.Contains(term)));
            }
            var list = await meds.OrderBy(m => m.Name).ThenBy(m => m.Strength).Take(500).ToListAsync();
            var ids = list.Select(m => m.Id).ToList();
            var batches = await _db.MedicineBatches.AsNoTracking()
                .Where(b => ids.Contains(b.MedicineId) && b.QuantityOnHand > 0)
                .ToListAsync();

            var rows = list.Select(m =>
            {
                var mine = batches.Where(b => b.MedicineId == m.Id).ToList();
                var usable = mine.Where(b => b.ExpiryDate >= today).ToList();
                var onHand = usable.Sum(b => b.QuantityOnHand);
                var expiredOnHand = mine.Where(b => b.ExpiryDate < today).Sum(b => b.QuantityOnHand);
                DateTime? nearest = usable.Count > 0 ? usable.Min(b => b.ExpiryDate) : null;
                return new
                {
                    m.Id, m.Name, m.Brand, m.Form, m.Strength, m.Unit, m.ReorderLevel, m.IsActive,
                    onHand,
                    expiredOnHand,
                    nearestExpiry = nearest?.ToString("yyyy-MM-dd"),
                    nearExpiryQty = usable.Where(b => b.ExpiryDate <= soon).Sum(b => b.QuantityOnHand),
                    status = !m.IsActive ? "inactive" : onHand == 0 ? "out" : onHand <= m.ReorderLevel ? "low" : "ok"
                };
            }).ToList();

            return Ok(new
            {
                nearExpiryDays = NearExpiryDays,
                summary = new
                {
                    medicines = rows.Count(r => r.IsActive),
                    outOfStock = rows.Count(r => r.IsActive && r.status == "out"),
                    lowStock = rows.Count(r => r.IsActive && r.status == "low"),
                    nearExpiry = rows.Count(r => r.IsActive && r.nearExpiryQty > 0),
                    expired = rows.Count(r => r.expiredOnHand > 0)
                },
                medicines = rows
            });
        }

        public class MedicineRequest
        {
            public string? Name { get; set; }
            public string? Brand { get; set; }
            public string? Form { get; set; }
            public string? Strength { get; set; }
            public string? Unit { get; set; }
            public int ReorderLevel { get; set; }
            public bool? IsActive { get; set; }
        }

        private static string? ValidateMedicine(MedicineRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Name) || TooLong(req.Name, 100)) return "Enter the medicine name (up to 100 characters).";
            if (string.IsNullOrWhiteSpace(req.Form) || TooLong(req.Form, 30)) return "Enter the form, for example tablet or syrup (up to 30 characters).";
            if (string.IsNullOrWhiteSpace(req.Unit) || TooLong(req.Unit, 30)) return "Enter the unit you count, for example tablet or bottle (up to 30 characters).";
            if (TooLong(req.Strength, 50)) return "Strength must be 50 characters or fewer.";
            if (TooLong(req.Brand, 100)) return "Brand must be 100 characters or fewer.";
            if (req.ReorderLevel < 0 || req.ReorderLevel > MaxQuantity) return "Reorder level must be 0 or more.";
            return null;
        }

        // POST /api/inventory/medicines
        [HttpPost("medicines")]
        [Authorize(Roles = "Admin,Nurse")]
        public async Task<IActionResult> Create([FromBody] MedicineRequest req)
        {
            if (ValidateMedicine(req) is { } error) return BadRequest(new { error });
            var name = req.Name!.Trim(); var form = req.Form!.Trim(); var strength = req.Strength?.Trim() ?? "";
            if (await _db.Medicines.AnyAsync(m => m.Name == name && m.Form == form && m.Strength == strength))
                return Conflict(new { error = "That medicine (same name, form and strength) is already in the list." });
            var now = DateTime.Now;
            var med = new Medicine
            {
                Name = name, Form = form, Strength = strength, Unit = req.Unit!.Trim(),
                Brand = Clean(req.Brand, 100), ReorderLevel = req.ReorderLevel, IsActive = true,
                CreatedAt = now, CreatedBy = CurrentUser, UpdatedAt = now, UpdatedBy = CurrentUser
            };
            _db.Medicines.Add(med);
            try { await _db.SaveChangesAsync(); }
            catch (DbUpdateException) { return Conflict(new { error = "That medicine (same name, form and strength) is already in the list." }); }
            return Ok(med);
        }

        // PUT /api/inventory/medicines/5
        [HttpPut("medicines/{id:int}")]
        [Authorize(Roles = "Admin,Nurse")]
        public async Task<IActionResult> Update(int id, [FromBody] MedicineRequest req)
        {
            if (ValidateMedicine(req) is { } error) return BadRequest(new { error });
            var med = await _db.Medicines.FindAsync(id);
            if (med == null) return NotFound(new { error = "Medicine not found." });
            var name = req.Name!.Trim(); var form = req.Form!.Trim(); var strength = req.Strength?.Trim() ?? "";
            if (await _db.Medicines.AnyAsync(m => m.Id != id && m.Name == name && m.Form == form && m.Strength == strength))
                return Conflict(new { error = "Another medicine already has that name, form and strength." });
            med.Name = name; med.Form = form; med.Strength = strength; med.Unit = req.Unit!.Trim();
            med.Brand = Clean(req.Brand, 100); med.ReorderLevel = req.ReorderLevel;
            if (req.IsActive.HasValue) med.IsActive = req.IsActive.Value;
            med.UpdatedAt = DateTime.Now; med.UpdatedBy = CurrentUser;
            try { await _db.SaveChangesAsync(); }
            catch (DbUpdateException) { return Conflict(new { error = "Another medicine already has that name, form and strength." }); }
            return Ok(med);
        }

        // GET /api/inventory/medicines/5 : batches and the latest ledger entries.
        [HttpGet("medicines/{id:int}")]
        public async Task<IActionResult> Detail(int id)
        {
            var med = await _db.Medicines.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id);
            if (med == null) return NotFound(new { error = "Medicine not found." });
            var today = DateTime.Today;
            var batches = await _db.MedicineBatches.AsNoTracking().Where(b => b.MedicineId == id)
                .OrderBy(b => b.QuantityOnHand == 0).ThenBy(b => b.ExpiryDate).ThenBy(b => b.Id).ToListAsync();
            var entries = await LedgerQuery().Where(t => t.MedicineId == id)
                .OrderByDescending(t => t.At).ThenByDescending(t => t.Id).Take(100).ToListAsync();
            return Ok(new
            {
                medicine = med,
                batches = batches.Select(b => new
                {
                    b.Id, b.LotNo, expiryDate = b.ExpiryDate.ToString("yyyy-MM-dd"), b.Source,
                    receivedDate = b.ReceivedDate.ToString("yyyy-MM-dd"), b.QuantityOnHand,
                    expired = b.ExpiryDate < today,
                    nearExpiry = b.ExpiryDate >= today && b.ExpiryDate <= today.AddDays(NearExpiryDays)
                }),
                transactions = await WithPatients(entries)
            });
        }

        // ---------------------------------------------------------------
        // Stock movements
        // ---------------------------------------------------------------

        public class ReceiveRequest
        {
            public string? LotNo { get; set; }
            public string? ExpiryDate { get; set; }     // yyyy-MM-dd
            public string? ReceivedDate { get; set; }   // yyyy-MM-dd, default today
            public string? Source { get; set; }
            public int Quantity { get; set; }
            public string? Note { get; set; }
            public string? RequestId { get; set; }
        }

        // POST /api/inventory/medicines/5/receive : a delivery arrives.
        [HttpPost("medicines/{id:int}/receive")]
        [Authorize(Roles = "Admin,Nurse")]
        public async Task<IActionResult> ReceiveStock(int id, [FromBody] ReceiveRequest req)
        {
            var today = DateTime.Today;
            if (string.IsNullOrWhiteSpace(req.LotNo) || TooLong(req.LotNo, 50)) return BadRequest(new { error = "Enter the lot/batch number (up to 50 characters)." });
            if (!TryDay(req.ExpiryDate, out var expiry)) return BadRequest(new { error = "Enter the expiry date." });
            if (expiry < today) return BadRequest(new { error = "This lot is already expired. Do not receive expired stock into the inventory." });
            var received = today;
            if (!string.IsNullOrEmpty(req.ReceivedDate) && !TryDay(req.ReceivedDate, out received))
                return BadRequest(new { error = "Received date must use the yyyy-MM-dd format." });
            if (received > today) return BadRequest(new { error = "The received date cannot be in the future." });
            if (req.Quantity < 1 || req.Quantity > MaxQuantity) return BadRequest(new { error = "Quantity must be at least 1." });
            if (TooLong(req.Source, 100) || TooLong(req.Note, 255)) return BadRequest(new { error = "Source or note is too long." });
            if (!ValidRequestId(req.RequestId)) return BadRequest(new { error = "Invalid request id." });

            await using var tx = await _db.Database.BeginTransactionAsync();
            var med = await LockMedicineAsync(id);
            if (await AlreadyDone(req.RequestId) is { } done) return done;
            if (med == null) return NotFound(new { error = "Medicine not found." });
            if (!med.IsActive) return BadRequest(new { error = "This medicine is turned off. Turn it back on before receiving stock." });

            var lot = req.LotNo.Trim();
            var batch = (await LockBatchesAsync(id)).FirstOrDefault(b => b.LotNo == lot && b.ExpiryDate == expiry);
            if (batch == null)
            {
                batch = new MedicineBatch
                {
                    MedicineId = id, LotNo = lot, ExpiryDate = expiry, Source = Clean(req.Source, 100),
                    ReceivedDate = received, QuantityOnHand = 0, CreatedAt = DateTime.Now
                };
                _db.MedicineBatches.Add(batch);
                await _db.SaveChangesAsync();
            }
            var entry = AddEntry(batch, Receive, req.Quantity, reason: Clean(req.Source, 100) is { } s ? $"Received from {s}" : "Received",
                note: Clean(req.Note, 255), requestId: req.RequestId);
            if (!await SaveOnceAsync()) return Conflict(new { error = DuplicateMessage });
            await tx.CommitAsync();
            return Ok(new { batchId = batch.Id, batch.QuantityOnHand, entryId = entry.Id });
        }

        public class DispenseRequest
        {
            public int Quantity { get; set; }
            public int PatientRecordId { get; set; }
            public string? Note { get; set; }           // instructions as written by staff
            public string? RequestId { get; set; }
        }

        // POST /api/inventory/medicines/5/dispense : given to a patient.
        // Takes the earliest-expiring usable lot first (FEFO), across lots if
        // needed. Expired lots are never dispensed.
        [HttpPost("medicines/{id:int}/dispense")]
        public async Task<IActionResult> DispenseStock(int id, [FromBody] DispenseRequest req)
        {
            if (req.Quantity < 1 || req.Quantity > MaxQuantity) return BadRequest(new { error = "Quantity must be at least 1." });
            if (TooLong(req.Note, 255)) return BadRequest(new { error = "Instructions must be 255 characters or fewer." });
            if (!ValidRequestId(req.RequestId)) return BadRequest(new { error = "Invalid request id." });
            if (!await _db.PatientRecords.AnyAsync(r => r.Id == req.PatientRecordId))
                return BadRequest(new { error = "Choose the patient who receives the medicine." });

            await using var tx = await _db.Database.BeginTransactionAsync();
            var med = await LockMedicineAsync(id);
            if (await AlreadyDone(req.RequestId) is { } done) return done;
            if (med == null) return NotFound(new { error = "Medicine not found." });
            if (!med.IsActive) return BadRequest(new { error = "This medicine is turned off." });

            var today = DateTime.Today;
            var usable = (await LockBatchesAsync(id))
                .Where(b => b.QuantityOnHand > 0 && b.ExpiryDate >= today)
                .OrderBy(b => b.ExpiryDate).ThenBy(b => b.Id).ToList();
            var available = usable.Sum(b => b.QuantityOnHand);
            if (available < req.Quantity)
                return Conflict(new { error = $"Only {available} {med.Unit}(s) of {med.Name} are in stock (not expired)." });

            var left = req.Quantity;
            var entries = new List<InventoryTransaction>();
            foreach (var batch in usable)
            {
                if (left == 0) break;
                var take = Math.Min(left, batch.QuantityOnHand);
                entries.Add(AddEntry(batch, Dispense, -take, reason: "Dispensed", note: Clean(req.Note, 255),
                    patientRecordId: req.PatientRecordId, requestId: entries.Count == 0 ? req.RequestId : null));
                left -= take;
            }
            if (!await SaveOnceAsync()) return Conflict(new { error = DuplicateMessage });
            await tx.CommitAsync();
            return Ok(new
            {
                dispensed = req.Quantity,
                lots = entries.Select(e => new { e.BatchId, quantity = -e.QuantityChange, e.BalanceAfter, entryId = e.Id })
            });
        }

        public class AdjustRequest
        {
            public int QuantityChange { get; set; }     // + found / count correction, - missing / damaged
            public string? Type { get; set; }           // ADJUST (default) or DISPOSE (expired/damaged, negative)
            public string? Reason { get; set; }
            public string? RequestId { get; set; }
        }

        // POST /api/inventory/batches/7/adjust : physical count correction or disposal.
        [HttpPost("batches/{id:int}/adjust")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> AdjustStock(int id, [FromBody] AdjustRequest req)
        {
            var type = string.IsNullOrWhiteSpace(req.Type) ? Adjust : req.Type.Trim().ToUpperInvariant();
            if (type != Adjust && type != Dispose) return BadRequest(new { error = "Type must be ADJUST or DISPOSE." });
            if (req.QuantityChange == 0 || Math.Abs(req.QuantityChange) > MaxQuantity) return BadRequest(new { error = "Enter how many to add or remove." });
            if (type == Dispose && req.QuantityChange > 0) return BadRequest(new { error = "Disposal removes stock, so the quantity must be negative." });
            if (string.IsNullOrWhiteSpace(req.Reason) || TooLong(req.Reason, 255)) return BadRequest(new { error = "A reason is required (up to 255 characters)." });
            if (!ValidRequestId(req.RequestId)) return BadRequest(new { error = "Invalid request id." });

            // Looked up before the transaction so the duplicate check below
            // reads data committed after the lock is taken.
            var medicineId = await _db.MedicineBatches.AsNoTracking().Where(b => b.Id == id).Select(b => (int?)b.MedicineId).FirstOrDefaultAsync();
            if (medicineId == null) return NotFound(new { error = "Batch not found." });
            await using var tx = await _db.Database.BeginTransactionAsync();
            await LockMedicineAsync(medicineId.Value);
            if (await AlreadyDone(req.RequestId) is { } done) return done;
            var batch = (await LockBatchesAsync(medicineId.Value)).First(b => b.Id == id);
            if (batch.QuantityOnHand + req.QuantityChange < 0)
                return Conflict(new { error = $"This lot only has {batch.QuantityOnHand} left, so you cannot remove {-req.QuantityChange}." });
            var entry = AddEntry(batch, type, req.QuantityChange, reason: req.Reason.Trim(), requestId: req.RequestId);
            if (!await SaveOnceAsync()) return Conflict(new { error = DuplicateMessage });
            await tx.CommitAsync();
            return Ok(new { batch.Id, batch.QuantityOnHand, entryId = entry.Id });
        }

        public class ReverseRequest
        {
            public string? Reason { get; set; }
        }

        // POST /api/inventory/transactions/12/reverse : cancels a mistaken
        // entry with an equal and opposite one. Each entry can be reversed once.
        [HttpPost("transactions/{id:long}/reverse")]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> ReverseEntry(long id, [FromBody] ReverseRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.Reason) || TooLong(req.Reason, 255)) return BadRequest(new { error = "A reason is required (up to 255 characters)." });
            await using var tx = await _db.Database.BeginTransactionAsync();
            var original = await _db.InventoryTransactions.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id);
            if (original == null) return NotFound(new { error = "Entry not found." });
            if (original.Type == Reversal) return BadRequest(new { error = "A reversal cannot itself be reversed. Record an adjustment instead." });
            if (await _db.InventoryTransactions.AnyAsync(t => t.ReversesId == id))
                return Conflict(new { error = "This entry was already reversed." });
            await LockMedicineAsync(original.MedicineId);
            if (await _db.InventoryTransactions.AnyAsync(t => t.ReversesId == id))
                return Conflict(new { error = "This entry was already reversed." });
            var batch = (await LockBatchesAsync(original.MedicineId)).First(b => b.Id == original.BatchId);
            if (batch.QuantityOnHand - original.QuantityChange < 0)
                return Conflict(new { error = $"Cannot reverse: this lot only has {batch.QuantityOnHand} left (some was already dispensed)." });
            var entry = AddEntry(batch, Reversal, -original.QuantityChange, reason: req.Reason.Trim(),
                patientRecordId: original.PatientRecordId, reversesId: original.Id);
            try { await _db.SaveChangesAsync(); }
            catch (DbUpdateException) { return Conflict(new { error = "This entry was already reversed." }); }
            await tx.CommitAsync();
            return Ok(new { entryId = entry.Id, batch.QuantityOnHand });
        }

        // ---------------------------------------------------------------
        // Reports
        // ---------------------------------------------------------------

        // GET /api/inventory/transactions?from=2026-11-01&to=2026-11-30&medicineId=5&type=DISPENSE&page=1
        [HttpGet("transactions")]
        public async Task<IActionResult> Ledger([FromQuery] string? from, [FromQuery] string? to, [FromQuery] int? medicineId,
            [FromQuery] string? type, [FromQuery] int page = 1)
        {
            var start = DateTime.Today.AddDays(-29); var end = DateTime.Today;
            if (!string.IsNullOrEmpty(from) && !TryDay(from, out start)) return BadRequest(new { error = "Dates must use the yyyy-MM-dd format." });
            if (!string.IsNullOrEmpty(to) && !TryDay(to, out end)) return BadRequest(new { error = "Dates must use the yyyy-MM-dd format." });
            if (end < start) return BadRequest(new { error = "The end date is before the start date." });
            if ((end - start).TotalDays > 366) return BadRequest(new { error = "Choose a range of at most one year." });
            page = Math.Max(1, page);
            const int pageSize = 50;
            var q = LedgerQuery().Where(t => t.At >= start && t.At < end.AddDays(1));
            if (medicineId is int mid) q = q.Where(t => t.MedicineId == mid);
            if (!string.IsNullOrWhiteSpace(type)) { var ty = type.Trim().ToUpperInvariant(); q = q.Where(t => t.Type == ty); }
            var total = await q.CountAsync();
            var rows = await q.OrderByDescending(t => t.At).ThenByDescending(t => t.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
            return Ok(new { from = start.ToString("yyyy-MM-dd"), to = end.ToString("yyyy-MM-dd"), page, pageSize, total, entries = await WithPatients(rows) });
        }

        // GET /api/inventory/dispensed?patientRecordId=12 : what one patient visit received.
        [HttpGet("dispensed")]
        public async Task<IActionResult> DispensedTo([FromQuery] int patientRecordId)
        {
            var rows = await LedgerQuery()
                .Where(t => t.PatientRecordId == patientRecordId && (t.Type == Dispense || t.Type == Reversal))
                .OrderBy(t => t.At).ThenBy(t => t.Id).ToListAsync();
            return Ok(await WithPatients(rows));
        }

        // ---------------------------------------------------------------
        // Helpers
        // ---------------------------------------------------------------

        private sealed class LedgerRow
        {
            public long Id { get; init; }
            public int MedicineId { get; init; }
            public string MedicineName { get; init; } = "";
            public string Strength { get; init; } = "";
            public string Form { get; init; } = "";
            public string Unit { get; init; } = "";
            public int BatchId { get; init; }
            public string LotNo { get; init; } = "";
            public DateTime ExpiryDate { get; init; }
            public string Type { get; init; } = "";
            public int QuantityChange { get; init; }
            public int BalanceAfter { get; init; }
            public string? Reason { get; init; }
            public string? Note { get; init; }
            public int? PatientRecordId { get; init; }
            public long? ReversesId { get; init; }
            public DateTime At { get; init; }
            public string? By { get; init; }
        }

        private IQueryable<LedgerRow> LedgerQuery() =>
            from t in _db.InventoryTransactions.AsNoTracking()
            join m in _db.Medicines.AsNoTracking() on t.MedicineId equals m.Id
            join b in _db.MedicineBatches.AsNoTracking() on t.BatchId equals b.Id
            select new LedgerRow
            {
                Id = t.Id, MedicineId = t.MedicineId, MedicineName = m.Name, Strength = m.Strength, Form = m.Form, Unit = m.Unit,
                BatchId = t.BatchId, LotNo = b.LotNo, ExpiryDate = b.ExpiryDate, Type = t.Type, QuantityChange = t.QuantityChange,
                BalanceAfter = t.BalanceAfter, Reason = t.Reason, Note = t.Note, PatientRecordId = t.PatientRecordId,
                ReversesId = t.ReversesId, At = t.At, By = t.By
            };

        // Adds the patient (name and ticket) to dispensing entries, for staff.
        private async Task<List<object>> WithPatients(List<LedgerRow> rows)
        {
            var ids = rows.Where(r => r.PatientRecordId != null).Select(r => r.PatientRecordId!.Value).Distinct().ToList();
            var entryIds = rows.Select(r => r.Id).ToList();
            var reversed = (await _db.InventoryTransactions.AsNoTracking()
                .Where(t => t.ReversesId != null && entryIds.Contains(t.ReversesId.Value))
                .Select(t => t.ReversesId!.Value).ToListAsync()).ToHashSet();
            var patients = await _db.PatientRecords.IgnoreQueryFilters().AsNoTracking().Where(p => ids.Contains(p.Id))
                .Select(p => new { p.Id, p.LastName, p.FirstName, p.QueueNum, p.ServiceDate }).ToListAsync();
            return rows.Select(r =>
            {
                var p = patients.FirstOrDefault(x => x.Id == r.PatientRecordId);
                return (object)new
                {
                    r.Id, r.MedicineId, medicine = r.MedicineName, r.Strength, r.Form, r.Unit,
                    r.BatchId, r.LotNo, expiryDate = r.ExpiryDate.ToString("yyyy-MM-dd"),
                    r.Type, r.QuantityChange, r.BalanceAfter, r.Reason, r.Note, r.ReversesId, reversed = reversed.Contains(r.Id), r.At, r.By,
                    r.PatientRecordId,
                    patient = p == null ? null : $"{p.LastName}, {p.FirstName}",
                    patientTicket = p?.QueueNum,
                    patientVisit = p?.ServiceDate.ToString("yyyy-MM-dd")
                };
            }).ToList();
        }

        private const string DuplicateMessage = "This was already recorded (the form was sent twice).";

        // Saves; false when the same request id was saved by a parallel
        // submit a moment earlier (unique index), so nothing is applied twice.
        private async Task<bool> SaveOnceAsync()
        {
            try { await _db.SaveChangesAsync(); return true; }
            catch (DbUpdateException ex) when (ex.InnerException?.Message.Contains("ux_inventory_tx_request") == true)
            { return false; }
        }

        // Every stock change for one medicine takes this row lock first, so
        // changes to the same medicine run one at a time (no deadlocks, no
        // double use of the same stock). Duplicate checks run after it.
        private async Task<Medicine?> LockMedicineAsync(int medicineId) =>
            (await _db.Medicines.FromSqlInterpolated($"SELECT * FROM medicines WHERE id = {medicineId} FOR UPDATE").ToListAsync()).FirstOrDefault();

        // All batches of a medicine, locked until the transaction ends.
        private Task<List<MedicineBatch>> LockBatchesAsync(int medicineId) =>
            _db.MedicineBatches.FromSqlInterpolated($"SELECT * FROM medicine_batches WHERE medicine_id = {medicineId} FOR UPDATE").ToListAsync();

        // The same form sent twice (double click, retry after a timeout) is
        // answered with the first result instead of moving stock again.
        private async Task<IActionResult?> AlreadyDone(string? requestId)
        {
            if (requestId == null) return null;
            var first = await _db.InventoryTransactions.AsNoTracking().FirstOrDefaultAsync(t => t.RequestId == requestId);
            return first == null ? null : Ok(new { duplicate = true, entryId = first.Id });
        }

        private InventoryTransaction AddEntry(MedicineBatch batch, string type, int change, string? reason = null, string? note = null,
            int? patientRecordId = null, long? reversesId = null, string? requestId = null)
        {
            batch.QuantityOnHand += change;
            var entry = new InventoryTransaction
            {
                MedicineId = batch.MedicineId, BatchId = batch.Id, Type = type, QuantityChange = change,
                BalanceAfter = batch.QuantityOnHand, Reason = reason, Note = note, PatientRecordId = patientRecordId,
                ReversesId = reversesId, RequestId = requestId, At = DateTime.Now, By = CurrentUser
            };
            _db.InventoryTransactions.Add(entry);
            return entry;
        }
    }
}
