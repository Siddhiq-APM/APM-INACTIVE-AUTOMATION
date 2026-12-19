using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace ApmIa.Desktop;

internal static class DesktopProgram
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}

// The window is only a viewer. The hidden supervisor owns the server, so closing
// this window never stops the server or monitoring.
internal sealed class MainForm : Form
{
    private const string Url = "http://127.0.0.1:5188/";
    private readonly HttpClient http = new() { BaseAddress = new Uri("http://127.0.0.1:5188") };
    private readonly Label status = new();
    private readonly Label details = new();
    private readonly Label monitorStatus = new();
    private readonly Label sessionStatus = new();
    private readonly Button dashboard = new();
    private readonly Button login = new();
    private readonly Button close = new();
    private readonly WebView2 dashboardView = new() { Dock = DockStyle.Fill, Visible = false, AccessibleName = "APM Inactive Automation dashboard" };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 2000 };
    private bool refreshing;
    private readonly NotifyIcon tray = new() { Icon = SystemIcons.Warning, Text = "APM Inactive Automation" };
    private bool? lastTnOk;
    private DateTime lastLoginAlert;

    public MainForm()
    {
        Text = "APM Inactive Automation";
        ClientSize = new Size(1280, 800);
        MinimumSize = new Size(690, 470);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(245, 247, 249);
        Font = new Font("Segoe UI", 9F);
        FormClosing += (_, _) => { timer.Stop(); tray.Visible = false; tray.Dispose(); http.Dispose(); };
        tray.BalloonTipClicked += (_, _) => { WindowState = FormWindowState.Normal; Activate(); };
        tray.Click += (_, _) => { WindowState = FormWindowState.Normal; Activate(); };

        var page = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(30, 24, 30, 24), AutoScroll = true };
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var title = new Label { Text = "APM Inactive Automation", Font = new Font("Segoe UI", 22, FontStyle.Bold), AutoSize = true, ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(20, 43, 55), Margin = new Padding(0, 0, 0, 2) };
        var subtitle = new Label { Text = "INACTIVE DEVICE MONITOR  /  LOCAL WORKSPACE", Font = new Font("Segoe UI", 9, FontStyle.Bold), AutoSize = true, ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(75, 100, 108), Margin = new Padding(0, 0, 0, 22) };
        page.Controls.Add(title, 0, 0);
        page.Controls.Add(subtitle, 0, 1);

        var cards = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 0, 0, 18) };
        for (var i = 0; i < 3; i++) cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F / 3));
        cards.Controls.Add(CreateStatusCard("CHROME WORKERS", status, "Starting…"), 0, 0);
        cards.Controls.Add(CreateStatusCard("MONITORING", monitorStatus, "Checking…"), 1, 0);
        cards.Controls.Add(CreateStatusCard("TN SESSION", sessionStatus, "Checking…"), 2, 0);
        page.Controls.Add(cards, 0, 2);

        details.Text = "Checking local service…";
        details.Dock = DockStyle.Top;
        details.AutoSize = true;
        details.MaximumSize = new Size(720, 0);
        details.ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(77, 96, 104);
        details.Margin = new Padding(0, 2, 0, 12);
        page.Controls.Add(details, 0, 3);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0) };
        ConfigureButton(dashboard, "Open in browser", (_, _) => Open(Url), true);
        ConfigureButton(login, "Open Chrome login", async (_, _) => await Post("/api/portals/login"));
        ConfigureButton(close, "Close window", (_, _) => Close());
        actions.Controls.AddRange([dashboard, login, close]);
        page.Controls.Add(actions, 0, 4);
        Controls.Add(page);
        Controls.Add(dashboardView);
        timer.Tick += async (_, _) => { await CheckLoginAlert(); await RefreshStatus(); };
        Shown += async (_, _) => { await StartServer(); await RefreshStatus(); timer.Start(); await OpenEmbeddedDashboard(); };
    }

    private async Task OpenEmbeddedDashboard()
    {
        try
        {
            var ready = false;
            for (var i = 0; i < 60 && !IsDisposed; i++)
            {
                try { using var health = await http.GetAsync("/api/health"); if (health.IsSuccessStatusCode) { ready = true; break; } }
                catch (HttpRequestException) { }
                await Task.Delay(500);
            }
            if (!ready || IsDisposed) return;
            var dataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "APM-Inactive-Automation", "WebView2");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: dataFolder);
            if (IsDisposed) return;
            await dashboardView.EnsureCoreWebView2Async(environment);
            dashboardView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            dashboardView.CoreWebView2.NavigationStarting += (_, e) =>
            {
                if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || uri.Scheme != "http" || uri.Host != "127.0.0.1" || uri.Port != 5188) e.Cancel = true;
            };
            dashboardView.Source = new Uri(Url);
            dashboardView.Visible = true;
            dashboardView.BringToFront();
        }
        catch (Exception)
        {
            if (!IsDisposed) details.Text = "The embedded dashboard could not start. Use Open in browser, or repair the Microsoft Edge WebView2 Runtime.";
        }
    }

    private static Control CreateStatusCard(string heading, Label value, string initial)
    {
        var card = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoSize = true, Padding = new Padding(16, 15, 12, 16), Margin = new Padding(0, 0, 10, 0), BackColor = SystemInformation.HighContrast ? SystemColors.Window : Color.White };
        card.Controls.Add(new Label { Text = heading, AutoSize = true, Font = new Font("Segoe UI", 8, FontStyle.Bold), ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(82, 104, 112), Margin = new Padding(0, 0, 0, 9) });
        value.Text = initial;
        value.AutoSize = true;
        value.MaximumSize = new Size(190, 0);
        value.Font = new Font("Segoe UI", 12, FontStyle.Bold);
        value.ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(124, 77, 10);
        card.Controls.Add(value);
        return card;
    }

    private static void ConfigureButton(Button button, string text, EventHandler handler, bool primary = false)
    {
        button.AutoSize = true;
        button.MinimumSize = new Size(150, 44);
        button.Padding = new Padding(12, 4, 12, 4);
        button.Margin = new Padding(0, 0, 10, 8);
        button.Text = text;
        button.Click += handler;
        if (!SystemInformation.HighContrast)
        {
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderColor = primary ? Color.FromArgb(18, 83, 85) : Color.FromArgb(190, 205, 207);
            button.BackColor = primary ? Color.FromArgb(18, 83, 85) : Color.White;
            button.ForeColor = primary ? Color.White : Color.FromArgb(23, 48, 56);
        }
    }

    private static Color Tone(bool good) => SystemInformation.HighContrast ? SystemColors.WindowText : good ? Color.FromArgb(22, 111, 77) : Color.FromArgb(143, 83, 12);

    // Start the supervisor hidden when no server answers. The supervisor, not this window,
    // owns the server process and restarts it after a crash.
    private async Task StartServer()
    {
        try { using var health = await http.GetAsync("/api/health"); if (health.IsSuccessStatusCode) return; }
        catch { }
        // A supervisor already holds the single-instance mutex (server still starting): do not spawn another.
        if (Mutex.TryOpenExisting("Global\\ApmIaSupervisor", out var existing)) { existing.Dispose(); return; }
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        // Installed layout has the script beside the exe; the development layout is a few levels up.
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Start-Supervisor.ps1"))) dir = dir.Parent;
        if (dir is null) { status.Text = "Supervisor not found"; details.Text = "Start-Supervisor.ps1 was not found. Reinstall APM Inactive Automation."; return; }
        var script = Path.Combine(dir.FullName, "Start-Supervisor.ps1");
        var start = new ProcessStartInfo("powershell.exe") { WorkingDirectory = dir.FullName, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in (string[])["-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", script, "-NoBrowser"]) start.ArgumentList.Add(a);
        try { Process.Start(start); }
        catch (Exception) { details.Text = "The supervisor could not be started."; }
    }

    private async Task RefreshStatus()
    {
        if (refreshing || dashboardView.Visible) return;
        refreshing = true;
        try
        {
            using var response = await http.SendAsync(Shell(HttpMethod.Get, "/api/status"));
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            var workers = root.GetProperty("workers");
            var alive = workers.GetProperty("alive").GetInt32();
            var configured = workers.GetProperty("configured").GetInt32();
            var running = root.GetProperty("running").GetBoolean();
            var tnOk = root.GetProperty("tnSession").GetProperty("ok").GetBoolean();
            status.Text = $"{alive}/{configured}";
            status.ForeColor = Tone(alive >= configured);
            monitorStatus.Text = running ? "Running" : "Stopped";
            monitorStatus.ForeColor = Tone(running);
            sessionStatus.Text = tnOk ? "Logged in" : "Login required";
            sessionStatus.ForeColor = Tone(tnOk);
            details.Text = "Closing this window does not stop monitoring. Use Exit application in Settings to stop the server.";
            dashboard.Enabled = login.Enabled = true;
        }
        catch
        {
            status.Text = monitorStatus.Text = sessionStatus.Text = "Unavailable";
            status.ForeColor = monitorStatus.ForeColor = sessionStatus.ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : Color.Firebrick;
            details.Text = "The backend is starting or could not be reached.";
            dashboard.Enabled = login.Enabled = false;
        }
        finally
        {
            refreshing = false;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashInfo info);
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public IntPtr Hwnd; public uint Flags; public uint Count; public uint Timeout; }

    // Runs even while the dashboard is shown: a TN logout raises a Windows notification and flashes the
    // taskbar, repeating every 5 minutes until any worker is logged in again. Only the CAPTCHA stays manual.
    private async Task CheckLoginAlert()
    {
        bool tnOk, running;
        try
        {
            using var response = await http.SendAsync(Shell(HttpMethod.Get, "/api/status"));
            if (!response.IsSuccessStatusCode) return;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            tnOk = doc.RootElement.GetProperty("tnSession").GetProperty("ok").GetBoolean();
            running = doc.RootElement.GetProperty("running").GetBoolean();
        }
        catch { return; }
        var wasOk = lastTnOk; lastTnOk = tnOk;
        if (tnOk || !running) { tray.Visible = false; return; }
        if (wasOk != true && DateTime.UtcNow - lastLoginAlert < TimeSpan.FromMinutes(5)) return;
        lastLoginAlert = DateTime.UtcNow;
        tray.Visible = true;
        tray.ShowBalloonTip(15000, "TN login needed", "TN logged out. Click Open Chrome login, type the CAPTCHA and press Login.", ToolTipIcon.Warning);
        System.Media.SystemSounds.Exclamation.Play();
        var info = new FlashInfo { Hwnd = Handle, Flags = 3 | 12, Count = 0, Timeout = 0 }; // all + until foreground
        info.Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf(info);
        FlashWindowEx(ref info);
    }

    // The server writes a fresh key to data\shell.key at each start; with it the window may read status and open the Chrome login, and nothing else.
    private static HttpRequestMessage Shell(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Start-Supervisor.ps1"))) dir = dir.Parent;
        try { if (dir is not null) request.Headers.Add("X-ApmIa-Shell", File.ReadAllText(Path.Combine(dir.FullName, "data", "shell.key")).Trim()); }
        catch (IOException) { } // server not started yet: the call is refused and the window shows "starting"
        return request;
    }

    private async Task Post(string path, object? body = null)
    {
        using var request = Shell(HttpMethod.Post, path);
        request.Headers.Add("X-APM-Request", "local");
        if (body is not null) request.Content = JsonContent.Create(body);
        await http.SendAsync(request);
        await RefreshStatus();
    }

    private static void Open(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
}
