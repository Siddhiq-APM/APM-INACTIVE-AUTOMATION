using ApmIa;

// Remote viewer relay: http://<this server>:50201 shows the monitoring PC's pages read-only.
// The key comes only from the environment (never argv or a file); the monitoring PC proves it knows it.
var key = Environment.GetEnvironmentVariable("APM_IA_RELAY_KEY");
if (string.IsNullOrWhiteSpace(key) || key.Length < 16)
{
    Console.Error.WriteLine("Set the environment variable APM_IA_RELAY_KEY to a secret of at least 16 characters, then start again.");
    return 1;
}
// HTTPS with no domain: APM_IA_RELAY_TLS=selfsigned and APM_IA_RELAY_HOST=<this server's IP>. The relay makes its own certificate once
// (kept in APM_IA_RELAY_CERT_DIR), prints its fingerprint, and serves it at /relay-certificate.cer for staff to install.
System.Security.Cryptography.X509Certificates.X509Certificate2? cert = null;
if (Environment.GetEnvironmentVariable("APM_IA_RELAY_TLS") == "selfsigned")
{
    var host = Environment.GetEnvironmentVariable("APM_IA_RELAY_HOST");
    if (string.IsNullOrWhiteSpace(host)) { Console.Error.WriteLine("Set APM_IA_RELAY_HOST to this server's IP address (the one the monitoring PC and staff use), then start again."); return 1; }
    var dir = Environment.GetEnvironmentVariable("APM_IA_RELAY_CERT_DIR")
        ?? (OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "APM IA Relay") : "/var/lib/apm-ia-relay");
    cert = RelayCert.LoadOrCreate(dir, host.Trim());
    Console.WriteLine($"Certificate for {host.Trim()}: SHA-256 fingerprint {RelayCert.Pretty(RelayCert.Fingerprint(cert))}");
    Console.WriteLine($"Public certificate file: {Path.Combine(dir, "relay-cert.cer")} (also at /relay-certificate.cer)");
}
var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("APM_IA_RELAY_URLS") ?? (cert is null ? "http://0.0.0.0:50201" : "https://0.0.0.0:50201"));
builder.WebHost.UseKestrelHttpsConfiguration();
builder.WebHost.ConfigureKestrel(k => { k.AddServerHeader = false; if (cert is not null) k.ConfigureHttpsDefaults(h => h.ServerCertificate = cert); });
builder.Logging.ClearProviders();
var app = builder.Build();
// Sign-in is accepted only over https. Behind a TLS-terminating proxy (nginx, Caddy), set APM_IA_RELAY_TRUST_PROXY=1 and have the proxy send X-Forwarded-Proto.
var trustProxy = Environment.GetEnvironmentVariable("APM_IA_RELAY_TRUST_PROXY") == "1";
if (cert is not null) RelayCert.MapDownload(app, cert);
new RelayHub(key, line => Console.WriteLine($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {line}"),
    ctx => ctx.Request.IsHttps || (trustProxy && ctx.Request.Headers["X-Forwarded-Proto"] == "https")).Map(app);
Console.WriteLine($"APM IA relay listening on {string.Join(", ", app.Urls.DefaultIfEmpty(Environment.GetEnvironmentVariable("APM_IA_RELAY_URLS") ?? "http://0.0.0.0:50201"))}");
await app.RunAsync();
return 0;
