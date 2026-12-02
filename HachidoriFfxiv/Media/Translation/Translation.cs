using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HachidoriFfxiv.Media;

/// <summary>Sentence translation backends: GSM's providers plus local Codex / Claude Code CLIs.</summary>
public enum TranslationProvider
{
    Gemini,
    Groq,
    OpenAI,
    Ollama,
    LmStudio,
    Zai,
    DeepL,
    Codex,
    ClaudeCode,
}

/// <summary>One provider's settings, named as in GameSentenceMiner.</summary>
[Serializable]
public sealed class AiProviderSettings
{
    public string Model { get; set; } = string.Empty;
    public string BackupModel { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string ReasoningEffort { get; set; } = string.Empty;
}

/// <summary>Translates a mined sentence with the configured provider, trying the backup model on failure.</summary>
public sealed class Translator : IDisposable
{
    private readonly Configuration config;
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public Translator(Configuration config) => this.config = config;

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

    private readonly object settingsGate = new();
    private readonly CancellationTokenSource lifetime = new();

    public AiProviderSettings Settings(TranslationProvider provider)
    {
        lock (settingsGate)
        {
            if (!config.AiProviders.TryGetValue(provider, out var settings))
            {
                var (model, url) = Defaults[provider];
                config.AiProviders[provider] = settings = new AiProviderSettings { Model = model, Url = url };
            }

            return settings;
        }
    }

    public async Task<string> TranslateAsync(string sentence, IReadOnlyList<string> context, string speaker, string gameTitle, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        var token = linked.Token;
        var provider = config.TranslationProvider;
        var settings = Settings(provider);
        if (provider == TranslationProvider.DeepL)
            return await DeepLAsync(sentence, settings, token).ConfigureAwait(false);

        var prompt = TranslationPrompt.Build(config.TranslationLanguage, config.UseCannedTranslationPrompt, config.UseCannedContextPrompt,
            config.CustomTranslationPrompt, config.CustomFullPrompt, config.DialogueContextLength, sentence, context, speaker, gameTitle);
        try
        {
            return Clean(await AskAsync(provider, settings, settings.Model, prompt, token).ConfigureAwait(false));
        }
        catch (Exception ex) when ((ex is not OperationCanceledException || !token.IsCancellationRequested) && settings.BackupModel.Trim().Length > 0)
        {
            return Clean(await AskAsync(provider, settings, settings.BackupModel.Trim(), prompt, token).ConfigureAwait(false));
        }
    }

    private static string Clean(string text)
    {
        text = text.Trim();
        // Some models wrap the answer in a code fence or quotes despite the prompt.
        if (text.StartsWith("```", StringComparison.Ordinal))
            text = Regex.Replace(text, @"^```[a-zA-Z]*\s*|\s*```$", string.Empty).Trim();
        return text;
    }

    private Task<string> AskAsync(TranslationProvider provider, AiProviderSettings s, string model, string prompt, CancellationToken ct) => provider switch
    {
        TranslationProvider.Gemini => GeminiAsync(s, model, prompt, ct),
        TranslationProvider.Codex => CodexAsync(model, prompt, ct),
        TranslationProvider.ClaudeCode => ClaudeAsync(model, prompt, ct),
        TranslationProvider.Ollama => ChatAsync(OllamaUrl(s.Url), s.ApiKey, model, s.ReasoningEffort, prompt, ct),
        _ => ChatAsync(s.Url.Trim().Length > 0 ? s.Url : Defaults[provider].Url, s.ApiKey, model, s.ReasoningEffort, prompt, ct),
    };

    private static string OllamaUrl(string url)
    {
        url = (url.Trim().Length > 0 ? url : "http://localhost:11434").TrimEnd('/');
        return url.EndsWith("/v1", StringComparison.Ordinal) ? url : $"{url}/v1";
    }

    internal static string ValidateApiBaseUrl(string raw, bool requireHttpsForRemote)
    {
        var trimmed = (raw ?? string.Empty).Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length > 0)
        {
            throw new InvalidOperationException("Translation API address must be an HTTP(S) URL without embedded credentials.");
        }
        if (requireHttpsForRemote && !uri.IsLoopback && !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Remote translation API endpoints with an API key must use HTTPS.");
        return trimmed;
    }

    internal static string ValidateCliModel(string model)
    {
        var trimmed = (model ?? string.Empty).Trim();
        if (trimmed.Length == 0)
            return string.Empty;
        if (!Regex.IsMatch(trimmed, @"^[A-Za-z0-9][A-Za-z0-9._:/@-]{0,127}$"))
            throw new InvalidOperationException("Translation CLI model name contains unsupported characters.");
        return trimmed;
    }

    private static bool IsWindowsBatchFile(string path) =>
        path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------- HTTP APIs

    private async Task<string> GeminiAsync(AiProviderSettings s, string model, string prompt, CancellationToken ct)
    {
        var root = ValidateApiBaseUrl(s.Url.Trim().Length > 0 ? s.Url : Defaults[TranslationProvider.Gemini].Url, requireHttpsForRemote: true);
        var generation = new JsonObject
        {
            ["temperature"] = config.TranslationTemperature,
            ["topP"] = config.TranslationTopP,
            ["maxOutputTokens"] = config.TranslationMaxTokens,
        };
        // GSM's thinking settings: none for Gemini 2.5 Flash, a minimal level for Gemini 3 and Gemma 4.
        var lower = model.ToLowerInvariant();
        if (lower.StartsWith("gemini-2.5", StringComparison.Ordinal))
            generation["thinkingConfig"] = new JsonObject { ["thinkingBudget"] = lower.Contains("-pro") ? -1 : 0 };
        else if (lower.StartsWith("gemini-3", StringComparison.Ordinal) || lower.StartsWith("gemma-4", StringComparison.Ordinal))
            generation["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = lower.Contains("flash") || lower.StartsWith("gemma") ? "minimal" : "low" };
        var body = new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = prompt }) }),
            ["generationConfig"] = generation,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{root}/models/{Uri.EscapeDataString(model)}:generateContent")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-goog-api-key", s.ApiKey.Trim());
        var reply = await SendAsync(request, ct).ConfigureAwait(false);
        var parts = reply?["candidates"]?[0]?["content"]?["parts"] as JsonArray;
        var text = string.Concat(parts?.OfType<JsonObject>().Where(p => p["thought"]?.GetValue<bool>() != true).Select(p => p["text"]?.ToString()) ?? []);
        return text.Length > 0 ? text : throw new InvalidOperationException("Gemini returned no text.");
    }

    /// <summary>OpenAI-compatible chat completions: OpenAI, Groq, LM Studio, Z.ai and Ollama.</summary>
    private async Task<string> ChatAsync(string url, string key, string model, string reasoning, string prompt, CancellationToken ct)
    {
        var safeRoot = ValidateApiBaseUrl(url, requireHttpsForRemote: key.Trim().Length > 0);
        async Task<string> Once(string tokenField)
        {
            var body = new JsonObject
            {
                ["model"] = model,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt }),
                ["temperature"] = config.TranslationTemperature,
                ["top_p"] = config.TranslationTopP,
                [tokenField] = config.TranslationMaxTokens,
            };
            if (reasoning.Trim().Length > 0)
                body["reasoning_effort"] = reasoning.Trim();
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{safeRoot}/chat/completions")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            if (key.Trim().Length > 0)
                request.Headers.Add("Authorization", $"Bearer {key.Trim()}");
            var reply = await SendAsync(request, ct).ConfigureAwait(false);
            return reply?["choices"]?[0]?["message"]?["content"]?.ToString() is { Length: > 0 } text
                ? text
                : throw new InvalidOperationException("The model returned no text.");
        }

        try
        {
            return await Once("max_tokens").ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.Message.Contains("max_completion_tokens", StringComparison.Ordinal))
        {
            // Newer OpenAI models only accept max_completion_tokens (GSM retries the same way).
            return await Once("max_completion_tokens").ConfigureAwait(false);
        }
    }

    private async Task<string> DeepLAsync(string sentence, AiProviderSettings s, CancellationToken ct)
    {
        var key = s.ApiKey.Trim();
        var root = ValidateApiBaseUrl(
            s.Url.Trim().Length > 0 ? s.Url
            : key.EndsWith(":fx", StringComparison.Ordinal) ? "https://api-free.deepl.com/v2" : "https://api.deepl.com/v2",
            requireHttpsForRemote: true);
        var target = (config.DeepLTargetLanguage.Trim().Length > 0 ? config.DeepLTargetLanguage.Trim() : "EN-US").ToUpperInvariant();
        if (target == "EN") target = "EN-US";
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{root}/translate")
        {
            Content = new StringContent(new JsonObject { ["text"] = new JsonArray(sentence), ["target_lang"] = target }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Authorization", $"DeepL-Auth-Key {key}");
        var reply = await SendAsync(request, ct).ConfigureAwait(false);
        return reply?["translations"]?[0]?["text"]?.ToString() ?? throw new InvalidOperationException("DeepL returned no translation.");
    }

    private async Task<JsonNode?> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var detail = text.Length > 300 ? text[..300] : text;
            throw new HttpRequestException($"{(int)response.StatusCode}: {detail}");
        }

        return JsonNode.Parse(text);
    }

    // ------------------------------------------------------------ local CLIs

    /// <summary>Codex, read-only and ephemeral, in an empty folder; the prompt goes in on stdin.</summary>
    private Task<string> CodexAsync(string model, string prompt, CancellationToken ct)
    {
        const string answerFileName = "answer.txt";
        var safeModel = ValidateCliModel(model);
        var args = new List<string> { "exec", "--skip-git-repo-check", "--ephemeral", "--sandbox", "read-only", "--color", "never", "-o", answerFileName };
        if (safeModel.Length > 0) { args.Add("-m"); args.Add(safeModel); }
        args.Add("-");
        return RunCliAsync(Cli("codex", config.CodexPath), args, prompt, answerFileName, ct);
    }

    /// <summary>Claude Code in print mode with no tools and no saved session; the prompt goes in on stdin.</summary>
    private Task<string> ClaudeAsync(string model, string prompt, CancellationToken ct)
    {
        var safeModel = ValidateCliModel(model);
        var args = new List<string> { "-p", "--output-format", "text", "--tools", "", "--no-session-persistence", "--strict-mcp-config" };
        if (safeModel.Length > 0) { args.Add("--model"); args.Add(safeModel); }
        return RunCliAsync(Cli("claude", config.ClaudeCodePath), args, prompt, null, ct);
    }

    private static string Cli(string name, string configured)
    {
        var normalized = PlatformInfo.Current.NormalizeHostPath(configured);
        if (normalized.Length > 0)
            return normalized;
        var exts = PlatformInfo.Current.IsWine ? new[] { ".exe", ".cmd", "" } : new[] { ".exe", ".cmd" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                var path = Path.Combine(dir.Trim('"'), name + ext);
                if (File.Exists(path))
                    return path;
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var fallbacks = new List<string>
        {
            Path.Combine(home, ".local", "bin", name + ".exe"),
            Path.Combine(local, "Programs", "OpenAI", "Codex", "bin", name + ".exe"),
        };
        if (PlatformInfo.Current.IsWine)
        {
            fallbacks.Add($@"Z:\usr\local\bin\{name}");
            fallbacks.Add($@"Z:\opt\homebrew\bin\{name}");
            fallbacks.Add($@"Z:\usr\bin\{name}");
            if (PlatformInfo.Current.HostHomeWindows is { } hostHome)
                fallbacks.Add(Path.Combine(hostHome, ".local", "bin", name));
        }
        foreach (var path in fallbacks)
        {
            if (File.Exists(path))
                return path;
        }

        throw new FileNotFoundException($"{name} was not found. Install it or set its path in Settings → Mining.");
    }

    private static async Task<string> RunCliAsync(string exe, List<string> args, string prompt, string? answerFileName, CancellationToken ct)
    {
        if (IsWindowsBatchFile(exe))
        {
            foreach (var a in args)
            {
                if (a.IndexOfAny(['&', '|', '<', '>', '^', '%', '!', '\r', '\n', '"', ';', '`']) >= 0)
                    throw new InvalidOperationException("Refused unsafe argument for Windows batch CLI wrapper.");
            }
        }
        var workDir = Directory.CreateTempSubdirectory("hachidori-ffxiv-ai-").FullName;
        Process? process = null;
        try
        {
            var answerPath = answerFileName is null ? null : Path.Combine(workDir, answerFileName);
            var start = new ProcessStartInfo(exe)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = workDir,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in args)
                start.ArgumentList.Add(a);
            process = Process.Start(start) ?? throw new InvalidOperationException($"{Path.GetFileName(exe)} did not start");

            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            await process.StandardInput.WriteAsync(prompt.AsMemory(), ct).ConfigureAwait(false);
            process.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(120));
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var stdout = await output.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                var err = (await errors.ConfigureAwait(false)).Trim();
                var last = err.Split('\n').LastOrDefault(l => l.Trim().Length > 0) ?? stdout.Trim();
                throw new InvalidOperationException($"{Path.GetFileNameWithoutExtension(exe)} exited with {process.ExitCode}: {last.Trim()}");
            }

            var text = answerPath is not null && File.Exists(answerPath) ? await File.ReadAllTextAsync(answerPath, ct).ConfigureAwait(false) : stdout;
            return text.Trim().Length > 0 ? text : throw new InvalidOperationException($"{Path.GetFileNameWithoutExtension(exe)} returned no text.");
        }
        finally
        {
            if (process is not null)
            {
                if (!process.HasExited)
                {
                    try { process.Kill(true); } catch { /* already gone */ }
                    try { process.WaitForExit(3_000); } catch { /* best effort */ }
                }
                process.Dispose();
            }

            try { Directory.Delete(workDir, true); } catch { /* best effort */ }
        }
    }

    // ---------------------------------------------------------- GSM import

    /// <summary>Copies the AI settings of GSM's active profile. Returns a summary, or throws.</summary>
    public string ImportFromGsm(string? configPath = null)
    {
        var path = !string.IsNullOrWhiteSpace(configPath) ? PlatformInfo.Current.NormalizeHostPath(configPath) : FindGsmConfigPath();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("GSM's config.json was not found.");
        var root = JsonNode.Parse(File.ReadAllText(path));
        var profile = root?["current_profile"]?.ToString() ?? "Default";
        var profileNode = root?["configs"]?[profile] ?? root?["configs"]?["Default"];
        var ai = profileNode?["ai"] as JsonObject ?? throw new InvalidDataException("GSM's config has no AI settings.");
        string S(string key) => ai[key]?.ToString() ?? string.Empty;

        void Set(TranslationProvider p, string model, string backup, string key, string url = "", string reasoning = "")
        {
            var s = Settings(p);
            if (model.Length > 0) s.Model = model;
            s.BackupModel = backup;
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

        var provider = S("provider").Replace(" ", string.Empty).ToLowerInvariant() switch
        {
            "gemini" => TranslationProvider.Gemini,
            "groq" => TranslationProvider.Groq,
            "openai" => TranslationProvider.OpenAI,
            "ollama" => TranslationProvider.Ollama,
            "lmstudio" => TranslationProvider.LmStudio,
            "zai" or "z.ai" => TranslationProvider.Zai,
            "deepl" => TranslationProvider.DeepL,
            _ => config.TranslationProvider,
        };
        config.TranslationProvider = provider;
        if (S("anki_field").Length > 0) config.TranslationField = S("anki_field");
        if (S("deepl_target_lang").Length > 0) config.DeepLTargetLanguage = S("deepl_target_lang");
        config.UseCannedTranslationPrompt = ai["use_canned_translation_prompt"]?.GetValue<bool>() ?? true;
        config.UseCannedContextPrompt = ai["use_canned_context_prompt"]?.GetValue<bool>() ?? false;
        config.CustomTranslationPrompt = S("custom_prompt");
        config.CustomFullPrompt = S("custom_full_prompt");
        if (ai["dialogue_context_length"] is JsonValue length && length.TryGetValue<int>(out var lines)) config.DialogueContextLength = lines;
        if (ai["temperature"] is JsonValue t && t.TryGetValue<double>(out var temperature)) config.TranslationTemperature = temperature;
        if (ai["top_p"] is JsonValue p && p.TryGetValue<double>(out var topP)) config.TranslationTopP = topP;
        if (ai["max_output_tokens"] is JsonValue m && m.TryGetValue<int>(out var max)) config.TranslationMaxTokens = max;
        var native = profileNode?["general"]?["native_language"]?.ToString();
        if (native is { Length: > 0 }) config.TranslationLanguage = LanguageName(native);

        // Also import GSM's AnkiConnect URL, media fields, and FFmpeg path when present.
        var extras = new List<string>();
        if (profileNode?["anki"] is JsonObject anki)
        {
            string A(string key) => anki[key]?.ToString()?.Trim() ?? string.Empty;
            string FieldName(string modernKey, string legacyKey)
            {
                if (anki[modernKey] is JsonObject obj)
                {
                    var enabled = obj["enabled"] is not JsonValue ev || !ev.TryGetValue<bool>(out var b) || b;
                    if (enabled && obj["name"]?.ToString()?.Trim() is { Length: > 0 } n)
                        return n;
                }
                return A(legacyKey);
            }

            if (NormalizeImportedHttpUrl(A("url")) is { Length: > 0 } ankiUrl)
            {
                config.AnkiConnectUrl = ankiUrl;
                extras.Add("AnkiConnect URL");
            }
            if (FieldName("sentence_audio", "sentence_audio_field") is { Length: > 0 } audioField)
            {
                config.SentenceAudioField = audioField;
                extras.Add($"audio→{audioField}");
            }
            var animField = FieldName("video", "animated_field");
            var picField = FieldName("picture", "picture_field");
            if (animField.Length > 0)
            {
                config.GifField = animField;
                extras.Add($"anim→{animField}");
            }
            else if (picField.Length > 0)
            {
                config.GifField = picField;
                extras.Add($"pic→{picField}");
            }
            if (FieldName("sentence_translation", "sentence_translation_field") is { Length: > 0 } tlField && S("anki_field").Length == 0)
                config.TranslationField = tlField;
        }

        var gsmDir = Path.GetDirectoryName(path)!;
        var gsmFfmpeg = FindGsmFfmpeg(gsmDir);
        if (string.IsNullOrWhiteSpace(config.FfmpegPath) && gsmFfmpeg is not null)
        {
            config.FfmpegPath = gsmFfmpeg;
            extras.Add("FFmpeg");
        }

        var extraNote = extras.Count > 0 ? $" + {string.Join(", ", extras)}" : string.Empty;
        return $"Imported GSM settings ({S("provider")}, translation→“{config.TranslationField}”{extraNote}).";
    }

    internal static string? FindGsmFfmpeg(string gsmConfigDir)
    {
        var win = Path.Combine(gsmConfigDir, "ffmpeg", "ffmpeg.exe");
        if (File.Exists(win))
            return win;
        if (PlatformInfo.Current.IsWine)
        {
            var unix = Path.Combine(gsmConfigDir, "ffmpeg", "ffmpeg");
            if (File.Exists(unix))
                return unix;
        }
        return null;
    }

    public static string? FindGsmConfigPath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            var winPath = Path.Combine(appData, "GameSentenceMiner", "config.json");
            if (File.Exists(winPath))
                return winPath;
        }

        if (PlatformInfo.Current.IsWine)
        {
            var candidates = new List<string>();
            if (PlatformInfo.Current.HostConfigWindows is { } hostConfig)
                candidates.Add(Path.Combine(hostConfig, "GameSentenceMiner", "config.json"));
            if (PlatformInfo.Current.HostHomeWindows is { } hostHome)
            {
                candidates.Add(Path.Combine(hostHome, ".config", "GameSentenceMiner", "config.json"));
                candidates.Add(Path.Combine(hostHome, "Library", "Application Support", "GameSentenceMiner", "config.json"));
            }
            foreach (var c in candidates)
            {
                if (File.Exists(c))
                    return c;
            }
        }

        return null;
    }

    internal static string NormalizeImportedHttpUrl(string raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed.Any(c => c < 0x20 || c == 0x7f))
            return string.Empty;
        var candidate = trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed.Contains("://", StringComparison.Ordinal)
                ? string.Empty
                : "http://" + trimmed;
        if (candidate.Length == 0 || !Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            return string.Empty;
        if (uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)
            return string.Empty;
        return candidate;
    }

    private static string LanguageName(string code) => code.ToLowerInvariant() switch
    {
        "en" => "English", "es" => "Spanish", "fr" => "French", "de" => "German", "pt" => "Portuguese", "it" => "Italian",
        "ru" => "Russian", "zh" => "Chinese", "ko" => "Korean", "ja" => "Japanese", "vi" => "Vietnamese", "id" => "Indonesian",
        _ => code,
    };

    public void Dispose()
    {
        try { lifetime.Cancel(); } catch { }
        lifetime.Dispose();
        http.Dispose();
    }
}
