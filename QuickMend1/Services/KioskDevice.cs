using System.Security.Cryptography;
using System.Text;

namespace QuickMend1.Services
{
    // The clinic's walk-in kiosk app has no login. It proves it is the clinic's
    // kiosk by sending a secret device key with every API request, in the
    // X-QuickMend-Kiosk-Key header. The same key is configured on the server
    // as Kiosk:DeviceKey (environment variable Kiosk__DeviceKey). Without a
    // configured key (or with one shorter than 32 characters) no request is
    // treated as the kiosk.
    public static class KioskDevice
    {
        public const string HeaderName = "X-QuickMend-Kiosk-Key";
        public const int MinKeyLength = 32;

        public static bool IsKioskDevice(HttpContext context)
        {
            var configured = context.RequestServices.GetService<IConfiguration>()?["Kiosk:DeviceKey"];
            if (string.IsNullOrEmpty(configured) || configured.Length < MinKeyLength) return false;
            if (!context.Request.Headers.TryGetValue(HeaderName, out var sent) || sent.Count != 1) return false;
            var given = sent[0];
            if (string.IsNullOrEmpty(given)) return false;

            // Compare fixed-length hashes in constant time.
            var a = SHA256.HashData(Encoding.UTF8.GetBytes(configured));
            var b = SHA256.HashData(Encoding.UTF8.GetBytes(given));
            return CryptographicOperations.FixedTimeEquals(a, b);
        }
    }
}
