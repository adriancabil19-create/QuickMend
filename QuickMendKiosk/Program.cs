using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QuickMendKiosk;

// Settings read from kiosk.json next to the .exe.
//   Url          QuickMend site the kiosk opens (walk-in registration).
//   PrinterName  Windows printer that receives the tickets.
//   PaperWidthMm Printable width of the ticket roll (58 mm roll = 48 mm).
//   Fullscreen   true at the clinic (borderless, close needs confirmation);
//                false for testing (normal window that can be moved/closed).
//   DeviceKey    The kiosk device key (same value as Kiosk__DeviceKey on the
//                server). The app has no login: it sends this key with its
//                API requests so the server accepts walk-in registrations from
//                it. Paste it in plain text once; on first start the app
//                encrypts it for this Windows user (DPAPI) and saves it back as
//                "dpapi:...".
public sealed record KioskConfig(string Url, string PrinterName, double PaperWidthMm, bool Fullscreen = true,
    string? DeviceKey = null)
{
    private const string ProtectedPrefix = "dpapi:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("QuickMendKiosk");

    public static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "kiosk.json");

    public static KioskConfig Load()
    {
        var path = ConfigPath;
        var cfg = File.Exists(path)
            ? JsonSerializer.Deserialize<KioskConfig>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip })
            : null;
        cfg ??= new KioskConfig("", "", 0, true);
        if (!string.IsNullOrEmpty(cfg.DeviceKey) && !cfg.DeviceKey.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
            ProtectKeyInFile(path, cfg.DeviceKey.Trim());
        return cfg with
        {
            Url = string.IsNullOrWhiteSpace(cfg.Url) ? "https://quickmend-production.up.railway.app/" : cfg.Url.Trim(),
            PrinterName = string.IsNullOrWhiteSpace(cfg.PrinterName) ? "OC-58IIH" : cfg.PrinterName.Trim(),
            PaperWidthMm = cfg.PaperWidthMm is > 20 and < 120 ? cfg.PaperWidthMm : 48
        };
    }

    // The device key in plain text, or null if none is set or it cannot be
    // decrypted (e.g. kiosk.json was copied from another PC/user).
    public string? GetDeviceKey()
    {
        if (string.IsNullOrWhiteSpace(DeviceKey)) return null;
        if (!DeviceKey.StartsWith(ProtectedPrefix, StringComparison.Ordinal)) return DeviceKey.Trim();
        try
        {
            var data = Convert.FromBase64String(DeviceKey[ProtectedPrefix.Length..]);
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    // Replaces the plain-text device key in kiosk.json with an encrypted one.
    // If the file cannot be written, the app still works with the plain value.
    private static void ProtectKeyInFile(string path, string plain)
    {
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path),
                documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip }) as JsonObject;
            if (node == null) return;
            var key = node.Select(kv => kv.Key).FirstOrDefault(k => k.Equals("DeviceKey", StringComparison.OrdinalIgnoreCase));
            if (key == null) return;
            var cipher = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser);
            node[key] = ProtectedPrefix + Convert.ToBase64String(cipher);
            File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping // keep "+" readable
            }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
        {
        }
    }
}

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // One kiosk window per PC: a second launch would fight over the
        // full screen and the printer.
        using var single = new Mutex(true, "QuickMendKiosk.SingleInstance", out var first);
        if (!first) return;

        ApplicationConfiguration.Initialize();

        KioskConfig config;
        try { config = KioskConfig.Load(); }
        catch (Exception ex)
        {
            MessageBox.Show("kiosk.json could not be read:\n" + ex.Message, "QuickMend Kiosk",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        if (!Uri.TryCreate(config.Url, UriKind.Absolute, out var home) ||
            (home.Scheme != Uri.UriSchemeHttps && home.Scheme != Uri.UriSchemeHttp))
        {
            MessageBox.Show($"The Url in kiosk.json is not a valid web address:\n{config.Url}", "QuickMend Kiosk",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        // --test-print: print one sample ticket, report the result, exit.
        var testPrint = args.Any(a => a.Equals("--test-print", StringComparison.OrdinalIgnoreCase));
        Application.Run(new KioskForm(config, home, testPrint));
    }
}
