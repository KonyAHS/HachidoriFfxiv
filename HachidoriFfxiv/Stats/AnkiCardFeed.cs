using System.Net;
using HachidoriFfxiv.Media;

namespace HachidoriFfxiv.Stats;

public sealed record AnkiRecentNote(long NoteId, string Expression, string Reading, string Sentence, string ModelName, string[] Tags, bool HasAudio, bool HasImage, DateTime CreatedAtUtc);

/// <summary>Fetches recently added notes directly from Anki via AnkiConnect for the Stats page.</summary>
public sealed partial class AnkiCardFeed(AnkiConnect anki)
{
    [GeneratedRegex(@"<[^>]+>")] private static partial Regex HtmlTag();
    [GeneratedRegex(@"\[sound:[^\]]+\]", RegexOptions.IgnoreCase)] private static partial Regex SoundTag();
    [GeneratedRegex(@"<img\b", RegexOptions.IgnoreCase)] private static partial Regex ImgTag();
    [GeneratedRegex(@"^(word|expression|vocab|term|front|kanji|target)", RegexOptions.IgnoreCase)] private static partial Regex WordField();
    [GeneratedRegex(@"^(reading|kana|furigana|hiragana)", RegexOptions.IgnoreCase)] private static partial Regex ReadingField();
    [GeneratedRegex(@"sentence|context|example", RegexOptions.IgnoreCase)] private static partial Regex SentenceField();
    [GeneratedRegex(@"\s+")] private static partial Regex Whitespace();

    private readonly object sync = new();
    private Task? activeRefresh;

    public IReadOnlyList<AnkiRecentNote> Notes { get; private set; } = [];
    public int AddedLast7Days { get; private set; }
    public int AddedLast30Days { get; private set; }
    public DateTime? LastRefreshedUtc { get; private set; }
    public string? Error { get; private set; }
    public bool Loading => activeRefresh is { IsCompleted: false };

    public void RefreshIfStale(TimeSpan maxAge) { if (!Loading && (LastRefreshedUtc is not { } last || DateTime.UtcNow - last >= maxAge)) Refresh(); }
    public void Refresh() { lock (sync) if (activeRefresh is not { IsCompleted: false }) activeRefresh = RefreshAsync(); }

    public void BrowseNote(long noteId)
    {
        if (noteId <= 0) return;
        _ = Task.Run(async () => { try { await anki.InvokeAsync("guiBrowse", new() { ["query"] = $"nid:{noteId}" }).ConfigureAwait(false); } catch (Exception ex) { Error = ex.Message; } });
    }

    private async Task RefreshAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var ids30 = ((await anki.InvokeAsync("findNotes", new() { ["query"] = "added:30" }, cts.Token).ConfigureAwait(false)) as JsonArray ?? []).Select(n => JsonUtil.Long(n)).Where(id => id > 0).ToList();
            var cutoff7 = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds();
            (AddedLast30Days, AddedLast7Days) = (ids30.Count, ids30.Count(id => id >= cutoff7));
            var latestIds = ids30.OrderByDescending(id => id).Take(25).ToArray();
            if (latestIds.Length == 0) { Notes = []; Error = null; LastRefreshedUtc = DateTime.UtcNow; return; }

            var info = await anki.InvokeAsync("notesInfo", new() { ["notes"] = new JsonArray(latestIds.Select(id => (JsonNode?)id).ToArray()) }, cts.Token).ConfigureAwait(false);
            Notes = (info as JsonArray ?? []).OfType<JsonObject>().Select(ParseNote).OfType<AnkiRecentNote>().OrderByDescending(n => n.NoteId).ToList();
            (Error, LastRefreshedUtc) = (null, DateTime.UtcNow);
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    internal static AnkiRecentNote? ParseNote(JsonObject item)
    {
        var noteId = JsonUtil.Long(item["noteId"]);
        if (noteId <= 0 || item["fields"] is not JsonObject { Count: > 0 } fieldsObj) return null;
        var ordered = fieldsObj.Select(kv => (Name: kv.Key, Order: JsonUtil.Int(kv.Value?["order"]), Raw: kv.Value?["value"]?.ToString() ?? "")).OrderBy(f => f.Order).ToList();
        var exprField = ordered.FirstOrDefault(f => WordField().IsMatch(f.Name) && Clean(f.Raw).Length > 0);
        if (string.IsNullOrEmpty(exprField.Name)) exprField = ordered.FirstOrDefault(f => Clean(f.Raw).Length > 0);
        var expr = Clean(exprField.Raw);
        if (expr.Length == 0) return null;

        var readField = ordered.FirstOrDefault(f => f.Name != exprField.Name && ReadingField().IsMatch(f.Name) && Clean(f.Raw).Length > 0);
        var sentField = ordered.FirstOrDefault(f => f.Name != exprField.Name && SentenceField().IsMatch(f.Name)
            && !f.Name.Contains("Audio", StringComparison.OrdinalIgnoreCase) && !f.Name.Contains("Translation", StringComparison.OrdinalIgnoreCase) && Clean(f.Raw).Length > 0);
        DateTime created;
        try { created = DateTimeOffset.FromUnixTimeMilliseconds(noteId).UtcDateTime; } catch { created = DateTime.UtcNow; }
        var tags = (item["tags"] as JsonArray)?.Select(t => t?.ToString() ?? "").Where(t => t.Length > 0).ToArray() ?? [];
        return new(noteId, Truncate(expr, 40), Truncate(Clean(readField.Raw), 40), Truncate(Clean(sentField.Raw), 140),
            item["modelName"]?.ToString() ?? "", tags, ordered.Any(f => SoundTag().IsMatch(f.Raw)), ordered.Any(f => ImgTag().IsMatch(f.Raw)), created);
    }

    private static string Clean(string html) => string.IsNullOrWhiteSpace(html) ? "" : Whitespace().Replace(WebUtility.HtmlDecode(HtmlTag().Replace(SoundTag().Replace(html, ""), " ")), " ").Trim();
    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
