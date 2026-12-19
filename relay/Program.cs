using ApmIa;

// Remote viewer relay: http://<this server>:50201 shows the monitoring PC's pages read-only.
// The key comes only from the environment (never argv or a file); the monitoring PC proves it knows it.
var key = Environment.GetEnvironmentVariable("APM_IA_RELAY_KEY");
if (string.IsNullOrWhiteSpace(key) || key.Length < 16)
{
    Console.Error.WriteLine("Set the environment variable APM_IA_RELAY_KEY to a secret of at least 16 characters, then start again.");
    return 1;
}
var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("APM_IA_RELAY_URLS") ?? "http://0.0.0.0:50201");
builder.WebHost.ConfigureKestrel(k => k.AddServerHeader = false);
builder.Logging.ClearProviders();
var app = builder.Build();
// Sign-in is accepted only over https. Behind a TLS-terminating proxy (nginx, Caddy), set APM_IA_RELAY_TRUST_PROXY=1 and have the proxy send X-Forwarded-Proto.
var trustProxy = Environment.GetEnvironmentVariable("APM_IA_RELAY_TRUST_PROXY") == "1";
new RelayHub(key, line => Console.WriteLine($"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {line}"),
    ctx => ctx.Request.IsHttps || (trustProxy && ctx.Request.Headers["X-Forwarded-Proto"] == "https")).Map(app);
Console.WriteLine($"APM IA relay listening on {string.Join(", ", app.Urls.DefaultIfEmpty(Environment.GetEnvironmentVariable("APM_IA_RELAY_URLS") ?? "http://0.0.0.0:50201"))}");
await app.RunAsync();
return 0;
