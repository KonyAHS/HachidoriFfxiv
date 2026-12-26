using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;

namespace HachidoriFfxiv.WebView;

public readonly record struct WebBridgeOptions
{
    public WebBridgeOptions() { }
    public float PopupWidth { get; init; } = 480f;
    public float PopupMaxHeight { get; init; } = 460f;
    public float PopupFontSize { get; init; } = 18f;
    public float PopupBackgroundAlpha { get; init; } = 0.97f;
    public float HideDelaySeconds { get; init; } = 0.25f;
    public bool AutoHideRootPopup { get; init; } = true;
    public int MaxPopupDepth { get; init; } = 4;
    public bool ScanOnlyJapanese { get; init; } = true;
    public bool UsePersonalDictionary { get; init; } = true;
    public bool ShowLookupCounts { get; init; } = true;
    public bool HonourDefinitionBlur { get; init; } = true;
    public bool AutoPlayAudio { get; init; } = false;
    public float AudioVolume { get; init; } = 0.8f;
    public bool FollowHachidoriOpacity { get; init; } = true;
    public bool ApplyHachidoriCustomCss { get; init; } = true;
    public string HachidoriThemeOverride { get; init; } = string.Empty;
    public string HachidoriVariantOverride { get; init; } = string.Empty;
    public string ExtraPopupCss { get; init; } = string.Empty;
    public string AnkiTemplateId { get; init; } = string.Empty;
    public bool CaptureScreenshot { get; init; } = true;
}

public interface IHachidoriWebBackend
{
    JsonObject Snapshot { get; }
    bool CanCaptureScreenshot { get; }
    bool CanAttachMedia { get; }
    bool NpcPicturesAvailable { get; }

    Task<JsonObject> SendRuntimeMessageAsync(string target, string type, JsonObject message, CancellationToken ct);
    Task<JsonObject[]> PreflightAnkiBatchAsync(IReadOnlyList<JsonObject> requests, CancellationToken ct) =>
        Task.WhenAll(requests.Select(async reqObj =>
        {
            var single = new JsonObject { ["target"] = "hachidori-anki", ["type"] = "hd_anki_preflight", ["request"] = reqObj.DeepClone() };
            try { return await SendRuntimeMessageAsync("hachidori-anki", "hd_anki_preflight", single, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { return new JsonObject { ["state"] = "error", ["canAdd"] = false, ["error"] = ex.Message }; }
        }));
    Task<ScreenshotMedia?> CaptureScreenshotAsync(long? lineId, string? sentence, CancellationToken ct);
    Task<JsonObject> SubmitAnkiAsync(JsonObject request, ScreenshotMedia? screenshot, CancellationToken ct);
    Task<string?> AttachPostMineMediaAsync(long noteId, string sentence, string? screenshotFilename, long? lineId, CancellationToken ct);
    void RecordLookup(JsonObject lookupReply);
    void RecordMinedCard(long noteId, JsonObject miningRequest, string sentence, bool hasScreenshot);
}

/// <summary>Routes Hachidori Web RPCs between WebView2 and <see cref="IHachidoriWebBackend"/> with FFXIV media hooks.</summary>
public sealed class HachidoriWebBridge(Func<WebBridgeOptions> getOptions, IHachidoriWebBackend backend)
{
    private const int MaxCachedLookups = 8, MaxPendingScreenshots = 8;
    private static readonly TimeSpan ScreenshotLifetime = TimeSpan.FromMinutes(5), BrowseWait = TimeSpan.FromSeconds(8);
    private readonly Dictionary<string, (ScreenshotMedia Media, long At)> pendingScreenshots = new(StringComparer.Ordinal);
    private readonly PendingAttachments attachments = new();
    private readonly object projectionLock = new(), preflightGate = new(), miningContextLock = new();
    private readonly List<JsonArray> recentLookupResults = [];
    private (string Sentence, int CharIndex, long? LineId)? activeLookupContext;
    private CancellationTokenSource? activePreflightCts;
    private string? lastProjectedOptionsJson;
    private int lastProjectedRevision;

    public PopupNetworkPolicy Network { get; } = new();
    public Func<bool>? NpcPicturesAvailable => () => backend.NpcPicturesAvailable;
    public Func<bool>? VocabKnownAvailable { get; set; }
    public Func<bool>? VocabIgnoreAvailable { get; set; }
    public Func<bool>? SyncKnownToJiten { get; set; }
    public Func<bool>? SyncIgnoreToJiten { get; set; }
    public Func<IReadOnlyList<string>>? GetKnownWords { get; set; }
    public Func<IReadOnlyList<string>>? GetIgnoredWords { get; set; }
    public float AudioVolume => getOptions().AudioVolume;
    public Action<string, string>? OnNpcCaptureRequested { get; set; }
    public Action<string, string>? OnMarkKnownRequested { get; set; }
    public Action<string, string>? OnIgnoreWordRequested { get; set; }
    public Action<string>? OnOpenExternalUrl { get; set; }
    public Action<string>? OnOpenSettings { get; set; }

    /// <summary>Reports what happened after the popup already answered: media added in the background, or a failed save.</summary>
    public Action<string, double>? OnMiningNotice { get; set; }

    public void SetActiveLookupContext(string sentence, int charIndex, long? lineId = null)
    {
        lock (miningContextLock)
            activeLookupContext = string.IsNullOrEmpty(sentence) ? null : (sentence, Math.Clamp(charIndex, 0, sentence.Length), lineId);
    }

    public void ClearActiveLookupContext() { lock (miningContextLock) activeLookupContext = null; }
    public void InvalidateProjection() { lock (projectionLock) lastProjectedOptionsJson = null; }

    public static (string Sentence, int CharIndex, int TokenLength) NormalizeLookupContext(string sentence, int charIndex, int tokenLength = 1)
    {
        if (string.IsNullOrEmpty(sentence)) return ("", 0, 1);
        int rawStart = Math.Clamp(charIndex, 0, sentence.Length);
        int rawEnd = Math.Clamp(rawStart + Math.Max(1, tokenLength), rawStart, sentence.Length);
        var sb = new StringBuilder(sentence.Length);
        var map = new int[sentence.Length + 1];

        for (var i = 0; i < sentence.Length; i++)
        {
            map[i] = sb.Length;
            var c = sentence[i];
            if (c == '\u200B') continue;
            if (c is '\r' or '\n')
            {
                int j = i, breaks = 0;
                while (j < sentence.Length && sentence[j] is '\r' or '\n')
                {
                    j += sentence[j] == '\r' && j + 1 < sentence.Length && sentence[j + 1] == '\n' ? 2 : 1;
                    breaks++;
                }
                for (var k = i; k < j; k++) map[k] = sb.Length;
                if (breaks >= 2 && sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
                i = j - 1;
                continue;
            }
            sb.Append(c);
        }
        map[sentence.Length] = sb.Length;

        var joined = sb.ToString();
        int trimStart = 0, trimEnd = joined.Length;
        while (trimStart < trimEnd && char.IsWhiteSpace(joined[trimStart])) trimStart++;
        while (trimEnd > trimStart && char.IsWhiteSpace(joined[trimEnd - 1])) trimEnd--;
        var normalized = joined[trimStart..trimEnd];
        int mappedStart = Math.Clamp(map[rawStart] - trimStart, 0, normalized.Length);
        int mappedEnd = Math.Clamp(map[rawEnd] - trimStart, mappedStart, normalized.Length);
        return (normalized, mappedStart, Math.Max(1, mappedEnd - mappedStart));
    }

    public void CancelPendingPreflights()
    {
        CancellationTokenSource? old;
        lock (preflightGate) { old = activePreflightCts; activePreflightCts = null; }
        if (old is not null) { try { old.Cancel(); } catch { } old.Dispose(); }
    }

    public JsonObject BuildProjectedSnapshot(JsonObject? sourceSnapshot = null)
    {
        var opts = getOptions();
        var snapshot = (JsonObject)(sourceSnapshot ?? backend.Snapshot).DeepClone();
        var options = snapshot["options"] as JsonObject ?? new JsonObject();
        snapshot["options"] = options;
        var baseRev = JsonUtil.Int(options["revision"]);

        options["hoverEnabled"] = true;
        options["lookupMode"] = "hover";
        options["scanDelayMs"] = 0;
        options["popupHideDelayMs"] = opts.AutoHideRootPopup ? (int)Math.Clamp(opts.HideDelaySeconds * 1000f, 0, 10_000) : 86_400_000;
        options["popupWidthPx"] = (int)Math.Clamp(opts.PopupWidth, 260, 1400);
        options["popupHeightPx"] = (int)Math.Clamp(opts.PopupMaxHeight, 200, 1200);
        options["popupNestingMaxDepth"] = Math.Clamp(opts.MaxPopupDepth, 1, 8);
        options["onlyScanJapaneseText"] = opts.ScanOnlyJapanese;
        options["audioAutoplay"] = opts.AutoPlayAudio;
        options["audioVolume"] = (int)Math.Clamp(MathF.Round(opts.AudioVolume * 100f), 0, 100);
        if (!opts.UsePersonalDictionary) options["personalDictionaryEnabled"] = false;
        if (!opts.ShowLookupCounts) options["showLookupCounts"] = false;
        if (!opts.HonourDefinitionBlur)
            (options["definitionBlurCountEnabled"], options["definitionBlurAnkiMature"], options["definitionBlurFrequencyEnabled"]) = (false, false, false);
        if (!string.IsNullOrWhiteSpace(opts.HachidoriThemeOverride)) options["popupTheme"] = opts.HachidoriThemeOverride.Trim();
        if (!string.IsNullOrWhiteSpace(opts.HachidoriVariantOverride)) options["popupThemeVariant"] = opts.HachidoriVariantOverride.Trim();
        if (!opts.FollowHachidoriOpacity) options["popupOpacityPercent"] = (int)Math.Clamp(MathF.Round(opts.PopupBackgroundAlpha * 100f), 10, 100);

        var customCss = opts.ApplyHachidoriCustomCss ? JsonUtil.Str(options["customPopupCss"]) : "";
        if (!string.IsNullOrWhiteSpace(opts.ExtraPopupCss))
            customCss = string.IsNullOrEmpty(customCss) ? opts.ExtraPopupCss : $"{customCss}\n{opts.ExtraPopupCss}";
        options["customPopupCss"] = customCss;

        (options["anki"] as JsonObject)?.Remove("apiKey");
        foreach (var profile in (options["profiles"] as JsonArray ?? []).OfType<JsonObject>())
            ((profile["options"] as JsonObject)?["anki"] as JsonObject)?.Remove("apiKey");
        options.Remove("userScripts");
        Network.Use(options);

        if (!string.IsNullOrWhiteSpace(opts.AnkiTemplateId) && (options["anki"] as JsonObject)?["templates"] is JsonArray templates)
        {
            var idx = Enumerable.Range(0, templates.Count).FirstOrDefault(i => templates[i]?["id"]?.ToString() == opts.AnkiTemplateId, -1);
            if (idx > 0) { var chosen = templates[idx]!.DeepClone(); templates.RemoveAt(idx); templates.Insert(0, chosen); }
        }

        options["revision"] = 0;
        var canonical = options.ToJsonString();
        lock (projectionLock)
        {
            if (!string.Equals(canonical, lastProjectedOptionsJson, StringComparison.Ordinal))
            {
                lastProjectedOptionsJson = canonical;
                lastProjectedRevision = Math.Max(baseRev, lastProjectedRevision) + 1;
            }
            options["revision"] = lastProjectedRevision;
        }
        return snapshot;
    }

    public static bool IsAllowedRpc(string target, string type) => target switch
    {
        "hoshidicts-offscreen" => type is "hd_lookup" or "hd_lookup_dictionary" or "hd_kanji" or "hd_segment" or "hd_styles" or "hd_media" or "hd_status",
        "hoshidicts-worker" => type is "hd_lookup_stats_read" or "hd_lookup_stats_record" or "hd_word_status_override" or "hd_custom_append",
        "hachidori-anki" => type is "hd_anki_status" or "hd_anki_preflight" or "hd_anki_preflight_batch" or "hd_anki_view"
            or "hd_anki_maturity" or "hd_anki_word_status" or "hd_anki_browse"
            or "hd_anki_screenshot" or "hd_anki_screenshot_discard" or "hd_anki_submit",
        _ => false,
    };

    public async Task<JsonObject> HandleRpcAsync(JsonObject message, CancellationToken ct = default)
    {
        string type = JsonUtil.Str(message["type"]), target = JsonUtil.Str(message["target"]);
        var requestId = message["requestId"]?.DeepClone();
        var started = DiagnosticLog.Now();
        PerfTelemetry.Increment("webview.rpc.calls");

        if (!IsAllowedRpc(target, type))
        {
            PerfTelemetry.Increment("webview.rpc.errors");
            DiagnosticLog.Warn("webview-rpc", $"Blocked disallowed WebView RPC: {target}/{type}");
            return ErrorReply(type, requestId, $"Unsupported WebView RPC: {target}/{type}");
        }

        try
        {
            JsonObject reply;
            if (target == "hachidori-anki" && type == "hd_anki_screenshot") reply = await HandleScreenshotAsync(ct).ConfigureAwait(false);
            else if (target == "hachidori-anki" && type == "hd_anki_screenshot_discard")
            {
                if (JsonUtil.OptStr(message["token"]) is { } tok) TakeScreenshot(tok);
                reply = new JsonObject { ["ok"] = true };
            }
            else if (target == "hachidori-anki" && type == "hd_anki_submit") reply = await HandleAnkiSubmitAsync(message, ct).ConfigureAwait(false);
            else if (target == "hachidori-anki" && type == "hd_anki_preflight_batch") reply = await HandleAnkiPreflightBatchAsync(message, ct).ConfigureAwait(false);
            else if (target == "hachidori-anki" && type == "hd_anki_browse")
            {
                // Anki drops field updates for a note that is open in its browser, so let the media land first.
                var noteIds = (message["request"]?["noteIds"] as JsonArray ?? []).Select(n => JsonUtil.Long(n)).Where(static id => id > 0);
                if (!await attachments.WaitAsync(noteIds, BrowseWait).ConfigureAwait(false))
                    DiagnosticLog.Write("webview-anki", "Opening the note before its media finished.", DiagLevel.Warn);
                reply = await backend.SendRuntimeMessageAsync(target, type, message, ct).ConfigureAwait(false);
            }
            else
            {
                var forward = target == "hachidori-anki" && type == "hd_anki_preflight" ? (JsonObject)message.DeepClone() : message;
                if (target == "hachidori-anki" && type == "hd_anki_preflight" && forward["request"] is JsonObject preReq)
                    PrepareMiningRequest(preReq, getOptions());
                reply = await backend.SendRuntimeMessageAsync(target, type, forward, ct).ConfigureAwait(false);
                if (type == "hd_lookup") { CacheLookupResults(reply); backend.RecordLookup(reply); }
            }

            PerfTelemetry.RecordOp($"webview.rpc.{type}", PerfTelemetry.ElapsedMs(started), ok: true);
            var normalized = reply.Parent is null ? reply : (JsonObject)reply.DeepClone();
            normalized["type"] = $"{type}_result";
            if (requestId is not null) normalized["requestId"] = requestId;
            normalized["ok"] ??= string.IsNullOrEmpty(normalized["error"]?.ToString());
            return normalized;
        }
        catch (Exception ex)
        {
            PerfTelemetry.Increment("webview.rpc.errors");
            PerfTelemetry.RecordOp($"webview.rpc.{type}", PerfTelemetry.ElapsedMs(started), ok: false);
            DiagnosticLog.Write("webview-rpc", $"{type} failed: {ex.Message}");
            return ErrorReply(type, requestId, ex.Message);
        }
    }

    private static JsonObject ErrorReply(string type, JsonNode? requestId, string error) =>
        new() { ["ok"] = false, ["type"] = $"{type}_result", ["requestId"] = requestId, ["error"] = error };

    private async Task<JsonObject> HandleAnkiPreflightBatchAsync(JsonObject message, CancellationToken ct)
    {
        var requests = message["requests"] as JsonArray ?? [];
        var opts = getOptions();
        var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationTokenSource? previous;
        lock (preflightGate) { previous = activePreflightCts; activePreflightCts = batchCts; }
        if (previous is not null) { try { previous.Cancel(); } catch { } previous.Dispose(); }

        try
        {
            var replies = new JsonObject[requests.Count];
            var validIndices = new List<int>(requests.Count);
            var validRequests = new List<JsonObject>(requests.Count);
            for (var i = 0; i < requests.Count; i++)
            {
                if (requests[i] is not JsonObject reqObj)
                {
                    replies[i] = new JsonObject { ["state"] = "error", ["canAdd"] = false, ["error"] = "Invalid preflight request." };
                    continue;
                }
                var copy = (JsonObject)reqObj.DeepClone();
                PrepareMiningRequest(copy, opts);
                validIndices.Add(i);
                validRequests.Add(copy);
            }
            if (validRequests.Count > 0)
            {
                var batchReplies = await backend.PreflightAnkiBatchAsync(validRequests, batchCts.Token).ConfigureAwait(false);
                for (var i = 0; i < validIndices.Count && i < batchReplies.Length; i++) replies[validIndices[i]] = batchReplies[i];
            }
            var replyNodes = new JsonNode?[replies.Length];
            for (var i = 0; i < replies.Length; i++)
            {
                var r = replies[i];
                replyNodes[i] = r is null ? new JsonObject { ["state"] = "error", ["canAdd"] = false }
                    : r.Parent is null ? r : r.DeepClone();
            }
            return new JsonObject { ["ok"] = true, ["replies"] = new JsonArray(replyNodes) };
        }
        finally
        {
            lock (preflightGate) if (activePreflightCts == batchCts) activePreflightCts = null;
            batchCts.Dispose();
        }
    }

    private (string Sentence, int CharIndex, long? LineId)? SnapshotLookupContext() { lock (miningContextLock) return activeLookupContext; }

    private async Task<JsonObject> HandleScreenshotAsync(CancellationToken ct)
    {
        if (!getOptions().CaptureScreenshot || !backend.CanCaptureScreenshot)
            return new JsonObject { ["ok"] = false, ["error"] = "FFXIV screenshot capture is disabled." };
        var ctx = SnapshotLookupContext();
        var shot = await backend.CaptureScreenshotAsync(ctx?.LineId, ctx?.Sentence, ct).ConfigureAwait(false);
        if (shot is null) return new JsonObject { ["ok"] = false, ["error"] = "No game frame is available yet." };
        KeepScreenshot(shot);
        return new JsonObject { ["ok"] = true, ["token"] = shot.Token, ["filename"] = shot.Filename };
    }

    private void KeepScreenshot(ScreenshotMedia shot)
    {
        lock (pendingScreenshots)
        {
            foreach (var (stale, _) in pendingScreenshots.Where(static p => Stopwatch.GetElapsedTime(p.Value.At) > ScreenshotLifetime).ToList()) pendingScreenshots.Remove(stale);
            while (pendingScreenshots.Count >= MaxPendingScreenshots) pendingScreenshots.Remove(pendingScreenshots.MinBy(static p => p.Value.At).Key);
            pendingScreenshots[shot.Token] = (shot, Stopwatch.GetTimestamp());
        }
    }

    private ScreenshotMedia? TakeScreenshot(string token)
    {
        lock (pendingScreenshots) return pendingScreenshots.Remove(token, out var kept) ? kept.Media : null;
    }

    private async Task<JsonObject> HandleAnkiSubmitAsync(JsonObject message, CancellationToken ct)
    {
        var opts = getOptions();
        var request = message["request"] as JsonObject ?? throw new InvalidOperationException("Anki submission is missing its request payload.");
        var copy = (JsonObject)request.DeepClone();
        var ctx = SnapshotLookupContext();
        PrepareMiningRequest(copy, opts);

        var submitSentence = JsonUtil.Str(copy["sentence"]);
        var lineId = ctx is { } c && (string.IsNullOrEmpty(submitSentence) || string.Equals(c.Sentence, submitSentence, StringComparison.Ordinal)) ? c.LineId : null;
        var screenshot = JsonUtil.OptStr(copy["screenshot"]?["token"]) is { } token ? TakeScreenshot(token) : null;
        JsonObject reply;
        try
        {
            if (screenshot is null && opts.CaptureScreenshot && backend.CanCaptureScreenshot && copy["screenshot"] is JsonObject)
                screenshot = await backend.CaptureScreenshotAsync(lineId, submitSentence, ct).ConfigureAwait(false);
            reply = await backend.SubmitAnkiAsync(copy, screenshot, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The button already shows the card as saved, and the popup may be closed by now.
            OnMiningNotice?.Invoke($"Card not saved: {ex.Message}", 6);
            throw;
        }

        var state = JsonUtil.Str(reply["state"]);
        var noteId = JsonUtil.Long(reply["noteId"]);
        if (noteId <= 0 && reply["noteIds"] is JsonArray { Count: > 0 } arr) noteId = JsonUtil.Long(arr[0]);

        if (state is "added" or "updated" && noteId > 0)
        {
            try { backend.RecordMinedCard(noteId, copy, submitSentence, screenshot is not null); }
            catch (Exception ex) { DiagnosticLog.Fault("webview-anki", ex, "Could not record the mined card", DiagLevel.Info); }
            if (backend.CanAttachMedia) _ = attachments.Run(noteId, () => AttachMediaAsync(noteId, submitSentence, screenshot?.Filename, lineId));
        }
        else if (JsonUtil.OptStr(reply["error"]) is { } problem) OnMiningNotice?.Invoke(state == "uncertain" ? $"Check Anki before trying again: {problem}" : $"Card not saved: {problem}", 6);
        else if (state == "duplicate") OnMiningNotice?.Invoke("Card not saved: it is already in Anki.", 4);
        return reply;
    }

    /// <summary>Adds voice, animation and translation once the popup has its answer. The media lifetime ends it, not the popup's.</summary>
    private async Task AttachMediaAsync(long noteId, string sentence, string? screenshotFilename, long? lineId)
    {
        try
        {
            if (await backend.AttachPostMineMediaAsync(noteId, sentence, screenshotFilename, lineId, CancellationToken.None).ConfigureAwait(false) is { } summary && !string.IsNullOrWhiteSpace(summary))
                OnMiningNotice?.Invoke(summary, summary.Contains("Skipped", StringComparison.Ordinal) ? 6 : 2.5);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagnosticLog.Write("webview-anki", $"Post-mine media attachment failed: {ex.Message}");
            OnMiningNotice?.Invoke($"Card saved without its media: {ex.Message}", 6);
        }
    }

    private void CacheLookupResults(JsonObject reply)
    {
        if (reply["results"] is not JsonArray { Count: > 0 } results) return;
        var clone = (JsonArray)results.DeepClone();
        lock (miningContextLock)
        {
            recentLookupResults.Add(clone);
            if (recentLookupResults.Count > MaxCachedLookups) recentLookupResults.RemoveAt(0);
        }
    }

    private void PrepareMiningRequest(JsonObject request, WebBridgeOptions opts)
    {
        RestoreFullSentence(request);
        RestoreFullGlossaries(request);
        var unavailable = new HashSet<string>((request["captureUnavailable"] as JsonArray ?? []).Select(JsonUtil.Str).Where(s => s.Length > 0), StringComparer.Ordinal)
        {
            "sentence-audio", "gif",
        };
        if (!opts.CaptureScreenshot || !backend.CanCaptureScreenshot) unavailable.Add("screenshot");
        else unavailable.Remove("screenshot");
        request["captureUnavailable"] = new JsonArray(unavailable.Select(u => (JsonNode?)u).ToArray());
    }

    private void RestoreFullSentence(JsonObject request)
    {
        if (SnapshotLookupContext() is not { Sentence.Length: > 0 } active) return;
        var reqSentence = JsonUtil.Str(request["sentence"]);
        if (active.Sentence.Length <= reqSentence.Length) return;
        var matched = JsonUtil.Str(request["matched"]);
        if (matched.Length > 0 && (active.CharIndex + matched.Length > active.Sentence.Length
            || !active.Sentence.AsSpan(active.CharIndex, matched.Length).SequenceEqual(matched))) return;
        if (reqSentence.Length > 0)
        {
            var expectedStart = active.CharIndex - JsonUtil.Int(request["matchOffset"]);
            if (expectedStart < 0 || expectedStart + reqSentence.Length > active.Sentence.Length
                || !active.Sentence.AsSpan(expectedStart, reqSentence.Length).SequenceEqual(reqSentence)) return;
        }
        request["sentence"] = active.Sentence;
        request["matchOffset"] = active.CharIndex;
    }

    private void RestoreFullGlossaries(JsonObject request)
    {
        if (request["term"] is not JsonObject term || term["glossaries"] is not JsonArray { Count: > 0 } current) return;
        if (current.Any(g => g is JsonObject go && go["kanji"] is JsonObject)) return;
        string expr = JsonUtil.Str(term["expression"]), reading = JsonUtil.Str(term["reading"]);
        if (expr.Length == 0) return;
        var currentDicts = current.Select(g => JsonUtil.Str(g?["dictionary"])).Where(d => d.Length > 0).ToHashSet(StringComparer.Ordinal);
        if (currentDicts.Count == 0) return;

        JsonArray? matchedFull = null;
        lock (miningContextLock)
        {
            for (var i = recentLookupResults.Count - 1; i >= 0 && matchedFull is null; i--)
                foreach (var item in recentLookupResults[i])
                {
                    if (item?["term"] is not JsonObject ct || JsonUtil.Str(ct["expression"]) != expr || JsonUtil.Str(ct["reading"]) != reading) continue;
                    if (ct["glossaries"] is not JsonArray cand || cand.Count <= current.Count) continue;
                    var candDicts = cand.Select(g => JsonUtil.Str(g?["dictionary"])).Where(d => d.Length > 0).ToHashSet(StringComparer.Ordinal);
                    if (candDicts.Count > currentDicts.Count && currentDicts.IsSubsetOf(candDicts)) { matchedFull = cand; break; }
                }
        }
        if (matchedFull is null) return;
        var merged = new JsonArray();
        foreach (var g in current) merged.Add(g?.DeepClone());
        foreach (var g in matchedFull)
            if (JsonUtil.Str(g?["dictionary"]) is var d && (d.Length == 0 || !currentDicts.Contains(d))) merged.Add(g?.DeepClone());
        term["glossaries"] = merged;
    }
}
