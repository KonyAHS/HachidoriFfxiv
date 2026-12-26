
namespace HachidoriFfxiv.Media;

public enum TranslationProvider { Gemini, Groq, OpenAI, Ollama, LmStudio, Zai, DeepL, Codex, ClaudeCode }

[Serializable]
public sealed class AiProviderSettings
{
    public string Model { get; set; } = string.Empty;
    public string BackupModel { get; set; } = string.Empty;
    [Newtonsoft.Json.JsonConverter(typeof(SecretJsonConverter))] public string ApiKey { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string ReasoningEffort { get; set; } = string.Empty;
}

/// <summary>Translates a mined sentence with the configured provider, trying the backup model on failure.</summary>
public sealed partial class Translator(Configuration config) : IDisposable
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly object settingsGate = new();
    private readonly CancellationTokenSource lifetime = new();

    [GeneratedRegex(@"^```[a-zA-Z]*\s*|\s*```$")] private static partial Regex CodeFenceRegex();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:/@-]{0,127}$")] private static partial Regex CliModelRegex();

    public static readonly IReadOnlyDictionary<TranslationProvider, (string Model, string Url)> Defaults = new Dictionary<TranslationProvider, (string, string)>
    {
        [TranslationProvider.Gemini] = ("gemini-2.5-flash", "https://generativelanguage.googleapis.com/v1beta"),
        [TranslationProvider.Groq] = ("meta-llama/llama-4-scout-17b-16e-instruct", "https://api.groq.com/openai/v1"),
        [TranslationProvider.OpenAI] = ("gpt-4.1-mini", "https://api.openai.com/v1"),
        [TranslationProvider.Ollama] = ("gemma3", "http://localhost:11434"),
        [TranslationProvider.LmStudio] = (string.Empty, "http://localhost:1234/v1"),
        [TranslationProvider.Zai] = ("glm-4.5-flash", "https://api.z.ai/api/paas/v4"),
        [TranslationProvider.DeepL] = (string.Empty, "https://api-free.deepl.com/v2"),
        [TranslationProvider.Codex] = (string.Empty, string.Empty),
        [TranslationProvider.ClaudeCode] = ("haiku", string.Empty),
    };

    public AiProviderSettings Settings(TranslationProvider provider)
    {
        lock (settingsGate)
        {
            if (!config.AiProviders.TryGetValue(provider, out var s)) { var (m, u) = Defaults[provider]; config.AiProviders[provider] = s = new AiProviderSettings { Model = m, Url = u }; }
            return s;
        }
    }

    public async Task<string> TranslateAsync(string sentence, IReadOnlyList<string> context, string speaker, string gameTitle, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        var (token, provider) = (linked.Token, config.TranslationProvider);
        var settings = Settings(provider);
        if (provider == TranslationProvider.DeepL) return await DeepLAsync(sentence, settings, token).ConfigureAwait(false);
        var prompt = TranslationPrompt.Build(config.TranslationLanguage, config.UseCannedTranslationPrompt, config.UseCannedContextPrompt, config.CustomTranslationPrompt, config.CustomFullPrompt, config.DialogueContextLength, sentence, context, speaker, gameTitle);
        try { return Clean(await AskAsync(provider, settings, settings.Model, prompt, token).ConfigureAwait(false)); }
        catch (Exception ex) when ((ex is not OperationCanceledException || !token.IsCancellationRequested) && settings.BackupModel.Trim().Length > 0)
            { return Clean(await AskAsync(provider, settings, settings.BackupModel.Trim(), prompt, token).ConfigureAwait(false)); }
    }

    private static string Clean(string text) { text = text.Trim(); return text.StartsWith("```", StringComparison.Ordinal) ? CodeFenceRegex().Replace(text, string.Empty).Trim() : text; }

    private Task<string> AskAsync(TranslationProvider provider, AiProviderSettings s, string model, string prompt, CancellationToken ct) => provider switch
    {
        TranslationProvider.Gemini => GeminiAsync(s, model, prompt, ct),
        TranslationProvider.Codex => CodexAsync(model, prompt, ct),
        TranslationProvider.ClaudeCode => ClaudeAsync(model, prompt, ct),
        TranslationProvider.Ollama => ChatAsync(OllamaUrl(s.Url), s.ApiKey, model, s.ReasoningEffort, prompt, ct),
        _ => ChatAsync(s.Url.Trim().Length > 0 ? s.Url : Defaults[provider].Url, s.ApiKey, model, s.ReasoningEffort, prompt, ct),
    };

    private static string OllamaUrl(string url) { url = (url.Trim().Length > 0 ? url : "http://localhost:11434").TrimEnd('/'); return url.EndsWith("/v1", StringComparison.Ordinal) ? url : $"{url}/v1"; }

    internal static string ValidateApiBaseUrl(string raw, bool requireHttpsForRemote)
    {
        var trimmed = (raw ?? string.Empty).Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)
            throw new InvalidOperationException("Translation API address must be an HTTP(S) URL without embedded credentials.");
        if (requireHttpsForRemote && !uri.IsLoopback && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Remote translation API endpoints with an API key must use HTTPS.");
        return trimmed;
    }

    internal static string ValidateCliModel(string model)
    {
        var trimmed = (model ?? string.Empty).Trim();
        if (trimmed.Length > 0 && !CliModelRegex().IsMatch(trimmed)) throw new InvalidOperationException("Translation CLI model name contains unsupported characters.");
        return trimmed;
    }

    private async Task<string> GeminiAsync(AiProviderSettings s, string model, string prompt, CancellationToken ct)
    {
        var root = ValidateApiBaseUrl(s.Url.Trim().Length > 0 ? s.Url : Defaults[TranslationProvider.Gemini].Url, true);
        var (gen, lower) = (new JsonObject { ["temperature"] = config.TranslationTemperature, ["topP"] = config.TranslationTopP, ["maxOutputTokens"] = config.TranslationMaxTokens }, model.ToLowerInvariant());
        if (lower.StartsWith("gemini-2.5", StringComparison.Ordinal)) gen["thinkingConfig"] = new JsonObject { ["thinkingBudget"] = lower.Contains("-pro") ? -1 : 0 };
        else if (lower.StartsWith("gemini-3", StringComparison.Ordinal) || lower.StartsWith("gemma-4", StringComparison.Ordinal)) gen["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = lower.Contains("flash") || lower.StartsWith("gemma") ? "minimal" : "low" };

        var body = new JsonObject { ["contents"] = new JsonArray(new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = prompt }) }), ["generationConfig"] = gen };
        var reply = await PostJsonAsync($"{root}/models/{Uri.EscapeDataString(model)}:generateContent", body, ("x-goog-api-key", s.ApiKey.Trim()), ct).ConfigureAwait(false);
        var text = string.Concat((reply?["candidates"]?[0]?["content"]?["parts"] as JsonArray)?.OfType<JsonObject>().Where(static p => p["thought"]?.GetValue<bool>() != true).Select(static p => p["text"]?.ToString()) ?? []);
        return text.Length > 0 ? text : throw new InvalidOperationException("Gemini returned no text.");
    }

    private async Task<string> ChatAsync(string url, string key, string model, string reasoning, string prompt, CancellationToken ct)
    {
        var safeRoot = ValidateApiBaseUrl(url, requireHttpsForRemote: key.Trim().Length > 0);
        async Task<string> Once(string tokenField)
        {
            var body = new JsonObject { ["model"] = model, ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt }), ["temperature"] = config.TranslationTemperature, ["top_p"] = config.TranslationTopP, [tokenField] = config.TranslationMaxTokens };
            if (reasoning.Trim().Length > 0) body["reasoning_effort"] = reasoning.Trim();
            var reply = await PostJsonAsync($"{safeRoot}/chat/completions", body, key.Trim() is { Length: > 0 } k ? ("Authorization", $"Bearer {k}") : null, ct).ConfigureAwait(false);
            return reply?["choices"]?[0]?["message"]?["content"]?.ToString() is { Length: > 0 } text ? text : throw new InvalidOperationException("The model returned no text.");
        }
        try { return await Once("max_tokens").ConfigureAwait(false); }
        catch (HttpRequestException ex) when (ex.Message.Contains("max_completion_tokens", StringComparison.Ordinal)) { return await Once("max_completion_tokens").ConfigureAwait(false); }
    }

    private async Task<string> DeepLAsync(string sentence, AiProviderSettings s, CancellationToken ct)
    {
        var key = s.ApiKey.Trim();
        var root = ValidateApiBaseUrl(s.Url.Trim().Length > 0 ? s.Url : key.EndsWith(":fx", StringComparison.Ordinal) ? "https://api-free.deepl.com/v2" : "https://api.deepl.com/v2", true);
        var target = (config.DeepLTargetLanguage.Trim() is { Length: > 0 } t ? t : "EN-US").ToUpperInvariant();
        if (target == "EN") target = "EN-US";
        var reply = await PostJsonAsync($"{root}/translate", new JsonObject { ["text"] = new JsonArray(sentence), ["target_lang"] = target }, ("Authorization", $"DeepL-Auth-Key {key}"), ct).ConfigureAwait(false);
        return reply?["translations"]?[0]?["text"]?.ToString() ?? throw new InvalidOperationException("DeepL returned no translation.");
    }

    private async Task<JsonNode?> PostJsonAsync(string url, JsonObject body, (string Name, string Value)? header, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        if (header is { } h) req.Headers.Add(h.Name, h.Value);
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"{(int)resp.StatusCode}: {(text.Length > 300 ? text[..300] : text)}");
        return JsonNode.Parse(text);
    }

    private async Task<string> CodexAsync(string model, string prompt, CancellationToken ct)
    {
        const string answerFile = "answer.txt";
        var exe = Cli("codex", config.CodexPath);
        List<string> args = ["exec", "--skip-git-repo-check", "--ephemeral", "--sandbox", "read-only", "--color", "never", .. await CodexLockdown.OptionsAsync(exe, ct).ConfigureAwait(false), "-o", answerFile];
        if (ValidateCliModel(model) is { Length: > 0 } m) { args.Add("-m"); args.Add(m); }
        args.Add("-");
        try { return await RunCliAsync(exe, args, prompt, answerFile, ct).ConfigureAwait(false); }
        catch (InvalidOperationException) { CodexLockdown.Forget(exe); throw; }
    }

    private Task<string> ClaudeAsync(string model, string prompt, CancellationToken ct)
    {
        List<string> args = ["-p", "--output-format", "text", "--tools", "", "--no-session-persistence", "--strict-mcp-config"];
        if (ValidateCliModel(model) is { Length: > 0 } m) { args.Add("--model"); args.Add(m); }
        return RunCliAsync(Cli("claude", config.ClaudeCodePath), args, prompt, null, ct);
    }

    private static string Cli(string name, string configured)
    {
        var extras = new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", name + ".exe"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "OpenAI", "Codex", "bin", name + ".exe") };
        return PlatformInfo.Current.EnumerateExecutableCandidates(name, configured, extras, includeCmdAndBat: true).FirstOrDefault(File.Exists)
            ?? (PlatformInfo.Current.NormalizeHostPath(configured) is { Length: > 0 } norm ? norm : throw new FileNotFoundException($"{name} was not found. Install it or set its path in Settings → Mining."));
    }

    private static async Task<string> RunCliAsync(string exe, List<string> args, string prompt, string? answerFileName, CancellationToken ct)
    {
        if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            if (args.Any(a => a.IndexOfAny(['&', '|', '<', '>', '^', '%', '!', '\r', '\n', '"', ';', '`']) >= 0)) throw new InvalidOperationException("Refused unsafe argument for Windows batch CLI wrapper.");

        var workDir = Directory.CreateTempSubdirectory("hachidori-ffxiv-ai-").FullName;
        Process? process = null;
        try
        {
            var answerPath = answerFileName is null ? null : Path.Combine(workDir, answerFileName);
            var start = new ProcessStartInfo(exe) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workDir, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            foreach (var a in args) start.ArgumentList.Add(a);
            process = Process.Start(start) ?? throw new InvalidOperationException($"{Path.GetFileName(exe)} did not start");

            var (output, errors) = (process.StandardOutput.ReadToEndAsync(ct), process.StandardError.ReadToEndAsync(ct));
            await process.StandardInput.WriteAsync(prompt.AsMemory(), ct).ConfigureAwait(false);
            process.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(120));
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var stdout = await output.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                var last = (await errors.ConfigureAwait(false)).Trim().Split('\n').LastOrDefault(static l => l.Trim().Length > 0) ?? stdout.Trim();
                throw new InvalidOperationException($"{Path.GetFileNameWithoutExtension(exe)} exited with {process.ExitCode}: {last.Trim()}");
            }
            var text = answerPath is not null && File.Exists(answerPath) ? await File.ReadAllTextAsync(answerPath, ct).ConfigureAwait(false) : stdout;
            return text.Trim().Length > 0 ? text : throw new InvalidOperationException($"{Path.GetFileNameWithoutExtension(exe)} returned no text.");
        }
        finally
        {
            if (process is not null) { if (!process.HasExited) { try { process.Kill(true); } catch { } try { process.WaitForExit(3_000); } catch { } } process.Dispose(); }
            SafeIo.TryDeleteDirectory(workDir);
        }
    }

    public string ImportFromGsm(string? configPath = null)
    {
        var path = !string.IsNullOrWhiteSpace(configPath) ? PlatformInfo.Current.NormalizeHostPath(configPath) : FindGsmConfigPath();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new FileNotFoundException("GSM's config.json was not found.");
        var root = JsonNode.Parse(File.ReadAllText(path));
        var profileNode = root?["configs"]?[root?["current_profile"]?.ToString() ?? "Default"] ?? root?["configs"]?["Default"];
        var ai = profileNode?["ai"] as JsonObject ?? throw new InvalidDataException("GSM's config has no AI settings.");
        string S(string key) => ai[key]?.ToString() ?? string.Empty;
        void Set(TranslationProvider p, string model, string backup, string key, string url = "", string reasoning = "")
        {
            var s = Settings(p);
            if (model.Length > 0) s.Model = model; s.BackupModel = backup;
            if (key.Length > 0) s.ApiKey = key;
            if (NormalizeImportedHttpUrl(url) is { Length: > 0 } safeUrl) s.Url = safeUrl;
            s.ReasoningEffort = reasoning;
        }

        Set(TranslationProvider.Gemini, S("gemini_model"), S("gemini_backup_model"), S("gemini_api_key").Length > 0 ? S("gemini_api_key") : S("api_key"));
        Set(TranslationProvider.Groq, S("groq_model"), S("groq_backup_model"), S("groq_api_key"));
        Set(TranslationProvider.OpenAI, S("open_ai_model"), S("open_ai_backup_model"), S("open_ai_api_key"), S("open_ai_url"), S("open_ai_reasoning_effort"));
        Set(TranslationProvider.Ollama, S("ollama_model"), S("ollama_backup_model"), string.Empty, S("ollama_url"));
        Set(TranslationProvider.LmStudio, S("lm_studio_model"), S("lm_studio_backup_model"), S("lm_studio_api_key"), S("lm_studio_url"));
        Set(TranslationProvider.Zai, S("zai_model"), S("zai_backup_model"), S("zai_api_key"));
        Set(TranslationProvider.DeepL, string.Empty, string.Empty, S("deepl_api_key"));

        config.TranslationProvider = S("provider").Replace(" ", string.Empty).ToLowerInvariant() switch { "gemini" => TranslationProvider.Gemini, "groq" => TranslationProvider.Groq, "openai" => TranslationProvider.OpenAI, "ollama" => TranslationProvider.Ollama, "lmstudio" => TranslationProvider.LmStudio, "zai" or "z.ai" => TranslationProvider.Zai, "deepl" => TranslationProvider.DeepL, _ => config.TranslationProvider };
        if (S("anki_field").Length > 0) config.TranslationField = S("anki_field");
        if (S("deepl_target_lang").Length > 0) config.DeepLTargetLanguage = S("deepl_target_lang");
        (config.UseCannedTranslationPrompt, config.UseCannedContextPrompt, config.CustomTranslationPrompt, config.CustomFullPrompt) = (JsonUtil.Bool(ai["use_canned_translation_prompt"], true), JsonUtil.Bool(ai["use_canned_context_prompt"], false), S("custom_prompt"), S("custom_full_prompt"));
        if (ai["dialogue_context_length"] is JsonValue len && len.TryGetValue<int>(out var lines)) config.DialogueContextLength = lines;
        if (ai["temperature"] is JsonValue t && t.TryGetValue<double>(out var temp)) config.TranslationTemperature = temp;
        if (ai["top_p"] is JsonValue p && p.TryGetValue<double>(out var topP)) config.TranslationTopP = topP;
        if (ai["max_output_tokens"] is JsonValue m && m.TryGetValue<int>(out var max)) config.TranslationMaxTokens = max;
        if (profileNode?["general"]?["native_language"]?.ToString() is { Length: > 0 } native) config.TranslationLanguage = LanguageName(native);

        var extras = new List<string>();
        if (profileNode?["anki"] is JsonObject anki)
        {
            string FieldName(string modern, string legacy) => anki[modern] is JsonObject o && JsonUtil.Bool(o["enabled"], true) && o["name"]?.ToString()?.Trim() is { Length: > 0 } n ? n : anki[legacy]?.ToString()?.Trim() ?? string.Empty;
            if (NormalizeImportedHttpUrl(anki["url"]?.ToString()?.Trim() ?? string.Empty) is { Length: > 0 } ankiUrl) { config.AnkiConnectUrl = ankiUrl; extras.Add("AnkiConnect URL"); }
            if (FieldName("sentence_audio", "sentence_audio_field") is { Length: > 0 } af) { config.SentenceAudioField = af; extras.Add($"audio→{af}"); }
            if (FieldName("video", "animated_field") is { Length: > 0 } vf) { config.GifField = vf; extras.Add($"anim→{vf}"); }
            else if (FieldName("picture", "picture_field") is { Length: > 0 } pf) { config.GifField = pf; extras.Add($"pic→{pf}"); }
            if (FieldName("sentence_translation", "sentence_translation_field") is { Length: > 0 } tf && S("anki_field").Length == 0) config.TranslationField = tf;
        }
        if (string.IsNullOrWhiteSpace(config.FfmpegPath) && FindGsmFfmpeg(Path.GetDirectoryName(path)!) is { } gsmFfmpeg) { config.FfmpegPath = gsmFfmpeg; extras.Add("FFmpeg"); }
        return $"Imported GSM settings ({S("provider")}, translation→“{config.TranslationField}”{(extras.Count > 0 ? $" + {string.Join(", ", extras)}" : "")}).";
    }

    internal static string? FindGsmFfmpeg(string gsmConfigDir) =>
        Path.Combine(gsmConfigDir, "ffmpeg", "ffmpeg.exe") is var win && File.Exists(win) ? win
        : PlatformInfo.Current.IsWine && Path.Combine(gsmConfigDir, "ffmpeg", "ffmpeg") is var unix && File.Exists(unix) ? unix : null;

    public static string? FindGsmConfigPath() => PlatformInfo.Current.FindAppDataFile("GameSentenceMiner", "config.json");

    internal static string NormalizeImportedHttpUrl(string raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed.Any(static c => c < 0x20 || c == 0x7f)) return string.Empty;
        var candidate = trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? trimmed : trimmed.Contains("://", StringComparison.Ordinal) ? string.Empty : "http://" + trimmed;
        return candidate.Length > 0 && Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.Scheme is ("http" or "https") && uri.UserInfo.Length == 0 ? candidate : string.Empty;
    }

    private static string LanguageName(string code) => code.ToLowerInvariant() switch { "en" => "English", "es" => "Spanish", "fr" => "French", "de" => "German", "pt" => "Portuguese", "it" => "Italian", "ru" => "Russian", "zh" => "Chinese", "ko" => "Korean", "ja" => "Japanese", "vi" => "Vietnamese", "id" => "Indonesian", _ => code };
    public void Dispose() { try { lifetime.Cancel(); } catch { } lifetime.Dispose(); http.Dispose(); }
}
