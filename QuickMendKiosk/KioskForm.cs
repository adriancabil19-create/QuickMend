using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace QuickMendKiosk;

// Full-screen kiosk window. The visible WebView2 shows the QuickMend site;
// a second, hidden WebView2 renders ticket slips and prints them straight to
// the configured printer (no print dialog). The site hands a slip over with
// chrome.webview.postMessage({ type: 'printTicket', html }) and gets back
// { type: 'printResult', ok, error }.
public sealed class KioskForm : Form
{
    private const double MmPerInch = 25.4;
    private const double CssPxPerInch = 96;
    private const double TearOffMm = 8; // blank paper after the slip so it tears cleanly
    private const string DeviceKeyHeader = "X-QuickMend-Kiosk-Key"; // see QuickMend1/Services/KioskDevice.cs

    private readonly KioskConfig _config;
    private readonly Uri _home;
    private readonly bool _testPrint;
    private readonly WebView2 _view = new() { Dock = DockStyle.Fill };
    private readonly WebView2 _printer = new() { Location = new Point(0, 0), Size = new Size(400, 600) };
    private readonly SemaphoreSlim _printLock = new(1, 1);
    private readonly System.Windows.Forms.Timer _retry = new() { Interval = 10_000 };
    private CoreWebView2Environment? _env;
    private static readonly string DataDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuickMendKioskApp");
    private static readonly string LogPath = Path.Combine(DataDir, "kiosk.log");
    private bool _offline;
    private bool _allowClose;

    public KioskForm(KioskConfig config, Uri home, bool testPrint)
    {
        _config = config;
        _home = home;
        _testPrint = testPrint;

        Text = config.Fullscreen ? "QuickMend Kiosk" : $"QuickMend Kiosk (test window) - {home.Host}";
        BackColor = Color.White;
        StartPosition = FormStartPosition.CenterScreen;
        if (config.Fullscreen)
        {
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Maximized;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            Size = new Size(1280, 860);
            MinimumSize = new Size(800, 600);
        }

        // The print renderer sits underneath the visible page.
        Controls.Add(_printer);
        Controls.Add(_view);
        _view.BringToFront();

        _retry.Tick += (_, _) => { _retry.Stop(); _view.CoreWebView2?.Navigate(_home.ToString()); };
        Load += async (_, _) => await StartAsync();
        FormClosing += OnFormClosing;
    }

    private async Task StartAsync()
    {
        try
        {
            Log($"Start: url={_home} printer=\"{_config.PrinterName}\" fullscreen={_config.Fullscreen}");
            _env = await CoreWebView2Environment.CreateAsync(null, DataDir);
            await _view.EnsureCoreWebView2Async(_env);
            await _printer.EnsureCoreWebView2Async(_env);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "The Microsoft Edge WebView2 Runtime is required. Install it from Microsoft and start QuickMend Kiosk again.\n\n" + ex.Message,
                "QuickMend Kiosk", MessageBoxButtons.OK, MessageBoxIcon.Error);
            _allowClose = true;
            Close();
            return;
        }

        if (_testPrint)
        {
            var (ok, error) = await PrintTicketAsync(SampleTicket());
            MessageBox.Show(this, ok ? $"Test ticket sent to \"{_config.PrinterName}\"." : $"Printing failed: {error}",
                "QuickMend Kiosk", MessageBoxButtons.OK, ok ? MessageBoxIcon.Information : MessageBoxIcon.Error);
            _allowClose = true;
            Close();
            return;
        }

        ConfigureView(_view.CoreWebView2);
        ConfigurePrinter(_printer.CoreWebView2);
        _view.CoreWebView2.Navigate(_home.ToString());
    }

    private void ConfigureView(CoreWebView2 web)
    {
        var s = web.Settings;
        s.AreDevToolsEnabled = false;
        s.AreDefaultContextMenusEnabled = false;
        s.IsStatusBarEnabled = false;
        s.IsZoomControlEnabled = false;
        s.IsPinchZoomEnabled = false;
        s.AreBrowserAcceleratorKeysEnabled = false; // no Ctrl+P, F12, Ctrl+N ...
        s.IsPasswordAutosaveEnabled = false;
        s.IsGeneralAutofillEnabled = false;          // shared device: no remembered patient details
        s.IsSwipeNavigationEnabled = false;

        // Staff-only shortcuts that still work with browser keys disabled:
        // Ctrl+Shift+Q closes the kiosk, F5 reloads.
        _ = web.AddScriptToExecuteOnDocumentCreatedAsync("""
            window.addEventListener('keydown', e => {
                if (e.ctrlKey && e.shiftKey && (e.key === 'Q' || e.key === 'q')) { e.preventDefault(); chrome.webview.postMessage({ type: 'exitKiosk' }); }
                else if (e.key === 'F5') { e.preventDefault(); location.reload(); }
            }, true);
            """);

        // Stay on the QuickMend site: no other sites, no pop-up windows.
        web.NavigationStarting += (_, e) =>
        {
            if (!IsAllowed(e.Uri)) e.Cancel = true;
        };
        web.NewWindowRequested += (_, e) => e.Handled = true;
        web.NavigationCompleted += OnNavigationCompleted;

        // No login in the app: it identifies itself to the QuickMend server by
        // adding the kiosk device key to its API requests (only to that server).
        var key = _config.GetDeviceKey();
        if (key == null)
        {
            Log("Device key: missing or unreadable in kiosk.json - walk-in registration will be refused by the server");
        }
        else
        {
            var origin = _home.GetLeftPart(UriPartial.Authority);
            web.AddWebResourceRequestedFilter(origin + "/api/*", CoreWebView2WebResourceContext.All);
            web.WebResourceRequested += (_, e) =>
            {
                if (Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var u) &&
                    Uri.Compare(u, _home, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    e.Request.Headers.SetHeader(DeviceKeyHeader, key);
                }
            };
        }
        web.WebMessageReceived += OnWebMessage;
    }

    private static void ConfigurePrinter(CoreWebView2 web)
    {
        // Slips are plain HTML built by the site; nothing in them needs to run.
        web.Settings.IsScriptEnabled = false;
        web.Settings.AreDevToolsEnabled = false;
        web.Settings.AreDefaultContextMenusEnabled = false;
        web.NewWindowRequested += (_, e) => e.Handled = true;
    }

    private bool IsAllowed(string uri) =>
        uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
        uri.Equals("about:blank", StringComparison.OrdinalIgnoreCase) ||
        (Uri.TryCreate(uri, UriKind.Absolute, out var u) &&
         Uri.Compare(u, _home, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0);

    private bool IsFromSite(string source) =>
        Uri.TryCreate(source, UriKind.Absolute, out var u) &&
        Uri.Compare(u, _home, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    // No connection (or the server is down): show a calm message and retry.
    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.IsSuccess)
        {
            if (!_offline) _retry.Stop();
            return;
        }
        if (e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;

        _offline = true;
        _view.CoreWebView2.NavigateToString(OfflinePage());
        _retry.Stop();
        _retry.Start();
        // Next successful load of the site clears the offline state.
        void Back(object? s, CoreWebView2NavigationCompletedEventArgs a)
        {
            if (a.IsSuccess && IsFromSite(_view.CoreWebView2.Source))
            {
                _offline = false;
                _view.CoreWebView2.NavigationCompleted -= Back;
            }
        }
        _view.CoreWebView2.NavigationCompleted -= Back;
        _view.CoreWebView2.NavigationCompleted += Back;
    }

    private async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? type = null, html = null;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            if (doc.RootElement.TryGetProperty("type", out var t)) type = t.GetString();
            if (doc.RootElement.TryGetProperty("html", out var h)) html = h.GetString();
        }
        catch (JsonException) { return; }

        if (type == "exitKiosk")
        {
            Close(); // asks for confirmation in OnFormClosing
            return;
        }

        // Only the QuickMend site itself may print.
        if (type != "printTicket" || string.IsNullOrEmpty(html) || !IsFromSite(e.Source)) return;
        if (html.Length > 200_000) return;

        var (ok, error) = await PrintTicketAsync(html);
        try
        {
            _view.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "printResult", ok, error }));
        }
        catch (InvalidOperationException) { /* page navigated away */ }
    }

    // Renders the slip in the hidden WebView2, sizes the page to the slip's
    // real height (so the roll does not feed a long blank strip) and prints it
    // to the configured printer without a dialog. One slip at a time.
    private async Task<(bool ok, string? error)> PrintTicketAsync(string html)
    {
        if (_env == null || _printer.CoreWebView2 == null) return (false, "Printer view is not ready.");
        await _printLock.WaitAsync();
        try
        {
            var web = _printer.CoreWebView2;
            var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Done(object? s, CoreWebView2NavigationCompletedEventArgs a) => loaded.TrySetResult(a.IsSuccess);
            web.NavigationCompleted += Done;
            try
            {
                Log("Print: rendering ticket");
                web.NavigateToString(html);
                var finished = await Task.WhenAny(loaded.Task, Task.Delay(10_000));
                if (finished != loaded.Task || !loaded.Task.Result) { Log("Print: ticket did not render"); return (false, "The ticket could not be prepared."); }
            }
            finally { web.NavigationCompleted -= Done; }

            // Lay the slip out at the paper width, then measure it.
            var widthMm = _config.PaperWidthMm.ToString("0.##", CultureInfo.InvariantCulture);
            var measured = await web.ExecuteScriptAsync(
                // Measure the content itself: slips have no doctype (quirks
                // mode), where <body> stretches to the window height.
                "(() => { const b = document.body; if (!b) return 0; b.style.width = '" + widthMm + "mm';" +
                " const r = document.createRange(); r.selectNodeContents(b);" +
                " const cs = getComputedStyle(b);" +
                " return Math.ceil(r.getBoundingClientRect().bottom + parseFloat(cs.paddingBottom || 0) + parseFloat(cs.borderBottomWidth || 0)); })()");
            var heightPx = double.TryParse(measured, NumberStyles.Float, CultureInfo.InvariantCulture, out var px) && px > 0 ? px : 400;
            var heightMm = Math.Min(heightPx / CssPxPerInch * MmPerInch + TearOffMm, 600);
            Log($"Print: measured {heightPx}px -> page {widthMm} x {heightMm:0.#} mm");

            // The page's own @page rule is replaced by the exact slip size.
            var heightText = heightMm.ToString("0.##", CultureInfo.InvariantCulture);
            await web.ExecuteScriptAsync(
                "(() => { const st = document.createElement('style'); st.textContent = '@page { size: " + widthMm + "mm " + heightText +
                "mm; margin: 0 } html, body { margin: 0 }'; document.head.appendChild(st); })()");

            var settings = _env.CreatePrintSettings();
            settings.PrinterName = _config.PrinterName;
            settings.ShouldPrintHeaderAndFooter = false;
            settings.ShouldPrintBackgrounds = false;
            settings.MarginTop = settings.MarginBottom = settings.MarginLeft = settings.MarginRight = 0;
            settings.ScaleFactor = 1.0;
            settings.Orientation = CoreWebView2PrintOrientation.Portrait;
            settings.PageWidth = _config.PaperWidthMm / MmPerInch;
            settings.PageHeight = heightMm / MmPerInch;
            settings.Copies = 1;

            Log("Print: sending to printer");
            var printing = web.PrintAsync(settings);
            if (await Task.WhenAny(printing, Task.Delay(30_000)) != printing)
            {
                Log("Print: no answer from the printer after 30 s");
                return (false, "The printer did not respond.");
            }
            var status = await printing;
            Log($"Print: result {status}");
            return status switch
            {
                CoreWebView2PrintStatus.Succeeded => (true, null),
                CoreWebView2PrintStatus.PrinterUnavailable => (false, $"Printer \"{_config.PrinterName}\" is not available."),
                _ => (false, "The printer reported an error.")
            };
        }
        catch (Exception ex)
        {
            Log("Print: error " + ex);
            return (false, ex.Message);
        }
        finally
        {
            _printLock.Release();
        }
    }

    // Small local log for troubleshooting the printer (no patient data:
    // only steps, sizes and results are written).
    private static void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 512 * 1024) File.Delete(LogPath);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        // Test window closes normally; the clinic kiosk asks staff first.
        if (_allowClose || !_config.Fullscreen || e.CloseReason != CloseReason.UserClosing) return;
        var answer = MessageBox.Show(this,
            "Close QuickMend Kiosk?\n\nPatients will not be able to take walk-in numbers until it is opened again.",
            "QuickMend Kiosk (staff)", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) e.Cancel = true;
    }

    private string OfflinePage() => $$"""
        <!doctype html><html><head><meta charset="utf-8"><title>QuickMend Kiosk</title>
        <style>
          html,body{height:100%;margin:0}
          body{display:flex;align-items:center;justify-content:center;font-family:"Segoe UI",system-ui,sans-serif;background:#fff;color:#1e4d92;text-align:center}
          h1{font-size:2.2rem;margin:0 0 .5rem} p{color:#334155;font-size:1.2rem;margin:.25rem 0}
        </style></head>
        <body><div>
          <h1>QuickMend</h1>
          <p>Connecting to the clinic system…</p>
          <p>If this takes more than a minute, please ask the receptionist.</p>
          <p style="font-size:.9rem;color:#64748b;margin-top:1.5rem">{{WebUtility.HtmlEncode(_home.Host)}}</p>
        </div></body></html>
        """;

    private static string SampleTicket()
    {
        var now = DateTime.Now.ToString("MM/dd/yyyy hh:mm tt", CultureInfo.InvariantCulture);
        return $$"""
            <html><head><style>
              body { padding: 2mm; box-sizing: border-box; font-family: 'Courier New', monospace; text-align: center; }
              .header { font-size: 1.1rem; font-weight: bold; } .type { font-size: 0.8rem; }
              .divider { border-top: 1px dashed #000; margin: 5px 0; }
              .number { font-size: 2.4rem; font-weight: 900; line-height: 1; margin: 5px 0; }
              .footer { font-size: 0.7rem; }
            </style></head><body>
              <div class="header">QUICKMEND</div><div class="type">PRINTER TEST</div>
              <div class="divider"></div><div class="number">W-00</div><div class="divider"></div>
              <div class="footer">QuickMend Kiosk test ticket<br>{{now}}</div>
            </body></html>
            """;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _retry.Dispose();
            _printLock.Dispose();
        }
        base.Dispose(disposing);
    }
}
