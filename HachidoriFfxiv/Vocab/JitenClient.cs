using System.Net;

namespace HachidoriFfxiv.Vocab;

/// <summary>Matches Jiten.Core.Data.KnownState values returned by api.jiten.moe.</summary>
public enum JitenKnownState
{
    New = 0,
    Young = 1,
    Mature = 2,
    Blacklisted = 3,
    Due = 4,
    Mastered = 5,
    Redundant = 6,
    Suspended = 7,
}

public sealed record JitenToken(int WordId, byte ReadingIndex, int Start, int End, int Length);

public sealed record JitenVocab(
    int WordId,
    byte ReadingIndex,
    string Spelling,
    string Reading,
    int FrequencyRank,
    JitenKnownState[] KnownStates,
    bool IsLeech,
    string[] PartsOfSpeech);

public sealed record JitenParseBatchResult(
    IReadOnlyList<IReadOnlyList<JitenToken>> Tokens,
    IReadOnlyDictionary<(int WordId, byte ReadingIndex), JitenVocab> Vocabulary,
    string? ParseVersion);

/// <summary>HTTP client for the Jiten.moe Reader API (/api/reader/ping and /api/reader/parse).</summary>
public sealed class JitenClient
{
    public const string DefaultApiUrl = "https://api.jiten.moe";

    private readonly HttpClient http;
    private readonly Func<string> getApiUrl;
    private readonly Func<string> getApiKey;
    private long rateLimitedUntilTicks;
    private string? rejectedKeyHash;

    public JitenClient(HttpClient http, Func<string> getApiUrl, Func<string> getApiKey) =>
        (this.http, this.getApiUrl, this.getApiKey) = (http, getApiUrl, getApiKey);

    public string? LastError { get; private set; }
    public bool IsRateLimited => DateTime.UtcNow.Ticks < Interlocked.Read(ref rateLimitedUntilTicks);

    public void ResetErrorState()
    {
        Interlocked.Exchange(ref rateLimitedUntilTicks, 0);
        rejectedKeyHash = null;
        LastError = null;
    }

    public bool HasApiKey => !string.IsNullOrWhiteSpace(getApiKey());

    public bool IsKeyRejected()
    {
        var key = getApiKey().Trim();
        return key.Length > 0 && string.Equals(rejectedKeyHash, HashKey(key), StringComparison.Ordinal);
    }

    public async Task<(bool Ok, string Message)> PingAsync(CancellationToken ct = default)
    {
        var key = getApiKey().Trim();
        if (key.Length == 0) return (false, "Enter your Jiten API key first (jiten.moe → Settings → API Key).");
        var url = BuildEndpoint("/api/reader/ping");
        if (url is null) return (false, "Invalid Jiten API URL.");

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            req.Headers.TryAddWithoutValidation("X-Api-Key", key);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                ResetErrorState();
                return (true, "Connected to Jiten.moe.");
            }
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                rejectedKeyHash = HashKey(key);
                LastError = "Jiten API key was rejected (HTTP 401).";
                return (false, LastError);
            }
            if ((int)resp.StatusCode == 429)
            {
                ApplyRateLimit(resp);
                LastError = "Jiten rate limit reached — retrying shortly.";
                return (false, LastError);
            }
            LastError = $"Jiten returned HTTP {(int)resp.StatusCode}.";
            return (false, LastError);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            LastError = $"Could not reach Jiten: {ex.Message}";
            return (false, LastError);
        }
    }

    public async Task<JitenParseBatchResult?> ParseBatchAsync(IReadOnlyList<string> paragraphs, CancellationToken ct = default)
    {
        if (paragraphs.Count == 0) return new([], new Dictionary<(int, byte), JitenVocab>(), null);
        var key = getApiKey().Trim();
        if (key.Length == 0 || IsKeyRejected() || IsRateLimited) return null;
        var url = BuildEndpoint("/api/reader/parse");
        if (url is null) return null;

        var payload = new JsonObject { ["text"] = new JsonArray(paragraphs.Select(static p => (JsonNode?)p).ToArray()) };
        var started = DiagnosticLog.Now();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("X-Api-Key", key);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                rejectedKeyHash = HashKey(key);
                LastError = "Jiten API key was rejected (HTTP 401). Check your key in Settings.";
                DiagnosticLog.Write("jiten", LastError, DiagLevel.Warn);
                PerfTelemetry.RecordOp("jiten.parse", PerfTelemetry.ElapsedMs(started), ok: false);
                return null;
            }
            if ((int)resp.StatusCode == 429)
            {
                ApplyRateLimit(resp);
                LastError = "Jiten rate limit reached — pausing requests briefly.";
                DiagnosticLog.Write("jiten", LastError, DiagLevel.Warn);
                PerfTelemetry.RecordOp("jiten.parse", PerfTelemetry.ElapsedMs(started), ok: false);
                return null;
            }
            if (!resp.IsSuccessStatusCode)
            {
                LastError = $"Jiten parse returned HTTP {(int)resp.StatusCode}.";
                PerfTelemetry.RecordOp("jiten.parse", PerfTelemetry.ElapsedMs(started), ok: false);
                return null;
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = ParseResponse(JsonNode.Parse(body));
            LastError = null;
            PerfTelemetry.RecordOp("jiten.parse", PerfTelemetry.ElapsedMs(started), ok: true, bytes: body.Length);
            return parsed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            LastError = $"Jiten request failed: {ex.Message}";
            PerfTelemetry.RecordOp("jiten.parse", PerfTelemetry.ElapsedMs(started), ok: false);
            DiagnosticLog.Write("jiten", LastError, DiagLevel.Debug);
            return null;
        }
    }

    public async Task<(bool Ok, string? Error)> SetVocabularyStateAsync(int wordId, byte readingIndex, string state, CancellationToken ct = default)
    {
        if (wordId <= 0 || string.IsNullOrWhiteSpace(state)) return (false, "Invalid vocabulary identifier.");
        var key = getApiKey().Trim();
        if (key.Length == 0 || IsKeyRejected() || IsRateLimited) return (false, LastError ?? "Jiten API unavailable.");
        var url = BuildEndpoint("/api/srs/set-vocabulary-state");
        if (url is null) return (false, "Invalid Jiten API URL.");

        var payload = new JsonObject
        {
            ["wordId"] = wordId,
            ["readingIndex"] = readingIndex,
            ["state"] = state,
        };
        var started = DiagnosticLog.Now();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("X-Api-Key", key);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                rejectedKeyHash = HashKey(key);
                LastError = "Jiten API key was rejected (HTTP 401). Check your key in Settings.";
                PerfTelemetry.RecordOp("jiten.state", PerfTelemetry.ElapsedMs(started), ok: false);
                return (false, LastError);
            }
            if ((int)resp.StatusCode == 429)
            {
                ApplyRateLimit(resp);
                LastError = "Jiten rate limit reached — pausing requests briefly.";
                PerfTelemetry.RecordOp("jiten.state", PerfTelemetry.ElapsedMs(started), ok: false);
                return (false, LastError);
            }
            if (!resp.IsSuccessStatusCode)
            {
                var err = $"Jiten vocabulary state update returned HTTP {(int)resp.StatusCode}.";
                DiagnosticLog.Write("jiten", err, DiagLevel.Debug);
                PerfTelemetry.RecordOp("jiten.state", PerfTelemetry.ElapsedMs(started), ok: false);
                return (false, err);
            }
            PerfTelemetry.RecordOp("jiten.state", PerfTelemetry.ElapsedMs(started), ok: true);
            return (true, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            PerfTelemetry.RecordOp("jiten.state", PerfTelemetry.ElapsedMs(started), ok: false);
            DiagnosticLog.Write("jiten", $"Jiten state update failed: {ex.Message}", DiagLevel.Debug);
            return (false, ex.Message);
        }
    }

    internal static JitenParseBatchResult ParseResponse(JsonNode? root)
    {
        var tokensOut = new List<IReadOnlyList<JitenToken>>();
        var vocabOut = new Dictionary<(int WordId, byte ReadingIndex), JitenVocab>();
        if (root is not JsonObject obj) return new(tokensOut, vocabOut, null);

        if (obj["tokens"] is JsonArray paraArr)
        {
            foreach (var pNode in paraArr)
            {
                var list = new List<JitenToken>();
                if (pNode is JsonArray tokArr)
                {
                    foreach (var tNode in tokArr)
                    {
                        if (tNode is not JsonObject t) continue;
                        var wordId = JsonUtil.Int(t["wordId"]);
                        var readingIdx = (byte)Math.Clamp(JsonUtil.Int(t["readingIndex"]), 0, 255);
                        var start = JsonUtil.Int(t["start"]);
                        var length = JsonUtil.Int(t["length"]);
                        var end = JsonUtil.Int(t["end"], start + length);
                        if (length <= 0 && end > start) length = end - start;
                        if (end <= start && length > 0) end = start + length;
                        if (wordId <= 0 || start < 0 || end <= start) continue;
                        list.Add(new JitenToken(wordId, readingIdx, start, end, end - start));
                    }
                }
                tokensOut.Add(list);
            }
        }

        if (obj["vocabulary"] is JsonArray vocabArr)
        {
            foreach (var vNode in vocabArr)
            {
                if (vNode is not JsonObject v) continue;
                var wordId = JsonUtil.Int(v["wordId"]);
                if (wordId <= 0) continue;
                var readingIdx = (byte)Math.Clamp(JsonUtil.Int(v["readingIndex"]), 0, 255);
                var spelling = JsonUtil.Str(v["spelling"]);
                var reading = JsonUtil.Str(v["reading"]);
                var freq = JsonUtil.Int(v["frequencyRank"]);
                var isLeech = JsonUtil.Bool(v["isLeech"]);
                var states = ParseKnownStates(v["knownState"] as JsonArray);
                var pos = ParseStringArray(v["partsOfSpeech"] as JsonArray);
                vocabOut[(wordId, readingIdx)] = new JitenVocab(wordId, readingIdx, spelling, reading, freq, states, isLeech, pos);
            }
        }

        return new(tokensOut, vocabOut, JsonUtil.OptStr(obj["parseVersion"]));
    }

    private static JitenKnownState[] ParseKnownStates(JsonArray? arr)
    {
        if (arr is null || arr.Count == 0) return [JitenKnownState.New];
        var list = new List<JitenKnownState>(arr.Count);
        foreach (var item in arr)
        {
            if (item is null) continue;
            if (JsonUtil.TryNumber(item, out var num))
            {
                var iv = (int)num;
                if (Enum.IsDefined(typeof(JitenKnownState), iv)) list.Add((JitenKnownState)iv);
            }
            else if (Enum.TryParse<JitenKnownState>(item.ToString(), ignoreCase: true, out var parsed))
            {
                list.Add(parsed);
            }
        }
        return list.Count == 0 ? [JitenKnownState.New] : list.ToArray();
    }

    private static string[] ParseStringArray(JsonArray? arr)
    {
        if (arr is null || arr.Count == 0) return [];
        var list = new List<string>(arr.Count);
        foreach (var item in arr)
            if (JsonUtil.Str(item) is { Length: > 0 } s) list.Add(s);
        return list.ToArray();
    }

    private void ApplyRateLimit(HttpResponseMessage resp)
    {
        var seconds = 15.0;
        if (resp.Headers.RetryAfter?.Delta is { } delta) seconds = Math.Clamp(delta.TotalSeconds, 2.0, 120.0);
        else if (resp.Headers.RetryAfter?.Date is { } date) seconds = Math.Clamp((date - DateTimeOffset.UtcNow).TotalSeconds, 2.0, 120.0);
        Interlocked.Exchange(ref rateLimitedUntilTicks, DateTime.UtcNow.AddSeconds(seconds).Ticks);
    }

    private string? BuildEndpoint(string relativePath)
    {
        var raw = (getApiUrl() ?? string.Empty).Trim().TrimEnd('/');
        if (raw.Length == 0) raw = DefaultApiUrl;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;
        return raw + relativePath;
    }

    private static string HashKey(string key) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
