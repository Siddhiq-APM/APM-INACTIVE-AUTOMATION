using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ApmIa;

// The read-only data API for other teams (/api/v1, guide: docs/APM-IA-API-Integration-Guide.docx). A call carries its
// team's key in X-API-Key; there is no session. No owner name, mobile, address, follow-up note or raw packet is ever
// part of an answer: every field sent is named here.

public sealed record ApiKeyRow(long Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset? LastUsed);

/// <summary>Keys are shown once; only their SHA-256 is kept (the key is 32 random bytes, so no slow hash is needed).</summary>
public sealed class ApiKeys(FollowupDb db)
{
    static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public (long Id, string Key) Create(string name, long? by, DateTimeOffset now)
    {
        var key = "apmia_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO api_keys(name, key_hash, created_at, created_by) VALUES($n, $h, $at, $by) RETURNING id";
        q.Parameters.AddWithValue("$n", name); q.Parameters.AddWithValue("$h", Hash(key));
        q.Parameters.AddWithValue("$at", FollowupDb.Stamp(now)); q.Parameters.AddWithValue("$by", (object?)by ?? DBNull.Value);
        return ((long)q.ExecuteScalar()!, key);
    }

    /// <summary>The id of a working key, or null. Notes when it was last used, at most once a minute.</summary>
    public long? Find(string key, DateTimeOffset now)
    {
        if (key.Length is 0 or > 200) return null;
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT id, last_used FROM api_keys WHERE key_hash = $h AND removed = 0";
        q.Parameters.AddWithValue("$h", Hash(key));
        long id; string? used;
        using (var r = q.ExecuteReader())
        {
            if (!r.Read()) return null;
            id = r.GetInt64(0); used = r.IsDBNull(1) ? null : r.GetString(1);
        }
        if (used is null || now - Time(used) >= TimeSpan.FromMinutes(1))
        {
            using var u = c.CreateCommand(); u.CommandText = "UPDATE api_keys SET last_used = $at WHERE id = $id";
            u.Parameters.AddWithValue("$at", FollowupDb.Stamp(now)); u.Parameters.AddWithValue("$id", id);
            u.ExecuteNonQuery();
        }
        return id;
    }

    public IReadOnlyList<ApiKeyRow> List()
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "SELECT id, name, created_at, last_used FROM api_keys WHERE removed = 0 ORDER BY id";
        using var r = q.ExecuteReader();
        var all = new List<ApiKeyRow>();
        while (r.Read()) all.Add(new(r.GetInt64(0), r.GetString(1), Time(r.GetString(2)), r.IsDBNull(3) ? null : Time(r.GetString(3))));
        return all;
    }

    public bool Remove(long id)
    {
        using var c = db.Open(); using var q = c.CreateCommand();
        q.CommandText = "UPDATE api_keys SET removed = 1 WHERE id = $id AND removed = 0";
        q.Parameters.AddWithValue("$id", id);
        return q.ExecuteNonQuery() == 1;
    }

    static DateTimeOffset Time(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}

/// <summary>60 calls in any minute per key. ponytail: in memory, so a restart starts the count again.</summary>
public sealed class ApiLimit
{
    public const int PerMinute = 60;
    static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    readonly Dictionary<long, Queue<DateTimeOffset>> calls = [];

    /// <returns>0 when the call may go on (and is counted), else the seconds to wait.</returns>
    public int Wait(long key, DateTimeOffset now)
    {
        lock (calls)
        {
            if (!calls.TryGetValue(key, out var q)) calls[key] = q = new();
            while (q.Count > 0 && now - q.Peek() >= Window) q.Dequeue();
            if (q.Count >= PerMinute) return Math.Max(1, (int)Math.Ceiling((q.Peek() + Window - now).TotalSeconds));
            q.Enqueue(now);
            return 0;
        }
    }
}

public sealed record ApiAnswer(int Status, object Body)
{
    public static ApiAnswer Error(int status, string code, string message) => new(status, new { error = new { code, message } });
}

public sealed record ApiRange(DateTimeOffset Since, DateTimeOffset Until, int Page, int PageSize);

public sealed record ApiKeyRequest(string? Name);

public static class DataApi
{
    const int MaxPageSize = 1000;
    static readonly TimeSpan MaxRange = TimeSpan.FromDays(7);
    static readonly TimeSpan Ist = TimeSpan.FromMinutes(330);
    static string? At(DateTimeOffset? t) => t?.ToOffset(Ist).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
    static string? Text(string s) => s.Length == 0 ? null : s;
    static string Word(Status s) => s.ToString().ToLowerInvariant();
    static ApiAnswer BadRequest(string message) => ApiAnswer.Error(400, "bad_request", message);

    static (int Page, int Size, ApiAnswer? Error) Paging(IReadOnlyDictionary<string, string> q)
    {
        int page = 1, size = MaxPageSize;
        if (q.TryGetValue("page", out var p) && (!int.TryParse(p, out page) || page < 1)) return (0, 0, BadRequest("page must be a number from 1."));
        if (q.TryGetValue("pageSize", out var z) && (!int.TryParse(z, out size) || size < 1 || size > MaxPageSize)) return (0, 0, BadRequest($"pageSize must be 1 to {MaxPageSize}."));
        return (page, size, null);
    }

    static IEnumerable<T> Slice<T>(IEnumerable<T> all, int page, int size) => all.Skip((int)Math.Min((long)(page - 1) * size, int.MaxValue)).Take(size);

    public static ApiAnswer List(AppState s, IReadOnlyDictionary<string, string> q, DateTimeOffset now)
    {
        var (page, size, error) = Paging(q);
        if (error is not null) return error;
        Status? tn = null, apm = null;
        foreach (var server in new[] { "tn", "apm" })
            if (q.TryGetValue(server, out var v) && v.Length > 0)
            {
                if (v.ToLowerInvariant() is not ("active" or "inactive" or "unknown")) return BadRequest(server + " must be active, inactive or unknown.");
                if (server == "tn") tn = Enum.Parse<Status>(v, true); else apm = Enum.Parse<Status>(v, true);
            }
        var category = q.GetValueOrDefault("category", "").ToUpperInvariant();
        if (category.Length > 0 && !Categories.All.Any(c => c.Code == category)) return BadRequest("Unknown category.");
        var franchisee = q.GetValueOrDefault("franchisee", "");
        var rto = q.GetValueOrDefault("rto", "");
        var found = s.Devices
            .Where(d => franchisee.Length == 0 || d.Franchisee.Equals(franchisee, StringComparison.OrdinalIgnoreCase))
            .Where(d => rto.Length == 0 || d.Rto.Equals(rto, StringComparison.OrdinalIgnoreCase))
            .Select(d => (Device: d, State: s.StateOf(d)))
            .Where(x => (tn is null || x.State.Tn.Confirmed == tn) && (apm is null || x.State.Apm.Confirmed == apm))
            .Where(x => category.Length == 0 || Api.HasCat(s, x.State, category))
            .OrderBy(x => x.Device.Imei, StringComparer.Ordinal).ToList();
        return new(200, new { generatedAt = At(now), page, pageSize = size, total = found.Count, devices = Slice(found, page, size).Select(x => Row(s, x.Device)).ToList() });
    }

    public static ApiAnswer One(AppState s, string imei, DateTimeOffset now) =>
        Imports.IsImei(imei) && s.Devices.FirstOrDefault(d => d.Imei == imei) is { } d ? new(200, Row(s, d)) : ApiAnswer.Error(404, "not_found", "No such device.");

    static object Row(AppState s, Device d)
    {
        var st = s.StateOf(d);
        var i = s.Latest(d.Imei);
        object Server(ServerState x) => new { status = Word(x.Confirmed), since = At(x.Since), lastDataAt = At(x.LastDataAt), lastCheckedAt = At(x.LastCheckedAt) };
        return new
        {
            imei = d.Imei, vehicle = Text(d.Vehicle), chassis = Text(d.Chassis), rto = Text(d.Rto), vehicleClass = Text(d.Class), franchisee = Text(d.Franchisee),
            untagged = d.Untagged, notOnTn = d.OffTn || s.NotOnTn.ContainsKey(d.Imei),
            tn = Server(st.Tn), apm = Server(st.Apm),
            categories = Api.CategoriesNow(s, d.Imei).Select(c => new { code = c.Code, since = At(c.Since) }).ToList(),
            health = i is null ? null : (object)new
            {
                readAt = At(i.At), mainVolts = i.MainVolts, batteryVolts = i.BatteryVolts, gsmSignal = i.Csq,
                gpsFix = i.GpsFix, ignition = i.Ignition, speed = i.Speed, sim = i.Sim, firmware = i.Firmware
            }
        };
    }

    public static (ApiRange Range, ApiAnswer? Error) Range(IReadOnlyDictionary<string, string> q, DateTimeOffset now)
    {
        var none = new ApiRange(default, default, 1, 1);
        var (page, size, error) = Paging(q);
        if (error is not null) return (none, error);
        bool Parse(string name, out DateTimeOffset t) =>
            DateTimeOffset.TryParseExact(q.GetValueOrDefault(name, ""), ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t);
        if (!Parse("since", out var since)) return (none, BadRequest("since is needed, as an ISO time such as 2026-12-31T00:00:00Z."));
        var until = now;
        if (q.ContainsKey("until") && !Parse("until", out until)) return (none, BadRequest("until must be an ISO time."));
        if (until < since) return (none, BadRequest("until is before since."));
        if (until - since > MaxRange) return (none, BadRequest("At most 7 days in one call."));
        return (new(since, until, page, size), null);
    }

    public static ApiAnswer Changes(IEnumerable<MonitorEvent> events, ApiRange r)
    {
        var found = events.Where(e => e.ConfirmedAt > r.Since && e.ConfirmedAt <= r.Until).OrderBy(e => e.ConfirmedAt).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
        return new(200, new
        {
            since = At(r.Since), until = At(r.Until), page = r.Page, pageSize = r.PageSize, total = found.Count,
            changes = Slice(found, r.Page, r.PageSize).Select(e => new
            { id = e.Id, imei = e.Imei, vehicle = Text(e.Vehicle), server = e.Server.ToString().ToLowerInvariant(), status = Word(e.Direction), lastDataAt = At(e.LastDataAt), confirmedAt = At(e.ConfirmedAt) }).ToList()
        });
    }
}

public static partial class Api
{
    /// <summary>A device's confirmed categories, as the pages show them.</summary>
    internal static IEnumerable<(string Code, DateTimeOffset? Since)> CategoriesNow(AppState s, string imei)
    {
        foreach (var c in Cats(s, imei))
        {
            var j = JsonSerializer.SerializeToElement(c);
            if (j.GetProperty("pending").GetBoolean()) continue;
            var since = j.GetProperty("Since");
            yield return (j.GetProperty("Code").GetString()!, since.ValueKind == JsonValueKind.Null ? null : since.GetDateTimeOffset());
        }
    }

    public static void MapDataApi(WebApplication app)
    {
        var store = app.Services.GetRequiredService<StateStore>();
        var journal = app.Services.GetRequiredService<JournalStore>();
        var keys = app.Services.GetRequiredService<ApiKeys>();
        var audit = app.Services.GetRequiredService<Audit>();
        var limit = new ApiLimit();

        static Dictionary<string, string> Query(HttpRequest r) => r.Query.ToDictionary(x => x.Key, x => x.Value.ToString());

        // The key check and the limit, then the answer in the API's own form, whatever goes wrong.
        async Task<IResult> Call(HttpContext ctx, Func<Task<ApiAnswer>> answer)
        {
            var now = DateTimeOffset.UtcNow;
            ApiAnswer a;
            try
            {
                if (keys.Find(ctx.Request.Headers["X-API-Key"].ToString(), now) is not { } id) a = ApiAnswer.Error(401, "bad_key", "API key missing, wrong or cancelled.");
                else if (limit.Wait(id, now) is var wait and > 0)
                {
                    ctx.Response.Headers.RetryAfter = wait.ToString(CultureInfo.InvariantCulture);
                    a = ApiAnswer.Error(429, "rate_limited", $"Too many calls. Try again in {wait} seconds.");
                }
                else a = await answer();
            }
            catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or JsonException)
            {
                app.Logger.LogWarning("Data API call failed: {Type}", e.GetType().Name);
                a = ApiAnswer.Error(500, "server_error", "The data could not be read. Try again later.");
            }
            return Results.Json(a.Body, statusCode: a.Status);
        }

        app.MapGet("/api/v1/devices", (HttpRequest req) => Call(req.HttpContext, () => Task.FromResult(DataApi.List(store.Read(), Query(req), DateTimeOffset.UtcNow))));
        app.MapGet("/api/v1/devices/{imei}", (string imei, HttpContext ctx) => Call(ctx, () => Task.FromResult(DataApi.One(store.Read(), imei, DateTimeOffset.UtcNow))));
        app.MapGet("/api/v1/changes", (HttpRequest req) => Call(req.HttpContext, async () =>
        {
            var (range, error) = DataApi.Range(Query(req), DateTimeOffset.UtcNow);
            if (error is not null) return error;
            var events = await journal.ReadEventsAsync(JournalStore.IstDay(range.Since), JournalStore.IstDay(range.Until), req.HttpContext.RequestAborted);
            return DataApi.Changes(events, range);
        }));

        // Keys are made and cancelled by an admin on the monitoring PC only (these three are not on the relay's list).
        app.MapGet("/api/apikeys", () => keys.List());
        app.MapPost("/api/apikeys", (ApiKeyRequest body, HttpContext ctx) =>
        {
            var name = body.Name?.Trim() ?? "";
            if (name.Length is 0 or > 60) return Results.BadRequest(new { error = "Give the key a name of up to 60 characters." });
            var by = (ctx.Items["session"] as Session)?.UserId;
            var (id, key) = keys.Create(name, by, DateTimeOffset.UtcNow);
            audit.Write(by, "api-key-created", null, $"{id} {name}");
            return Results.Ok(new { id, name, key });
        });
        app.MapPost("/api/apikeys/{id:long}/remove", (long id, HttpContext ctx) =>
        {
            if (!keys.Remove(id)) return Results.NotFound(new { error = "No such key." });
            audit.Write((ctx.Items["session"] as Session)?.UserId, "api-key-cancelled", null, id.ToString(CultureInfo.InvariantCulture));
            return Results.Ok(new { removed = true });
        });
    }
}
