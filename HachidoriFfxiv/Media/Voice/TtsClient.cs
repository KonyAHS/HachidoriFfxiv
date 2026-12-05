namespace HachidoriFfxiv.Media;

public enum TtsMode { Off, Voicevox, Custom }

/// <summary>Speech synthesis for lines the game did not voice, from a local TTS engine.</summary>
public sealed class TtsClient(Configuration config) : IDisposable
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public bool Enabled => config.TtsMode != TtsMode.Off;

    public Task<byte[]> SpeakAsync(string text, CancellationToken ct = default) => config.TtsMode switch
    {
        TtsMode.Voicevox => VoicevoxAsync(text, ct),
        TtsMode.Custom => CustomAsync(text, ct),
        _ => throw new InvalidOperationException("Text-to-speech is turned off."),
    };

    private async Task<byte[]> VoicevoxAsync(string text, CancellationToken ct)
    {
        var root = config.TtsUrl.TrimEnd('/');
        var speaker = Uri.EscapeDataString(config.TtsSpeaker.Trim() is { Length: > 0 } s ? s : "1");
        using var q = await http.PostAsync($"{root}/audio_query?text={Uri.EscapeDataString(text)}&speaker={speaker}", null, ct).ConfigureAwait(false);
        await EnsureAsync(q, "audio_query").ConfigureAwait(false);
        using var body = new StringContent(await q.Content.ReadAsStringAsync(ct).ConfigureAwait(false), Encoding.UTF8, "application/json");
        using var syn = await http.PostAsync($"{root}/synthesis?speaker={speaker}", body, ct).ConfigureAwait(false);
        await EnsureAsync(syn, "synthesis").ConfigureAwait(false);
        return await syn.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    private async Task<byte[]> CustomAsync(string text, CancellationToken ct)
    {
        var speaker = config.TtsSpeaker.Trim();
        var url = config.TtsUrl
            .Replace("{text}", Uri.EscapeDataString(text), StringComparison.Ordinal)
            .Replace("{speaker}", Uri.EscapeDataString(speaker), StringComparison.Ordinal);
        using var resp = config.TtsPost
            ? await http.PostAsync(url, new StringContent(new JsonObject { ["text"] = text, ["speaker"] = speaker }.ToJsonString(), Encoding.UTF8, "application/json"), ct).ConfigureAwait(false)
            : await http.GetAsync(url, ct).ConfigureAwait(false);
        await EnsureAsync(resp, "request").ConfigureAwait(false);
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    private static async Task EnsureAsync(HttpResponseMessage response, string step)
    {
        if (response.IsSuccessStatusCode) return;
        var detail = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        throw new HttpRequestException($"TTS {step} answered {(int)response.StatusCode}: {(detail.Length > 200 ? detail[..200] : detail)}");
    }

    public void Dispose() => http.Dispose();
}
