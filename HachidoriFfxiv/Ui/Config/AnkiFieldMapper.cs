using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using HachidoriFfxiv.Anki;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Offline;

namespace HachidoriFfxiv.Ui;

/// <summary>Live AnkiConnect schema inspector, unified media &amp; standalone template field mapper, presets, and Dry-Run Previewer.</summary>
internal sealed partial class AnkiFieldMapper(Configuration config, HachidoriService service, MediaMiner media, Action onChanged, Action? onImportYomitan = null, Action? onImportGsm = null)
{
    private static readonly string[] CommonMarkers =
    [
        "", "{expression}", "{reading}", "{furigana-plain}", "{furigana}", "{audio}", "{glossary-first}", "{glossary}", "{glossary-brief}",
        "{sentence}", "{sentence-furigana-plain}", "{screenshot}", "{pitch-position}", "{pitch-accent-categories}", "{pitch-accent-graphs}",
        "{pitch-accent-graphs-jj}", "{frequencies}", "{frequency-harmonic-rank}", "{document-title}", "{popup-selection-text}",
    ];
    private static readonly string[] DupModes = ["prevent", "overwrite", "new"], DupLabels = ["Skip duplicates", "Update existing note", "Allow duplicates"];

    [GeneratedRegex(@"<style[\s\S]*?</style>", RegexOptions.IgnoreCase)] private static partial Regex StyleTagRegex();
    [GeneratedRegex(@"<img[^>]*src=""([^""]+)""[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex ImgTagRegex();
    [GeneratedRegex(@"<[^>]+>")] private static partial Regex AnyTagRegex();
    [GeneratedRegex(@"\s+")] private static partial Regex WhitespaceRegex();

    private bool loading, loadedOnce, showPreview;
    private string? error, statusMessage;
    private List<string> decks = [], models = [];
    private Dictionary<string, List<string>> modelFields = new(StringComparer.Ordinal);
    private readonly List<(string Field, string Value, bool Warning)> previewRows = [];

    public bool Loading => loading;
    public bool Connected => loadedOnce && error is null;
    public string? Error => error;
    public string? DefaultDeck => decks.Count > 0 ? decks[0] : null;
    public void SetStatus(string? message) => statusMessage = message;
    public void EnsureLoaded() { if (!loadedOnce && !loading) Refresh(); }
    public void Refresh() { if (loading) return; loading = true; error = null; _ = Task.Run(RefreshAsync); }

    private async Task RefreshAsync()
    {
        try
        {
            var replies = await media.Anki.MultiAsync([("deckNames", null), ("modelNames", null)], readOnly: true).ConfigureAwait(false);
            if (replies[0].Error is { } dErr) throw new InvalidOperationException(dErr);
            if (replies[1].Error is { } mErr) throw new InvalidOperationException(mErr);
            static List<string> ReadStrings(JsonNode? n) => (n as JsonArray ?? []).Select(static x => x?.ToString() ?? string.Empty).Where(static s => s.Length > 0).ToList();
            var (nextDecks, nextModels) = (ReadStrings(replies[0].Result), ReadStrings(replies[1].Result));
            var nextFields = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            if (nextModels.Count > 0)
            {
                var fieldReplies = await media.Anki.MultiAsync(nextModels.Select(static m => ("modelFieldNames", (JsonObject?)new JsonObject { ["modelName"] = m })).ToList(), readOnly: true).ConfigureAwait(false);
                for (var i = 0; i < nextModels.Count && i < fieldReplies.Count; i++)
                    if (fieldReplies[i].Error is null) nextFields[nextModels[i]] = ReadStrings(fieldReplies[i].Result);
            }
            (decks, models, modelFields, loadedOnce, error) = (nextDecks, nextModels, nextFields, true, null);
        }
        catch (Exception ex) { (error, loadedOnce) = (ex.Message, true); }
        finally { loading = false; }
    }

    public void Draw(bool advanced, DictionarySource source)
    {
        EnsureLoaded();
        var scale = ImGuiHelpers.GlobalScale;
        using (ImRaii.Disabled(loading)) if (ImGui.SmallButton(loading ? "Refreshing Anki…" : "Refresh Anki Fields")) Refresh();
        UiLayout.FlowSameLine(UiLayout.ButtonWidth("Dry-Run Preview"), 8 * scale);
        if (ConfigStyle.AccentButton("Dry-Run Preview", ConfigStyle.Secondary)) { BuildPreview(source); showPreview = true; }
        UiLayout.Tooltip("Preview exactly what a mined FFXIV card will write into each Anki field without adding a real note.");

        if (error is not null) { ImGui.TextColored(ConfigStyle.Emphasis, $"AnkiConnect unavailable: {error}"); ImGui.TextColored(ConfigStyle.Muted, "Open Anki with AnkiConnect (2055492159) to load live field dropdowns."); }
        else if (loadedOnce) { var rt = $"Anki ready ({decks.Count} decks, {models.Count} note types)"; UiLayout.FlowText(rt, 10 * scale); ImGui.TextColored(ConfigStyle.Good, rt); }

        var hostTemplates = GetHostTemplates();
        var useStandalone = ResolveUseStandalone(source, advanced, hostTemplates);
        var activeModel = useStandalone ? config.StandaloneAnki.Model : ResolveActiveHostModel(hostTemplates);
        var activeFields = !string.IsNullOrWhiteSpace(activeModel) && modelFields.TryGetValue(activeModel, out var fl) ? fl : [];

        if (useStandalone) DrawStandaloneTemplateEditor(scale, activeFields);

        if (statusMessage is not null) ImGui.TextColored(ConfigStyle.Good, statusMessage);
        if (showPreview) DrawPreviewTable(scale);

        if (!advanced) return;
        ConfigStyle.SubHeading("Advanced", ConfigStyle.Muted);
        if (useStandalone) DrawStandaloneAdvancedOptions(scale, activeFields);
        ConfigStyle.SubHeading("Media & Translation Target Fields", ConfigStyle.Secondary);
        var activeTuples = activeFields.Select(static f => (f, string.Empty)).ToList();
        var autoAudio = activeTuples.Count > 0 ? MediaFields.SentenceAudioField(activeTuples, string.Empty) : null;
        DrawFieldDropdown("Sentence Audio", config.SentenceAudioField, v => { config.SentenceAudioField = v; onChanged(); }, activeFields, autoAudio is not null ? $"Auto ({autoAudio})" : "Auto-detect");
        var autoGif = activeTuples.Count > 0 ? MediaFields.GifField(activeTuples, string.Empty, null, config.GifReplacesScreenshot) : null;
        DrawFieldDropdown("Animation / GIF", config.GifField, v => { config.GifField = v; onChanged(); }, activeFields, autoGif is not null ? $"Auto ({autoGif})" : "Auto (replaces Picture)");
        DrawFieldDropdown("Translation", config.TranslationField, v => { config.TranslationField = v; onChanged(); }, activeFields, null);
    }

    private bool ResolveUseStandalone(DictionarySource source, bool advanced, List<(string Id, string Name, string Model)> hostTemplates)
    {
        if (source == DictionarySource.BuiltIn)
        {
            if (!HasStandaloneMapping()) SeedStandaloneFromHostTemplate(false);
            var changed = !config.StandaloneAnki.PreferStandalone;
            config.StandaloneAnki.PreferStandalone = true;
            if (!IsStandaloneEmpty() && config.AnkiTemplateId != StandaloneDictionaries.StandaloneTemplateId) { config.AnkiTemplateId = StandaloneDictionaries.StandaloneTemplateId; changed = true; }
            if (changed) onChanged();
            return true;
        }
        if (hostTemplates.Count == 0) return true;

        List<string> labels = ["Hachidori default template"], ids = [string.Empty];
        foreach (var (id, name, model) in hostTemplates) if (id != StandaloneDictionaries.StandaloneTemplateId) { labels.Add(string.IsNullOrWhiteSpace(model) ? name : $"{name} ({model})"); ids.Add(id); }
        if (advanced || config.StandaloneAnki.PreferStandalone) { labels.Add("Built-in template override"); ids.Add(StandaloneDictionaries.StandaloneTemplateId); }

        var idx = config.StandaloneAnki.PreferStandalone ? ids.Count - 1 : Math.Max(0, ids.IndexOf(config.AnkiTemplateId));
        ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Active Template", 280f, 120f));
        if (ImGui.Combo("Active Template", ref idx, labels.ToArray(), labels.Count))
            { config.StandaloneAnki.PreferStandalone = ids[idx] == StandaloneDictionaries.StandaloneTemplateId; config.AnkiTemplateId = ids[idx]; onChanged(); }
        return config.StandaloneAnki.PreferStandalone;
    }

    public bool IsStandaloneEmpty() => string.IsNullOrWhiteSpace(config.StandaloneAnki.Deck) || string.IsNullOrWhiteSpace(config.StandaloneAnki.Model) || config.StandaloneAnki.Fields.Count == 0;
    public bool HasStandaloneMapping() => !string.IsNullOrWhiteSpace(config.StandaloneAnki.Model) || config.StandaloneAnki.Fields.Count > 0;
    public bool SeedStandaloneFromHostTemplate(bool overwrite) => (overwrite || !HasStandaloneMapping()) && FindFirstHostTemplateJson() is { } tpl && StandaloneAnkiTemplates.SeedFromTemplateJson(config.StandaloneAnki, tpl);
    private JsonObject? FindFirstHostTemplateJson() => (service.Options["anki"]?["templates"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(static t => AnkiFields.Str(t["id"]) != StandaloneDictionaries.StandaloneTemplateId);

    private void DrawStandaloneTemplateEditor(float scale, List<string> activeFields)
    {
        var sa = config.StandaloneAnki;
        ConfigStyle.SubHeading("Note Type & Presets", ConfigStyle.Secondary);

        if (decks.Count > 0 && string.IsNullOrWhiteSpace(sa.Deck))
        {
            if (!SeedStandaloneFromHostTemplate(false))
            {
                var hostDeck = AnkiFields.Str(FindFirstHostTemplateJson()?["deck"]).Trim();
                sa.Deck = !string.IsNullOrWhiteSpace(hostDeck) && decks.Contains(hostDeck, StringComparer.Ordinal) ? hostDeck : decks[0];
            }
            if (!IsStandaloneEmpty() && sa.PreferStandalone) config.AnkiTemplateId = StandaloneDictionaries.StandaloneTemplateId;
            config.Save();
        }
        ComboOrInput("Deck", decks, sa.Deck, "e.g. Japanese Mining", v => { sa.Deck = v; if (!IsStandaloneEmpty()) config.AnkiTemplateId = StandaloneDictionaries.StandaloneTemplateId; onChanged(); });

        if (models.Count > 0 && string.IsNullOrWhiteSpace(sa.Model))
        {
            sa.Model = models.FirstOrDefault(static m => m.Contains("Lapis", StringComparison.OrdinalIgnoreCase) || m.Contains("Mining", StringComparison.OrdinalIgnoreCase) || m.Contains("Senren", StringComparison.OrdinalIgnoreCase) || m.Contains("Kaishi", StringComparison.OrdinalIgnoreCase)) ?? models[0];
            if (modelFields.TryGetValue(sa.Model, out var initial) && sa.Fields.Count == 0) ApplyMappingResult(StandaloneAnkiTemplates.AutoMapFields(sa, initial));
            config.Save();
        }
        ComboOrInput("Note Type", models, sa.Model, "e.g. Lapis", v => { sa.Model = v; if (modelFields.TryGetValue(sa.Model, out var f)) ApplyMappingResult(StandaloneAnkiTemplates.AutoMapFields(sa, f)); onChanged(); });

        ImGui.Spacing(); ImGui.TextColored(ConfigStyle.Muted, "Quick presets:");
        if (onImportYomitan is not null) { UiLayout.FlowSameLine(UiLayout.ButtonWidth("Import Yomitan…"), 6 * scale); if (ConfigStyle.AccentButton("Import Yomitan…", ConfigStyle.Secondary)) onImportYomitan(); UiLayout.Tooltip("Import deck, note type, and Anki field mapping from a Yomitan Settings JSON export."); }
        if (onImportGsm is not null) { UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Import GSM"), 4 * scale); if (ImGui.SmallButton("Import GSM")) onImportGsm(); UiLayout.Tooltip("Import note type, field mapping, media fields, and AI settings from GameSentenceMiner."); }
        if (FindFirstHostTemplateJson() is { } hostTpl)
        {
            UiLayout.FlowSameLine(UiLayout.ButtonWidth("Copy from Hachidori"), 4 * scale);
            if (ConfigStyle.AccentButton("Copy from Hachidori", ConfigStyle.Secondary) && StandaloneAnkiTemplates.SeedFromTemplateJson(sa, hostTpl))
                { config.AnkiTemplateId = StandaloneDictionaries.StandaloneTemplateId; statusMessage = $"Copied deck “{sa.Deck}” / note type “{sa.Model}” ({sa.Fields.Count} fields) from Hachidori."; onChanged(); }
            UiLayout.Tooltip("Copies your existing Hachidori deck, note type, and field mapping into Built-in mode.");
        }
        if (activeFields.Count > 0)
        {
            UiLayout.FlowSameLine(UiLayout.ButtonWidth("Smart Auto-Map"), 4 * scale);
            if (ConfigStyle.AccentButton("Smart Auto-Map", ConfigStyle.Secondary))
                { var res = StandaloneAnkiTemplates.AutoMapFields(sa, activeFields); ApplyMappingResult(res); statusMessage = $"Auto-mapped {res.MappedCount} fields for “{sa.Model}”."; onChanged(); }
        }
        foreach (var preset in StandaloneAnkiTemplates.Presets)
        {
            UiLayout.FlowSameLine(UiLayout.SmallButtonWidth(preset.Name), 4 * scale);
            if (ImGui.SmallButton(preset.Name)) { var res = StandaloneAnkiTemplates.ApplyPreset(sa, preset, activeFields.Count > 0 ? activeFields : null); ApplyMappingResult(res); statusMessage = $"Applied {preset.Name} preset ({res.MappedCount} fields mapped)."; onChanged(); }
            UiLayout.Tooltip(preset.Description);
        }
    }

    private void DrawStandaloneAdvancedOptions(float scale, List<string> activeFields)
    {
        var sa = config.StandaloneAnki;
        var dupIdx = Math.Max(0, Array.IndexOf(DupModes, sa.DuplicateBehavior));
        ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Duplicates", 180f, 110f));
        if (ImGui.Combo("Duplicates", ref dupIdx, DupLabels, DupLabels.Length)) { sa.DuplicateBehavior = DupModes[dupIdx]; onChanged(); }
        UiLayout.FlowSameLine(160f * UiLayout.TextScale + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize("Tags").X, 12 * scale);
        var tags = sa.Tags;
        ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Tags", 160f, 100f));
        if (ImGui.InputTextWithHint("Tags", "hachidori ffxiv", ref tags, 128)) sa.Tags = tags;
        if (ImGui.IsItemDeactivatedAfterEdit()) onChanged();

        var fieldList = activeFields.Count > 0 ? activeFields : sa.Fields.Keys.ToList();
        if (fieldList.Count == 0 || !ImGui.TreeNode($"Field Mapping ({sa.Fields.Count(static kv => !string.IsNullOrWhiteSpace(kv.Value))}/{fieldList.Count} mapped)##sa-fields")) return;
        using (var tbl = ImRaii.Table("##sa-fields-tbl", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            if (tbl.Success)
            {
                ImGui.TableSetupColumn("Anki Field", ImGuiTableColumnFlags.WidthFixed, MathF.Min(UiLayout.ColumnWidth(150f, 16f, fieldList.ToArray()), MathF.Max(140f * scale, ImGui.GetContentRegionAvail().X * 0.42f)));
                ImGui.TableSetupColumn("Marker / Value", ImGuiTableColumnFlags.WidthStretch);
                var pickReserve = UiLayout.SmallButtonWidth("Pick") + 8f * scale;
                foreach (var field in fieldList)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn(); ImGui.AlignTextToFramePadding(); ImGui.TextUnformatted(UiLayout.TruncateToWidth(field, ImGui.GetContentRegionAvail().X));
                    ImGui.TableNextColumn();
                    var cur = sa.Fields.GetValueOrDefault(field, string.Empty);
                    using var id = ImRaii.PushId(field);
                    ImGui.SetNextItemWidth(MathF.Max(60f * scale, ImGui.GetContentRegionAvail().X - pickReserve));
                    if (ImGui.InputText("##val", ref cur, 256)) sa.Fields[field] = cur;
                    if (ImGui.IsItemDeactivatedAfterEdit()) onChanged();
                    ImGui.SameLine(0, 4 * scale);
                    if (ImGui.SmallButton("Pick")) ImGui.OpenPopup("marker-pick");
                    if (ImGui.BeginPopup("marker-pick")) { foreach (var m in CommonMarkers) if (ImGui.Selectable(m.Length == 0 ? "(empty)" : m, cur == m)) { sa.Fields[field] = m; onChanged(); } ImGui.EndPopup(); }
                }
            }
        }
        ImGui.TreePop();
    }

    private void ComboOrInput(string label, List<string> items, string current, string hint, Action<string> onSet)
    {
        ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth(label, 260f, 120f));
        if (items.Count > 0) { var idx = Math.Max(0, items.IndexOf(current)); var arr = items.ToArray(); if (ImGui.Combo(label, ref idx, arr, arr.Length)) onSet(arr[idx]); }
        else { var val = current; if (ImGui.InputTextWithHint(label, hint, ref val, 128)) current = val.Trim(); if (ImGui.IsItemDeactivatedAfterEdit()) onSet(current); }
    }

    private void ApplyMappingResult(StandaloneAnkiTemplates.MappingResult res)
    {
        if (res.SentenceAudioField is not null) config.SentenceAudioField = res.SentenceAudioField;
        if (res.GifField is not null) config.GifField = res.GifField;
        if (!string.IsNullOrWhiteSpace(res.TranslationField)) config.TranslationField = res.TranslationField;
    }

    private static void DrawFieldDropdown(string label, string current, Action<string> set, List<string> fields, string? autoLabel)
    {
        if (fields.Count == 0) { var val = current; ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth(label, 220f, 110f)); if (ImGui.InputTextWithHint(label, autoLabel ?? "Field name", ref val, 128)) set(val.Trim()); return; }
        List<string> choices = autoLabel is not null ? [string.Empty, .. fields] : [.. fields], labels = autoLabel is not null ? [autoLabel, .. fields] : [.. fields];
        if (!string.IsNullOrWhiteSpace(current) && !choices.Contains(current, StringComparer.OrdinalIgnoreCase)) { choices.Add(current); labels.Add($"{current} (not in note type!)"); }
        var idx = Math.Max(0, choices.FindIndex(c => string.Equals(c, current, StringComparison.OrdinalIgnoreCase)));
        ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth(label, 240f, 110f));
        if (ImGui.Combo(label, ref idx, labels.ToArray(), labels.Count)) set(choices[idx]);
    }

    private void BuildPreview(DictionarySource source)
    {
        previewRows.Clear();
        var sample = StandaloneAnkiTemplates.SamplePreviewRequest(config.DocumentTitle);
        var hostTemplates = GetHostTemplates();
        var useStandalone = source == DictionarySource.BuiltIn || config.StandaloneAnki.PreferStandalone || (!service.Link.Connected && hostTemplates.Count == 0);
        Dictionary<string, FieldTemplate> templates;
        List<string> fields;
        if (useStandalone)
        {
            fields = modelFields.TryGetValue(config.StandaloneAnki.Model, out var f) && f.Count > 0 ? f : config.StandaloneAnki.Fields.Keys.ToList();
            templates = fields.ToDictionary(static n => n, n => new FieldTemplate(config.StandaloneAnki.Fields.GetValueOrDefault(n, string.Empty)), StringComparer.Ordinal);
        }
        else
        {
            var all = (service.Snapshot["options"]?["anki"]?["templates"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var tpl = string.IsNullOrWhiteSpace(config.AnkiTemplateId) ? all.FirstOrDefault() : all.FirstOrDefault(t => AnkiFields.Str(t["id"]) == config.AnkiTemplateId);
            if (tpl is null) { previewRows.Add(("Template", "No active Anki template configured yet.", true)); return; }
            fields = modelFields.TryGetValue(AnkiFields.Str(tpl["model"]), out var f) && f.Count > 0 ? f : (tpl["fieldTemplates"] as JsonObject)?.Select(static p => p.Key).ToList() ?? [];
            var (resolved, errors) = AnkiFields.Resolve(tpl, fields);
            foreach (var err in errors) previewRows.Add(("Config Warning", err, true));
            templates = resolved;
        }
        if (fields.Count == 0) { previewRows.Add(("Note Type", "Select a Note Type above or connect AnkiConnect to preview fields.", true)); return; }

        var rendered = AnkiFields.Build(sample, templates, opts => new AnkiGlossary(sample, null, []).Render(opts), "[sound:word_audio.mp3]");
        var tuples = fields.Select(f => (f, rendered.GetValueOrDefault(f, string.Empty))).ToList();
        var audioTarget = config.RecordVoiceLines || config.TtsMode != TtsMode.Off ? MediaFields.SentenceAudioField(tuples, config.SentenceAudioField) : null;
        var gifTarget = config.CaptureGif ? MediaFields.GifField(tuples, config.GifField, "hachidori-preview.jpg", config.GifReplacesScreenshot) : null;
        var tlTarget = config.TranslationEnabled ? fields.FirstOrDefault(f => string.Equals(f, config.TranslationField.Trim(), StringComparison.OrdinalIgnoreCase)) : null;

        foreach (var field in fields)
        {
            List<string> extras = [];
            if (field == audioTarget) extras.Add(config.RecordVoiceLines ? "[+ Game Voice / TTS]" : "[+ TTS Audio]");
            if (field == gifTarget) extras.Add($"[+ Animated {config.AnimationFormat.ToString().ToUpperInvariant()}]");
            if (field == tlTarget) extras.Add($"[+ {config.TranslationProvider} Translation]");
            var display = StripHtmlPreview(rendered.GetValueOrDefault(field, string.Empty));
            if (extras.Count > 0) display = string.IsNullOrEmpty(display) ? string.Join(" ", extras) : $"{display}  {string.Join(" ", extras)}";
            if (!string.IsNullOrWhiteSpace(display)) previewRows.Add((field, display, false));
        }
        if ((config.RecordVoiceLines || config.TtsMode != TtsMode.Off) && audioTarget is null) previewRows.Add(("Sentence Audio", "No matching field found — pick one in the dropdown above.", true));
        if (config.CaptureGif && gifTarget is null) previewRows.Add(("Animation", "No matching GIF/Picture field found — pick one above.", true));
        if (config.TranslationEnabled && tlTarget is null) previewRows.Add(("Translation", $"Field “{config.TranslationField}” is not in this note type.", true));
    }

    private void DrawPreviewTable(float scale)
    {
        ImGui.Spacing();
        ImGui.TextColored(ConfigStyle.Secondary, "Dry-Run Preview (sample word: 冒険者)");
        UiLayout.FlowSameLine(UiLayout.SmallButtonWidth("Close preview"));
        if (ImGui.SmallButton("Close preview")) showPreview = false;
        using var tbl = ImRaii.Table("##anki-preview-tbl", 2, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
        if (!tbl.Success) return;
        ImGui.TableSetupColumn("Field", ImGuiTableColumnFlags.WidthFixed, MathF.Min(UiLayout.ColumnWidth(140f, 16f, previewRows.Select(static r => r.Field).ToArray()), MathF.Max(120f * scale, ImGui.GetContentRegionAvail().X * 0.40f)));
        ImGui.TableSetupColumn("Will Receive", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();
        foreach (var (field, value, warn) in previewRows)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextColored(warn ? ConfigStyle.Emphasis : ConfigStyle.Muted, UiLayout.TruncateToWidth(field, ImGui.GetContentRegionAvail().X));
            ImGui.TableNextColumn(); if (warn) UiLayout.WrapText(value, ConfigStyle.Emphasis); else ImGui.TextWrapped(value);
        }
    }

    private List<(string Id, string Name, string Model)> GetHostTemplates() =>
        (service.Options["anki"]?["templates"] as JsonArray)?.OfType<JsonObject>()
            .Select(static t => (Id: AnkiFields.Str(t["id"]), Name: AnkiFields.Str(t["name"]), Model: AnkiFields.Str(t["model"])))
            .Where(static t => t.Id.Length > 0).Select(static t => (t.Id, t.Name.Length > 0 ? t.Name : t.Id, t.Model)).ToList() ?? [];

    private string? ResolveActiveHostModel(List<(string Id, string Name, string Model)> hostTemplates) =>
        hostTemplates.Count == 0 ? null
        : !string.IsNullOrWhiteSpace(config.AnkiTemplateId) && hostTemplates.FirstOrDefault(t => t.Id == config.AnkiTemplateId) is { Model.Length: > 0 } found ? found.Model : hostTemplates[0].Model;

    private static string StripHtmlPreview(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        if (html.Contains("<svg", StringComparison.OrdinalIgnoreCase)) return "[SVG Pitch Accent Graph]";
        var clean = WhitespaceRegex().Replace(AnyTagRegex().Replace(ImgTagRegex().Replace(StyleTagRegex().Replace(html, string.Empty), "[Image: $1]"), " "), " ").Trim();
        return clean.Length > 140 ? clean[..140] + "…" : clean;
    }
}
