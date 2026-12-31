using System.Net;
using ApmIa;

var builder = WebApplication.CreateBuilder(args);
// Isolated test instances can use a different loopback port; production stays on 5188.
var listenPort = 5188;
if (builder.Environment.IsEnvironment("Testing") && int.TryParse(Environment.GetEnvironmentVariable("APM_IA_TEST_PORT"), out var testPort) && testPort is >= 1024 and <= 65535)
    listenPort = testPort;
// Windows Event Log is unavailable to normal users; keep diagnostics on the console.
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
// Every warning and error also lands in data\logs\issues (kept 30 days), so problems are explained after the fact.
var dataDir = Path.GetFullPath(builder.Configuration["Monitor:DataDirectory"] ?? "data", builder.Environment.ContentRootPath);
var issues = IssueLog.Current = new IssueLog(dataDir);
builder.Services.AddSingleton(issues);
builder.Services.AddResponseCompression(o => o.MimeTypes = ["text/javascript", "text/css", "text/html", "application/json"]);
builder.Logging.AddProvider(new IssueLoggerProvider(issues));
// Kestrel warns on every start that Program binds the port itself (deliberate): only its errors are issues.
builder.Logging.AddFilter<IssueLoggerProvider>("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Error);
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    issues.Write("server", "critical", "Unhandled error: the server is closing (the supervisor restarts it)", e.ExceptionObject?.ToString());
TaskScheduler.UnobservedTaskException += (_, e) => { issues.Write("server", "warning", "Unobserved background error", e.Exception.ToString()); e.SetObserved(); };
// Bind explicitly: environment URL overrides cannot expose this app to the LAN.
builder.WebHost.ConfigureKestrel(server =>
{
    server.Listen(IPAddress.Loopback, listenPort);
    server.Limits.MaxRequestBodySize = 2_500_000;
});
builder.Services.AddOptions<MonitorOptions>().BindConfiguration("Monitor");
builder.Services.AddSingleton<StateStore>().AddSingleton<JournalStore>().AddSingleton<CredentialVault>();
builder.Services.AddSingleton<FollowupDb>().AddSingleton<ApiKeys>().AddSingleton<Audit>().AddSingleton<UserService>().AddSingleton<SessionService>().AddSingleton<AuthGuard>().AddSingleton<AuthFlow>().AddSingleton<AlertService>().AddSingleton<AssignmentService>().AddSingleton<SopService>().AddSingleton<FollowupService>().AddHostedService<ReminderService>().AddSingleton<StoppedService>().AddSingleton<EscalationService>().AddSingleton<WatchService>().AddSingleton<DealerService>().AddSingleton<OverviewService>().AddSingleton<TrackerService>().AddSingleton<TeamService>().AddSingleton<FreshCheckService>(sp => new(sp.GetRequiredService<IApmEvidenceSource>(), sp.GetRequiredService<IReadingSink>(), sp.GetRequiredService<TnQueue>(), sp.GetRequiredService<StateStore>(), sp.GetRequiredService<JournalStore>())).AddSingleton(new ShellKey(dataDir)).AddHostedService<FollowupBackup>(); // accounts (follow-up spec 2026-12-19)
// Remote viewer: connects out to the relay server once an address and key are saved (spec 2026-12-15).
builder.Services.AddSingleton(new ApmDetails(dataDir)).AddSingleton<SnapshotService>().AddSingleton<ContactStore>().AddSingleton<ContactService>().AddSingleton<MyReports>().AddSingleton<FollowupDeviceService>().AddSingleton<CommandStore>().AddSingleton<CommandService>().AddSingleton<SmsQueue>();
builder.Services.AddSingleton<IVersionSource>(sp => new ApmVersionSource(sp.GetRequiredService<ApmClient>(), sp.GetRequiredService<ApmDetails>()));
// Bulk firmware updates (spec 2026-12-30).
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<FirmwareRuns>(sp)).AddHostedService(sp => sp.GetRequiredService<FirmwareRuns>());
builder.Services.AddSingleton<IProcessRunner, ProcessRunner>().AddSingleton(sp => new WhisperEngine(dataDir, sp.GetRequiredService<IProcessRunner>()))
    .AddSingleton<VoiceInstaller>(_ => new VoiceInstaller(dataDir, new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = true }) { Timeout = TimeSpan.FromHours(2) }));
// The Testing environment may swap in a canned engine so the page can be tried without the 1.7 GB download.
if (builder.Environment.IsEnvironment("Testing") && Environment.GetEnvironmentVariable("APM_IA_FAKE_VOICE") == "1") builder.Services.AddSingleton<IVoiceEngine, CannedVoiceEngine>();
else builder.Services.AddSingleton<IVoiceEngine>(sp => sp.GetRequiredService<WhisperEngine>());
builder.Services.AddSingleton(sp => new VoiceService(sp.GetRequiredService<FollowupDb>(), sp.GetRequiredService<AssignmentService>(), sp.GetRequiredService<IVoiceEngine>(), dataDir));
builder.Services.AddSingleton(new RelayConfig(dataDir))
    .AddSingleton(sp => new RelayAgentService(sp.GetRequiredService<RelayConfig>(), issues, new Uri($"http://127.0.0.1:{listenPort}/")))
    .AddHostedService(sp => sp.GetRequiredService<RelayAgentService>());
builder.Services.AddHttpClient<ApmClient>()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
builder.Services.AddHttpClient<ApmCommandApi>().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
builder.Services.AddSingleton<IApmCommandApi>(sp => sp.GetRequiredService<ApmCommandApi>());
builder.Services.AddHttpClient<SimMakeApi>().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
builder.Services.AddSingleton<ISimMakeApi>(sp => sp.GetRequiredService<SimMakeApi>());
builder.Services.AddSingleton<SimMakes>();
builder.Services.AddSingleton<IApmEvidenceSource>(sp => sp.GetRequiredService<ApmClient>())
    .AddSingleton<ITnRunner, TnRunner>().AddSingleton<TnQueue>().AddSingleton<WorkerTrust>().AddSingleton<SleepGuard>()
    .AddSingleton<EvidenceCollector>().AddSingleton<MonitorService>()
    .AddSingleton<IReadingSink>(sp => sp.GetRequiredService<MonitorService>());
builder.Services.AddSingleton<TnListService>().AddHostedService(sp => sp.GetRequiredService<TnListService>()).AddSingleton(sp => new TnReportService(sp.GetRequiredService<StateStore>(), sp.GetRequiredService<MonitorService>(), sp.GetRequiredService<TnScheduler>(), sp.GetRequiredService<ITnRunner>(), sp.GetRequiredService<TnQueue>(), dataDir, sp.GetRequiredService<ILogger<TnReportService>>())).AddHostedService(sp => sp.GetRequiredService<TnReportService>()).AddSingleton<TnScheduler>().AddSingleton<WatchdogService>().AddHostedService<ApmPoller>().AddSingleton<CategoryService>().AddHostedService(sp => sp.GetRequiredService<CategoryService>())
    .AddHostedService(sp => sp.GetRequiredService<TnScheduler>()).AddHostedService(sp => sp.GetRequiredService<WatchdogService>());
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
var app = builder.Build();
app.Services.GetRequiredService<TnScheduler>().LoggedOut += slot =>
    app.Services.GetRequiredService<AlertService>().TnLoggedOut(app.Services.GetRequiredService<UserService>().List(), slot);
issues.Prune();
if (IssueLog.StartupMarker(dataDir))
    issues.Write("server", "warning", "The server did not shut down cleanly last time (crash, power cut or forced stop)");
issues.Write("server", "info", "Server started");
app.Lifetime.ApplicationStopped.Register(() => { issues.Write("server", "info", "Server stopped"); IssueLog.ClearMarker(dataDir); });
var requestLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Requests");
var store = app.Services.GetRequiredService<StateStore>();
await store.InitializeAsync(CancellationToken.None);
if (app.Services.GetRequiredService<FollowupDb>().TryMigrate()) try { app.Services.GetRequiredService<SopService>().EnsureSeed(); } catch (Microsoft.Data.Sqlite.SqliteException) { }
else issues.Write("followup", "error", app.Services.GetRequiredService<FollowupDb>().Problem!); // never stops monitoring
// Test builds only: the harness passes a one-off admin password in the environment. Production never reads it, and there is no default.
if (app.Environment.IsEnvironment("Testing") && Environment.GetEnvironmentVariable("APM_IA_TEST_ADMIN_PASSWORD") is { Length: >= 12 } seeded)
{
    var accounts = app.Services.GetRequiredService<UserService>();
    if (!accounts.AnyAdmin()) accounts.ChangePassword(accounts.Create("test-admin", "Test admin", Role.Admin, seeded).Id, seeded);
}
if (store.Read().Running) app.Services.GetRequiredService<SleepGuard>().Enable();
await app.Services.GetRequiredService<MonitorService>().RequeueSuspectedAsync(CancellationToken.None);
{
    // A recovered device (watched for a few days) that goes offline again alerts its owner and the leads.
    var watches = app.Services.GetRequiredService<WatchService>();
    app.Services.GetRequiredService<MonitorService>().EventRaised += e => { try { _ = app.Services.GetRequiredService<SnapshotService>().OnEventAsync(e, DateTimeOffset.UtcNow, CancellationToken.None).ContinueWith(x => { _ = x.Exception; }); watches.OnEvent(e, DateTimeOffset.UtcNow); } catch (Exception) { /* follow-up database trouble never stops monitoring */ } };
}
app.Use(async (context, next) =>
{
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (context.Request.Host.Host is not ("localhost" or "127.0.0.1") ||
        context.Connection.RemoteIpAddress is not null && !IPAddress.IsLoopback(context.Connection.RemoteIpAddress))
    { context.Response.StatusCode = 403; return; }
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.Headers.CacheControl = "no-store";
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length > 0 && origin != $"http://{context.Request.Host}" ||
            context.Request.Headers["Sec-Fetch-Site"] == "cross-site")
        { context.Response.StatusCode = 403; return; }
        if (context.Request.Method != "GET" && context.Request.Headers["X-APM-Request"] != "local")
        { context.Response.StatusCode = 403; await context.Response.WriteAsJsonAsync(new { error = "Local request header required." }); return; }
    }
    if (!await context.RequestServices.GetRequiredService<AuthGuard>().HandleAsync(context, DateTimeOffset.UtcNow)) return; // follow-up spec rule 14: roles are enforced here
    try { await next(context); }
    catch (BadHttpRequestException)
    { context.Response.StatusCode = 400; await context.Response.WriteAsJsonAsync(new { error = "Invalid request body." }); }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
    catch (Exception ex)
    {
        requestLog.LogError(ex, "Request {Method} {Path} failed", context.Request.Method, context.Request.Path.Value);
        context.Response.StatusCode = 500; await context.Response.WriteAsJsonAsync(new { error = "The operation could not be saved. Check local data access and try again." }); }
});
app.UseResponseCompression();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // Never let a browser reuse an old UI shell or script after a rebuild.
    OnPrepareResponse = context =>
    {
        var name = context.File.Name;
        // A file asked for with ?v=<release> is cached for a day: a new release changes the tag, so nothing stale is ever used.
        if (context.Context.Request.Query.ContainsKey("v")) context.Context.Response.Headers.CacheControl = "public, max-age=86400";
        else if (name.Equals("index.html", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("app.js", StringComparison.OrdinalIgnoreCase))
        {
            context.Context.Response.Headers.CacheControl = "no-store, max-age=0";
            context.Context.Response.Headers["Pragma"] = "no-cache";
            context.Context.Response.Headers["Expires"] = "0";
        }
    }
});
app.MapGet("/api/health", () => new { status = "ok", application = "APM-INACTIVE-AUTOMATION" });
AuthApi.Map(app);
FollowupApi.Map(app);
Api.Map(app);
Api.MapDataApi(app);
app.Run();
