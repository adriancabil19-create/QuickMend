namespace QuickMend1.Models
{
    // Medicine inventory. Stock is never edited directly: every change is an
    // InventoryTransaction (receive, dispense, adjust, dispose, reversal),
    // and a batch's QuantityOnHand is the running balance of its
    // transactions, updated in the same database transaction.

    // One medicine as the health center stocks it (e.g. Paracetamol 500 mg tablet).
    public class Medicine
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";          // generic name
        public string? Brand { get; set; }
        public string Form { get; set; } = "";          // tablet, capsule, syrup, ...
        public string Strength { get; set; } = "";      // "500 mg", "250 mg/5 mL" ("" when not stated)
        public string Unit { get; set; } = "";          // what is counted: tablet, bottle, sachet
        public int ReorderLevel { get; set; }           // low-stock alert at or below this
        public bool IsActive { get; set; } = true;
        public DateTime CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }

    // One delivery lot of a medicine.
    public class MedicineBatch
    {
        public int Id { get; set; }
        public int MedicineId { get; set; }
        public string LotNo { get; set; } = "";
        public DateTime ExpiryDate { get; set; }
        public string? Source { get; set; }             // DOH, LGU, donation, purchase, ...
        public DateTime ReceivedDate { get; set; }
        public int QuantityOnHand { get; set; }         // balance of this batch's transactions
        public DateTime CreatedAt { get; set; }
    }

    // Append-only stock ledger. QuantityChange is signed.
    public class InventoryTransaction
    {
        public long Id { get; set; }
        public int MedicineId { get; set; }
        public int BatchId { get; set; }
        public string Type { get; set; } = "";          // RECEIVE, DISPENSE, ADJUST, DISPOSE, REVERSAL
        public int QuantityChange { get; set; }
        public int BalanceAfter { get; set; }           // batch balance after this entry
        public string? Reason { get; set; }
        public int? PatientRecordId { get; set; }       // DISPENSE: who received it
        public string? Note { get; set; }               // DISPENSE: instructions as written by staff
        public long? ReversesId { get; set; }           // REVERSAL: the entry it cancels
        public string? RequestId { get; set; }          // client id; a repeated submit is not applied twice
        public DateTime At { get; set; }
        public string? By { get; set; }
    }
}
