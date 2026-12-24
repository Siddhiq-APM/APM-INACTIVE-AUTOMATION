using System.Security.Cryptography;
using System.Text.Json;

namespace ApmIa;

public sealed record RelaySettings(string Address, string Key, bool RemoteLogin = false, string CertSha256 = "");

/// <summary>Remote viewer settings of this monitoring PC: relay address and key, DPAPI-encrypted like the portal credentials.</summary>
public sealed class RelayConfig(string dataDir)
{
    public string DataDir => dataDir;
    readonly string path = Path.Combine(dataDir, "relay.dpapi");

    public RelaySettings? Read()
    {
        if (!File.Exists(path)) return null;
        var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, ProtectedData.DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<RelaySettings>(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public void Save(RelaySettings s)
    {
        Directory.CreateDirectory(dataDir);
        var plain = JsonSerializer.SerializeToUtf8Bytes(s);
        File.WriteAllBytes(path, ProtectedData.Protect(plain, null, ProtectedData.DataProtectionScope.CurrentUser));
        CryptographicOperations.ZeroMemory(plain);
    }

    public void Delete() { try { File.Delete(path); } catch (IOException) { } }

    /// <summary>Remote sign-in sends passwords through the relay, so it needs a wss:// (https) relay address.</summary>
    public static string? ValidatePin(string? pin) =>
        string.IsNullOrWhiteSpace(pin) || RelayCert.IsValidPin(pin) ? null : "The certificate fingerprint is 64 hex digits (SHA-256), as the relay prints when it starts.";

    public static string? ValidateRemoteLogin(string? address, bool on) =>
        on && !(Uri.TryCreate(address, UriKind.Absolute, out var u) && u.Scheme == "wss") ? "Remote sign-in needs a wss:// relay address (a relay with a certificate). Passwords never travel over plain ws://." : null;

    /// <summary>Error text, or null when the address and key can be saved.</summary>
    public static string? Validate(string? address, string? key, bool keyStored)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var u) || u.Scheme is not ("ws" or "wss"))
            return "Enter the relay address, for example ws://78.46.190.117:50201/relay/connect.";
        if (string.IsNullOrEmpty(key)) return keyStored ? null : "Enter the relay key (the same as APM_IA_RELAY_KEY on the server).";
        return key.Length < 16 ? "The relay key must be at least 16 characters." : null;
    }
}

/// <summary>Keeps this PC connected to the remote viewer relay while settings exist; reconnects with backoff.</summary>
public sealed class RelayAgentService(RelayConfig config, IssueLog issues, Uri local) : BackgroundService
{
    readonly SemaphoreSlim changed = new(0);
    CancellationTokenSource? current;
    public string State { get; private set; } = "Off";
    /// <summary>Why the last attempt failed (no addresses, keys or certificate text), so the settings page can say what to fix.</summary>
    public string? LastError { get; private set; }
    volatile bool take;
    readonly string pcId = PcIdFor(config.DataDir);

    /// <summary>A random id for this installation, so the relay can tell a reconnecting PC from a different PC.</summary>
    static string PcIdFor(string dir)
    {
        var f = Path.Combine(dir, "relay-pc.id");
        try { if (File.Exists(f) && File.ReadAllText(f).Trim() is { Length: > 0 and <= 64 } id) return id; } catch (IOException) { }
        var n = Guid.NewGuid().ToString("N");
        try { Directory.CreateDirectory(dir); File.WriteAllText(f, n); } catch (IOException) { }
        return n;
    }

    /// <summary>One connection attempt that pushes another PC off the relay (the Take over button).</summary>
    public void TakeOver() { take = true; Changed(); }

    /// <summary>Settings were saved or removed: drop the connection and start over with them.</summary>
    public void Changed() { try { current?.Cancel(); } catch (ObjectDisposedException) { } changed.Release(); }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var delay = 1; // the first retry is quick: a blip in the link should not cost 5 s
        while (!ct.IsCancellationRequested)
        {
            RelaySettings? cfg;
            try { cfg = config.Read(); }
            catch (Exception e) when (e is IOException or JsonException or System.Security.SecurityException) { cfg = null; issues.Write("relay", "warning", "Remote viewer settings could not be read; enter them again"); }
            if (cfg is null) { State = "Off"; await changed.WaitAsync(ct); continue; }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            current = cts;
            var host = new Uri(cfg.Address).Authority;
            try
            {
                var loginOn = cfg.RemoteLogin && new Uri(cfg.Address).Scheme == "wss"; // the gate: never on plain ws://
                var outcome = await RelayAgent.RunAsync(new Uri(cfg.Address), cfg.Key, local, http, () =>
                {
                    State = "Connected"; LastError = null; delay = 1;
                    issues.Write("relay", "info", $"Remote viewer: connected to {host}" + (loginOn ? " (remote sign-in on)" : ""));
                }, cts.Token, () => loginOn, cfg.CertSha256, pcId, take);
                take = false;
                if (outcome == RelayAgent.Outcome.WrongKey)
                {
                    if (State != "Wrong key") issues.Write("relay", "warning", $"Remote viewer: {host} rejected the key");
                    State = "Wrong key"; LastError = "The relay refused the key. It must equal APM_IA_RELAY_KEY on the server.";
                }
                else if (outcome == RelayAgent.Outcome.Busy)
                {
                    if (State != "Busy") issues.Write("relay", "warning", $"Remote viewer: {host} already has another monitoring PC connected");
                    State = "Busy"; LastError = "Another PC is already connected to the relay. Switch Remote viewer off on that PC, or press Take over here. This PC keeps trying and connects when the other one leaves.";
                }
                else Offline(host, "the connection closed");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { delay = 1; continue; } // settings changed: reconnect now
            catch (Exception e) { Offline(host, e.Message.Split('\n')[0]); }
            finally { current = null; }
            if (await changed.WaitAsync(TimeSpan.FromSeconds(delay), ct)) delay = 1;
            else delay = Math.Min(60, delay * 2);
        }
    }

    void Offline(string host, string why)
    {
        if (State == "Connected") issues.Write("relay", "warning", $"Remote viewer: lost the connection to {host} ({why}); reconnecting");
        State = "Offline"; LastError = Explain(why);
    }

    static string Explain(string why)
    {
        var w = why.ToLowerInvariant();
        if (w.Contains("fingerprint") || w.Contains("certificate") || w.Contains("remote certificate") || w.Contains("ssl") || w.Contains("tls") || w.Contains("authentication"))
            return "The relay's certificate does not match the saved fingerprint (or is not trusted). If the relay certificate was renewed, paste the new SHA-256 fingerprint. (" + why + ")";
        if (w.Contains("refused")) return "Nothing is listening at that address and port: the relay server is not running, or the port is blocked. (" + why + ")";
        if (w.Contains("timed out") || w.Contains("timeout") || w.Contains("unreachable")) return "The relay did not answer: check the server is up and that its firewall allows this port. (" + why + ")";
        if (w.Contains("no such host") || w.Contains("name") && w.Contains("resolve")) return "The relay address could not be found. Check the address. (" + why + ")";
        if (w.Contains("404") || w.Contains("400") || w.Contains("101") || w.Contains("websocket")) return "Something answered but it is not the relay (wrong path or plain http on a wss port). (" + why + ")";
        return why;
    }
}
