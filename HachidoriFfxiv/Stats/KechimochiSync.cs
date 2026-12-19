using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace HachidoriFfxiv.Stats;

public sealed record KechimochiSyncSettings(bool Enabled, string Url, string Title, string ActivityType);
public sealed record KechimochiDayTotal(string DayKey, int Characters, int Lines, double ActiveSeconds, int CardsMined);
public sealed record KechimochiRemoteLog(long Id, string Date, int DurationMinutes, int Characters, string ActivityType, string Notes);
public sealed record KechimochiLogWrite(long? Id, string Date, int DurationMinutes, int Characters, string ActivityType, string Notes);

/// <summary>
/// Keeps one Kechimochi log per logical day in step with Hachidori's daily totals.
/// Each log is owned through a <c>[Hachidori sync:machine:YYYY-MM-DD]</c> marker in its notes, so re-runs update
/// in place, every PC that plays keeps its own daily log (Kechimochi adds them up), and logs written by other
/// tools (such as GSM) on the same media are never touched. Logs carrying the v2.4.0 machine-less marker are
/// adopted by the first machine that syncs that day without already owning a log for it. A day another machine
/// already logged with identical characters and minutes is history copied along with stats.json, so it is skipped.
/// </summary>
public sealed class KechimochiSync : IDisposable
{
    public const string DefaultTitle = "ファイナルファンタジーXIV";
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly Regex Marker = new(@"^\[Hachidori sync:(?:([a-z0-9-]+):)?(\d{4}-\d{2}-\d{2})\]$", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>This machine's marker identity: its lower-cased host name.</summary>
    public static string LocalSource { get; } = SourceFor(Environment.MachineName);

    private readonly Func<IReadOnlyList<KechimochiDayTotal>> totals;
    private readonly Func<long> version;
    private readonly Func<KechimochiSyncSettings> settings;
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private long syncedVersion = -1;
    private string syncedTarget = "";

    public KechimochiSync(Func<IReadOnlyList<KechimochiDayTotal>> totals, Func<long> version, Func<KechimochiSyncSettings> settings)
    {
        (this.totals, this.version, this.settings) = (totals, version, settings);
        _ = Task.Run(() => LoopAsync(lifetime.Token));
    }

    public string LastStatus { get; private set; } = "Not synced yet.";
    public bool LastFailed { get; private set; }
    public bool Busy => gate.CurrentCount == 0;

    public static string SourceFor(string machineName)
    {
        var s = Regex.Replace(machineName.ToLowerInvariant(), "[^a-z0-9-]+", "-").Trim('-');
        return s.Length == 0 ? "pc" : s;
    }

    public static string MarkerFor(string source, string dayKey) => $"[Hachidori sync:{source}:{dayKey}]";

    /// <summary>Pure planning step: which logs to create or update so Kechimochi matches the local daily totals.</summary>
    public static List<KechimochiLogWrite> Plan(IEnumerable<KechimochiDayTotal> days, IEnumerable<KechimochiRemoteLog> remote, string activityType, string source)
    {
        var act = activityType is "Reading" ? "Reading" : "Playing";
        var owned = new Dictionary<string, KechimochiRemoteLog>(StringComparer.Ordinal);
        var legacy = new Dictionary<string, KechimochiRemoteLog>(StringComparer.Ordinal);
        var others = new List<KechimochiRemoteLog>();
        foreach (var log in remote)
        {
            if (Marker.Match(log.Notes ?? "") is not { Success: true } m) continue;
            if (!m.Groups[1].Success) legacy.TryAdd(m.Groups[2].Value, log);
            else if (m.Groups[1].Value == source) owned.TryAdd(m.Groups[2].Value, log);
            else others.Add(log);
        }

        var writes = new List<KechimochiLogWrite>();
        foreach (var d in days.Where(d => d.Characters > 0 || d.Lines > 0).OrderBy(d => d.DayKey, StringComparer.Ordinal))
        {
            var minutes = Math.Max(1, (int)Math.Round(d.ActiveSeconds / 60.0));
            var summary = d.CardsMined > 0 ? $"{d.Lines} lines, {d.CardsMined} cards mined" : $"{d.Lines} lines";
            var notes = summary + "\n" + MarkerFor(source, d.DayKey);
            if (owned.TryGetValue(d.DayKey, out var existing) || legacy.TryGetValue(d.DayKey, out existing))
            {
                if (existing.DurationMinutes != minutes || existing.Characters != d.Characters || existing.ActivityType != act || existing.Notes != notes)
                    writes.Add(new(existing.Id, d.DayKey, minutes, d.Characters, act, notes));
            }
            else if (!others.Any(o => o.Date == d.DayKey && o.Characters == d.Characters && o.DurationMinutes == minutes))
                writes.Add(new(null, d.DayKey, minutes, d.Characters, act, notes));
        }
        return writes;
    }

    public Task SyncNowAsync() => SyncAsync(force: true, lifetime.Token);

    private async Task LoopAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            await SyncAsync(force: false, ct).ConfigureAwait(false);
            try { await Task.Delay(Interval, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task SyncAsync(bool force, CancellationToken ct)
    {
        var s = settings();
        if (!s.Enabled && !force) return;
        if (JsonUtil.NormalizeHttpUrl(s.Url) is not { } baseUrl) { (LastStatus, LastFailed) = ("Kechimochi URL must be a valid http:// or https:// address.", true); return; }
        var title = string.IsNullOrWhiteSpace(s.Title) ? DefaultTitle : s.Title.Trim();
        var target = baseUrl + "\n" + title + "\n" + s.ActivityType;
        var current = version();
        if (!force && current == syncedVersion && target == syncedTarget) return;
        if (!await gate.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            var mediaId = await FindOrCreateMediaAsync(baseUrl, title, ct).ConfigureAwait(false);
            var remote = await GetLogsAsync(baseUrl, mediaId, ct).ConfigureAwait(false);
            var writes = Plan(totals(), remote, s.ActivityType, LocalSource);
            foreach (var w in writes)
            {
                var body = new JsonObject { ["id"] = w.Id, ["media_id"] = mediaId, ["duration_minutes"] = w.DurationMinutes, ["characters"] = w.Characters, ["date"] = w.Date, ["activity_type"] = w.ActivityType, ["notes"] = w.Notes };
                await SendAsync(w.Id is { } id ? HttpMethod.Put : HttpMethod.Post, $"{baseUrl}/api/logs" + (w.Id is { } i ? $"/{i}" : ""), body, ct).ConfigureAwait(false);
            }
            (syncedVersion, syncedTarget) = (current, target);
            (LastStatus, LastFailed) = ($"Synced {DateTime.Now:HH:mm}: {writes.Count} day(s) updated in Kechimochi.", false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { (LastStatus, LastFailed) = ($"Kechimochi sync failed: {ex.Message}", true); }
        finally { gate.Release(); }
    }

    private async Task<long> FindOrCreateMediaAsync(string baseUrl, string title, CancellationToken ct)
    {
        var media = await SendAsync(HttpMethod.Get, $"{baseUrl}/api/media", null, ct).ConfigureAwait(false) as JsonArray ?? [];
        var match = media.OfType<JsonObject>().Where(m => (string?)m["title"] == title).OrderBy(m => string.IsNullOrEmpty((string?)m["variant"]) ? 0 : 1).FirstOrDefault();
        if (match?["id"]?.GetValue<long>() is { } id) return id;
        var created = await SendAsync(HttpMethod.Post, $"{baseUrl}/api/media", new JsonObject
        {
            ["id"] = null, ["uid"] = null, ["title"] = title, ["variant"] = "", ["default_activity_type"] = "Playing", ["status"] = "Active",
            ["language"] = "Japanese", ["description"] = "", ["cover_image"] = "", ["extra_data"] = "{}", ["content_type"] = "Videogame", ["tracking_status"] = "Ongoing",
        }, ct).ConfigureAwait(false);
        return created?.GetValue<long>() ?? throw new InvalidOperationException("Kechimochi did not return the new media ID.");
    }

    private async Task<List<KechimochiRemoteLog>> GetLogsAsync(string baseUrl, long mediaId, CancellationToken ct)
    {
        var logs = await SendAsync(HttpMethod.Get, $"{baseUrl}/api/logs/media/{mediaId}", null, ct).ConfigureAwait(false) as JsonArray ?? [];
        return logs.OfType<JsonObject>().Select(l => new KechimochiRemoteLog(
            l["id"]?.GetValue<long>() ?? 0, (string?)l["date"] ?? "", l["duration_minutes"]?.GetValue<int>() ?? 0,
            l["characters"]?.GetValue<int>() ?? 0, (string?)l["activity_type"] ?? "", (string?)l["notes"] ?? "")).Where(l => l.Id > 0).ToList();
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string url, JsonNode? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Add("X-Kechimochi-API", "1");
        req.Headers.Accept.ParseAdd("application/json");
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"{method} {new Uri(url).AbsolutePath} returned {(int)resp.StatusCode}: {(text.Length > 200 ? text[..200] : text)}");
        try { return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text); }
        catch (JsonException) { throw new HttpRequestException($"Kechimochi returned invalid JSON from {new Uri(url).AbsolutePath}."); }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        http.Dispose();
        lifetime.Dispose();
    }
}
