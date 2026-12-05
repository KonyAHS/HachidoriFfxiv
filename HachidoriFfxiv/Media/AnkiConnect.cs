namespace HachidoriFfxiv.Media;

/// <summary>AnkiConnect RPC client used to attach media and manage notes.</summary>
public sealed class AnkiConnect : IDisposable
{
    private static readonly HashSet<string> ReadOnlyActions = new(StringComparer.Ordinal)
    {
        "version", "deckNames", "modelNames", "modelNamesAndIds", "modelFieldNames",
        "canAddNotesWithErrorDetail", "findNotes", "notesInfo", "cardsInfo", "guiSelectedNotes",
    };

    private readonly Func<string> url;
    private readonly Func<string?>? key;
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public AnkiConnect(Func<string> url, Func<string?>? key = null) { (this.url, this.key) = (url, key); http.DefaultRequestHeaders.ConnectionClose = true; }

    public Task<JsonNode?> InvokeAsync(string action, JsonObject? parameters = null, CancellationToken ct = default) =>
        InvokeAsync(action, parameters, ReadOnlyActions.Contains(action), ct);

    public async Task<JsonNode?> InvokeAsync(string action, JsonObject? parameters, bool retryOnTransportError, CancellationToken ct = default)
    {
        var json = BuildAction(action, parameters, key?.Invoke()).ToJsonString();
        var attempts = retryOnTransportError ? 2 : 1;
        HttpResponseMessage? response = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            try { response = await http.PostAsync(url(), content, ct).ConfigureAwait(false); break; }
            catch (HttpRequestException) when (attempt < attempts && !ct.IsCancellationRequested) { await Task.Delay(150, ct).ConfigureAwait(false); }
            catch (HttpRequestException ex) { throw new InvalidOperationException($"AnkiConnect is not reachable at {url()}. Install the AnkiConnect add-on in Anki. ({ex.Message})", ex); }
        }
        using (response!)
        {
            var reply = JsonNode.Parse(await response!.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (reply?["error"] is JsonValue err && err.ToString() is { Length: > 0 } msg) throw new InvalidOperationException($"AnkiConnect {action}: {msg}");
            return reply?["result"];
        }
    }

    private static JsonObject BuildAction(string action, JsonObject? parameters, string? apiKey, bool cloneParams = false)
    {
        var obj = new JsonObject { ["action"] = action, ["version"] = 6 };
        if (parameters is not null) obj["params"] = cloneParams ? parameters.DeepClone() : parameters;
        if (!string.IsNullOrEmpty(apiKey)) obj["key"] = apiKey;
        return obj;
    }

    public async Task<List<(JsonNode? Result, string? Error)>> MultiAsync(IReadOnlyList<(string Action, JsonObject? Params)> actions, bool readOnly = false, CancellationToken ct = default)
    {
        if (actions.Count == 0) return [];
        var apiKey = key?.Invoke();
        var items = new JsonArray(actions.Select(a => (JsonNode)BuildAction(a.Action, a.Params, apiKey, cloneParams: true)).ToArray());
        var raw = await InvokeAsync("multi", new() { ["actions"] = items }, retryOnTransportError: readOnly, ct).ConfigureAwait(false);
        if (raw is not JsonArray arr || arr.Count != actions.Count) throw new InvalidOperationException("AnkiConnect returned an invalid multi response.");
        return arr.Select(item => item is JsonObject o && o.ContainsKey("result") && o.ContainsKey("error")
            ? (o["result"]?.DeepClone(), o["error"] is JsonValue ev && ev.ToString() is { Length: > 0 } m ? m : null)
            : (item?.DeepClone(), (string?)null)).ToList();
    }

    public async Task<string> StoreMediaAsync(string filename, byte[] data, CancellationToken ct = default) =>
        (await InvokeAsync("storeMediaFile", new() { ["filename"] = filename, ["data"] = Convert.ToBase64String(data) }, ct).ConfigureAwait(false))?.ToString() is { Length: > 0 } name ? name : filename;

    public async Task DeleteMediaAsync(string filename, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filename)) return;
        try { await InvokeAsync("deleteMediaFile", new() { ["filename"] = filename }, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { DiagnosticLog.Write("anki", $"Could not delete replaced/orphaned media '{filename}': {ex.Message}"); }
    }

    public async Task<List<(string Name, string Value)>> FieldsAsync(long noteId, CancellationToken ct = default)
    {
        var fields = (await InvokeAsync("notesInfo", new() { ["notes"] = new JsonArray(noteId) }, ct).ConfigureAwait(false) as JsonArray)?.FirstOrDefault()?["fields"] as JsonObject
            ?? throw new InvalidOperationException($"Anki has no note {noteId}.");
        return fields.Select(static f => (f.Key, Order: f.Value?["order"]?.GetValue<int>() ?? 0, Value: f.Value?["value"]?.ToString() ?? ""))
            .OrderBy(static f => f.Order).Select(static f => (f.Key, f.Value)).ToList();
    }

    public async Task UpdateFieldsAsync(long noteId, IReadOnlyDictionary<string, string> fields, CancellationToken ct = default)
    {
        var reselect = false;
        try
        {
            if (await InvokeAsync("guiSelectedNotes", null, ct).ConfigureAwait(false) is JsonArray sel && sel.Any(n => n is JsonValue v && v.TryGetValue<long>(out var id) && id == noteId))
            { await InvokeAsync("guiBrowse", new() { ["query"] = "nid:1" }, ct).ConfigureAwait(false); reselect = true; }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { DiagnosticLog.Fault("anki", ex, "Could not move the Anki browser off the note before updating it", DiagLevel.Info); }

        await InvokeAsync("updateNoteFields", new() { ["note"] = new JsonObject { ["id"] = noteId, ["fields"] = new JsonObject(fields.Select(static f => KeyValuePair.Create(f.Key, (JsonNode?)f.Value))) } }, ct).ConfigureAwait(false);
        if (reselect)
            try { await InvokeAsync("guiBrowse", new() { ["query"] = $"nid:{noteId}" }, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { DiagnosticLog.Fault("anki", ex, "Could not reselect the note in the Anki browser", DiagLevel.Info); }
    }

    public void Dispose() => http.Dispose();
}

/// <summary>Which note fields receive the sentence audio and the GIF.</summary>
public static partial class MediaFields
{
    [GeneratedRegex(@"sent(ence)?[\s_\-]*audio|audio[\s_\-]*sent(ence)?|^sentaudio$|^voice(line)?$", RegexOptions.IgnoreCase)] private static partial Regex SentenceAudioRegex();
    [GeneratedRegex(@"\bgif\b|anim(ation|ated)?", RegexOptions.IgnoreCase)] private static partial Regex GifRegex();
    [GeneratedRegex(@"picture|image|screenshot|^pic$|^img$", RegexOptions.IgnoreCase)] private static partial Regex PictureRegex();

    public static string? SentenceAudioField(IReadOnlyList<(string Name, string Value)> fields, string configured) => Pick(fields, configured, static f => SentenceAudioRegex().IsMatch(f.Name));

    public static string? GifField(IReadOnlyList<(string Name, string Value)> fields, string configured, string? screenshotFile, bool replaceScreenshot)
    {
        if (Pick(fields, configured, static f => GifRegex().IsMatch(f.Name)) is { } named) return named;
        if (!replaceScreenshot) return null;
        var holding = fields.Where(f => screenshotFile is not null && f.Value.Contains(screenshotFile, StringComparison.Ordinal)).ToList();
        return holding.FirstOrDefault(static f => PictureRegex().IsMatch(f.Name)).Name ?? holding.FirstOrDefault().Name
            ?? fields.FirstOrDefault(static f => PictureRegex().IsMatch(f.Name) && f.Value.Trim().Length == 0).Name;
    }

    private static string? Pick(IReadOnlyList<(string Name, string Value)> fields, string configured, Func<(string Name, string Value), bool> match) =>
        configured.Trim() is { Length: > 0 } c ? fields.FirstOrDefault(f => string.Equals(f.Name, c, StringComparison.OrdinalIgnoreCase)).Name
            : fields.Where(match).Select(static f => f.Name).FirstOrDefault();

    public static string WithGif(string value, string gifFile, string? screenshotFile)
    {
        var image = $"<img src=\"{gifFile}\">";
        if (screenshotFile is not null && value.Contains(screenshotFile, StringComparison.Ordinal))
            return Regex.Replace(value, $"<img[^>]*{Regex.Escape(screenshotFile)}[^>]*>", image, RegexOptions.IgnoreCase);
        return value.Trim().Length == 0 ? image : $"{value}{image}";
    }
}
