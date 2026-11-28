using Microsoft.EntityFrameworkCore;
using QuickMend1.Controllers;
using QuickMend1.Data;
using QuickMend1.Models;

namespace QuickMend1.Services
{
    // Records are stored one per visit. The health-program modules find a
    // patient's other visits with the same rule as patient search: last
    // name + first name + birthday (or mobile number when there is no
    // birthday). The same name with a different birthday is another person.
    public static class PatientIdentity
    {
        public static async Task<List<PatientRecord>> SamePatientRecordsAsync(ApplicationDbContext db, PatientRecord record)
        {
            var key = RecordsApiController.PatientKey(record);
            var last = (record.LastName ?? "").Trim();
            var first = (record.FirstName ?? "").Trim();
            if (last == "" || first == "") return new List<PatientRecord> { record };
            var candidates = await db.PatientRecords.AsNoTracking()
                .Where(r => r.LastName != null && r.FirstName != null && r.LastName.Contains(last) && r.FirstName.Contains(first))
                .Take(1000).ToListAsync();
            var same = candidates.Where(r => RecordsApiController.PatientKey(r) == key).ToList();
            if (!same.Any(r => r.Id == record.Id)) same.Add(record);
            return same;
        }

        // Serializes changes for one patient: locks the patient's lowest
        // record id until the transaction ends. Call inside a transaction,
        // before reading what the change depends on.
        public static Task LockPatientAsync(ApplicationDbContext db, IEnumerable<PatientRecord> sameRecords)
        {
            var lockId = sameRecords.Min(r => r.Id);
            return db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM patient_records WHERE id = {lockId} FOR UPDATE");
        }
    }
}
