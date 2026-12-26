using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Rendering;
using HachidoriFfxiv.Rendering.Css;

namespace HachidoriFfxiv.Ui;

public enum AnkiState { Unknown, Checking, Ready, Duplicate, Busy, Added, Error }

/// <summary>One dictionary entry in a popup, with its prebuilt text blocks and per-entry state.</summary>
public sealed class EntryView
{
    private readonly Configuration config;
    private static PopupTheme theme => PopupTheme.Current;
    private readonly Dictionary<int, float> sectionHeights = new();
    private readonly List<string> pitchMorae = [];
    private readonly List<(PitchInfo Pitch, string Label, string Dictionary)> pitchItems = [];

    public EntryView(LookupResult result, Configuration config, bool isKanji)
    {
        (this.config, Result, IsKanji) = (config, result, isKanji);
        Headword = BuildHeadword(result.Term);
        Meta = BuildMeta();
        if (!isKanji && result.Term.Pitches.Count > 0)
        {
            pitchMorae = Japanese.Morae(result.Term.Reading.Length > 0 ? result.Term.Reading : result.Term.Expression);
            if (pitchMorae.Count > 0)
            {
                var seen = new HashSet<(int, string)>();
                foreach (var g in result.Term.Pitches)
                    foreach (var p in g.Pitches)
                        if (seen.Add((p.Position, p.Pattern))) pitchItems.Add((p, $"[{Japanese.DownstepLabel(p)}]", g.Dictionary));
            }
        }
        foreach (var group in result.Term.Glossaries)
        {
            var header = new RichBlock { MarginTopEm = 0.25f };
            if (config.ShowDictionaryNames && group.Dictionary.Length > 0)
                header.Add(ThemePainter.Chip(NpcImageDictionary.IsPictureDictionary(group.Dictionary) ? "Your NPC picture" : group.Dictionary, theme.DictionaryChip, theme)).Add(" ");
            if (config.ShowDefinitionTags)
                foreach (var tag in group.Tags.Count > 0 ? group.Tags.Select(static t => t.Name) : group.DefinitionTags.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    header.Add(ThemePainter.Chip(tag, theme.TagChip, theme)).Add(" ");
            Definitions.Add((header.IsEmpty ? null : header, GlossaryBuilder.Build(group.Content, 0.4f, config.ShowAttribution, group.Dictionary)));
        }
    }

    public LookupResult Result { get; }
    public bool IsKanji { get; }
    public RichBlock Headword { get; }
    public RichBlock Meta { get; private set; }
    public List<(RichBlock? Header, List<RichBlock> Blocks)> Definitions { get; } = new();
    public float CardHeight { get; set; }
    public int? LookupCount { get; set; }
    public DateTime? BlurUntil { get; set; }
    public bool Revealed { get; set; }
    public AnkiState Anki { get; set; } = AnkiState.Unknown;
    public string? AnkiMessage { get; set; }

    /// <summary>The card already shows as added while Anki is still writing the note.</summary>
    public bool Saving { get; set; }
    public AnkiDecision? Decision { get; set; }
    public JsonObject? MiningRequest { get; set; }
    public float TopY { get; set; }

    public event Action<EntryView, bool>? OnAnkiClicked;
    public void RequestAnki(bool force = false) => OnAnkiClicked?.Invoke(this, force);
    public void SetLookupCount(int? count) { LookupCount = count; Meta = BuildMeta(); }

    private RichBlock BuildHeadword(TermInfo term)
    {
        var block = new RichBlock();
        uint color = theme.Headword is { } h ? CssColor.ToAbgr(h) : 0, rubyColor = theme.Reading is { } r ? CssColor.ToAbgr(r) : 0;
        foreach (var seg in term.Furigana ?? Japanese.DistributeFurigana(term.Expression, term.Reading))
            block.Add(new RichRun { Text = seg.Text, Ruby = seg.Reading.Length > 0 ? seg.Reading : null, Scale = theme.HeadwordScale, Color = color, RubyColor = rubyColor });
        if (block.IsEmpty) block.Add(term.Expression, color, theme.HeadwordScale);
        return block;
    }

    private RichBlock BuildMeta()
    {
        var block = new RichBlock();
        if (config.ShowInflections && Result.Trace.Count > 0)
            block.Add(ThemePainter.Chip("« " + string.Join(" « ", Result.Trace), theme.InflectionChip, theme)).Add(" ");
        if (config.ShowFrequencies)
            foreach (var g in Result.Term.Frequencies)
                if (g.Values.Count > 0)
                    block.Add(ThemePainter.Chip($"{g.Dictionary}  {string.Join(", ", g.Values.Select(static v => v.Display).Distinct())}", theme.FrequencyChip, theme)).Add(" ");
        if (config.ShowLookupCounts && LookupCount is > 0)
            block.Add(ThemePainter.Chip($"looked up {LookupCount}×", theme.CountChip, theme));
        return block;
    }

    public TextHit? Draw(PopupManager manager, int depth, float width, HachidoriService service, Audio.AudioPlayer audio, LookupReply reply)
    {
        TextHit? hit = null;
        var style = ImGui.GetStyle();
        float buttonSize;
        using (DalamudServices.PluginInterface.UiBuilder.IconFontHandle.Push()) buttonSize = ImGui.GetFrameHeight();
        var showKnown = !IsKanji && config.MiningHighlightEnabled && config.MiningHighlightShowKnownButton && manager.Highlights is not null;
        var showIgnore = !IsKanji && config.MiningHighlightEnabled && config.MiningHighlightShowIgnoreButton && manager.Highlights is not null;
        var btnCount = (IsKanji ? 3 : 4) + (showKnown ? 1 : 0) + (showIgnore ? 1 : 0);
        var btnsW = buttonSize * btnCount + style.ItemSpacing.X * (btnCount - 1);
        var start = ImGui.GetCursorPos();

        ImGui.SetCursorPos(new Vector2(start.X + MathF.Max(0f, width - btnsW), start.Y + ImGui.GetFontSize() * 0.6f));
        DrawButtons(manager, service, audio, buttonSize);
        ImGui.SetCursorPos(start);

        hit = RichText.Draw(Headword, MathF.Max(60f, width - btnsW - style.ItemSpacing.X), manager.HighlightFor(Headword, depth)) ?? hit;
        if (!Meta.IsEmpty) hit = RichText.Draw(Meta, width, null, false) ?? hit;
        if (config.ShowPitchAccent && !IsKanji) DrawPitch(width);

        if (AnkiMessage is { Length: > 0 })
        {
            ImGui.PushTextWrapPos(0f);
            ImGui.TextColored(Anki == AnkiState.Error ? new Vector4(1f, 0.5f, 0.5f, 1f) : new Vector4(0.6f, 0.9f, 0.6f, 1f), AnkiMessage);
            ImGui.PopTextWrapPos();
        }
        if (audio.LastError is { Length: > 0 } audioErr) ImGui.TextWrapped($"Audio: {audioErr}");

        var blurred = !Revealed && BlurUntil is { } until && DateTime.UtcNow < until;
        var defsStart = ImGui.GetCursorScreenPos();
        var section = theme.IsPlugin ? null : theme.Section;
        for (var g = 0; g < Definitions.Count; g++)
        {
            var (header, blocks) = Definitions[g];
            var top = ImGui.GetCursorScreenPos();
            var pad = Vector4.Zero;
            var innerW = width;
            if (section is not null)
            {
                pad = section.Padding * theme.Scale;
                ImGui.Dummy(new Vector2(1, 3 * theme.Scale));
                top = ImGui.GetCursorScreenPos();
                if (sectionHeights.TryGetValue(g, out var h)) ThemePainter.Paint(ImGui.GetWindowDrawList(), top, top + new Vector2(width, h), section, theme.Scale);
                ImGui.Dummy(new Vector2(1, MathF.Max(pad.X, 2)));
                pad.W = MathF.Max(pad.W, 4 * theme.Scale);
                pad.Y = MathF.Max(pad.Y, 4 * theme.Scale);
                ImGui.Indent(pad.W);
                innerW = width - pad.W - pad.Y;
            }
            if (header is not null) RichText.Draw(header, innerW, null, false);
            foreach (var block in blocks)
            {
                if (block.Image is { } img) { manager.Images.Draw(img, reply.Generation, innerW); continue; }
                hit = RichText.Draw(block, innerW, manager.HighlightFor(block, depth), !blurred) ?? hit;
            }
            if (section is not null)
            {
                ImGui.Unindent(pad.W);
                ImGui.Dummy(new Vector2(1, MathF.Max(pad.Z, 2)));
                sectionHeights[g] = ImGui.GetCursorScreenPos().Y - top.Y;
            }
        }

        if (blurred)
        {
            var max = new Vector2(defsStart.X + width, ImGui.GetCursorScreenPos().Y);
            var draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(defsStart, max, ImGui.GetColorU32(ImGuiCol.PopupBg) | 0xFF000000, 6f);
            var label = $"Recall it first: looked up {LookupCount}×. Click to reveal.";
            var wrapW = MathF.Max(40f, width - 16f);
            draw.AddText(ImGui.GetFont(), ImGui.GetFontSize(), (defsStart + max - ImGui.CalcTextSize(label, false, wrapW)) * 0.5f, ImGui.GetColorU32(ImGuiCol.TextDisabled), label, wrapW);
            if (ImGui.IsMouseHoveringRect(defsStart, max) && ImGui.IsWindowHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left)) Revealed = true;
        }
        return hit;
    }

    private void DrawButtons(PopupManager manager, HachidoriService service, Audio.AudioPlayer audio, float buttonSize)
    {
        var term = Result.Term;
        using var iconFont = DalamudServices.PluginInterface.UiBuilder.IconFontHandle.Push();
        if (IconButton(FontAwesomeIcon.VolumeUp, "Play pronunciation (Hachidori audio sources)", buttonSize)) audio.PlayTerm(service, term.Expression, term.Reading);
        ImGui.SameLine();
        var (icon, tip, enabled) = Anki switch
        {
            AnkiState.Checking or AnkiState.Unknown => (FontAwesomeIcon.Spinner, "Checking Anki…", false),
            AnkiState.Ready => (FontAwesomeIcon.Plus, "Add to Anki with your Hachidori Template", true),
            AnkiState.Duplicate => (FontAwesomeIcon.Search, "Already in Anki: view the note (Shift-click to add anyway)", true),
            AnkiState.Busy => (FontAwesomeIcon.Spinner, "Saving to Anki…", false),
            AnkiState.Added when Saving => (FontAwesomeIcon.Check, "Saved — finishing in Anki", false),
            AnkiState.Added => (FontAwesomeIcon.Check, "Added: view the note in Anki", true),
            _ => (FontAwesomeIcon.ExclamationTriangle, AnkiMessage ?? "Anki is unavailable", true),
        };
        using (ImRaii.Disabled(!enabled)) if (IconButton(icon, tip, buttonSize)) OnAnkiClicked?.Invoke(this, ImGui.GetIO().KeyShift);
        ImGui.SameLine();
        if (IconButton(FontAwesomeIcon.Copy, "Copy headword", buttonSize)) ImGui.SetClipboardText(term.Expression);
        if (!IsKanji)
        {
            ImGui.SameLine();
            using (ImRaii.Disabled(manager.NpcImages.Busy || !manager.NpcImages.Available))
                if (IconButton(FontAwesomeIcon.Camera, manager.NpcImages.Available
                        ? "Attach an NPC picture in Hachidori: capture, drag around the NPC, release to save. Replaces your previous picture for this name and reading. All pictures share one dictionary; /hachidori pictures lists them."
                        : "NPC pictures require a connected Hachidori host with dictionary upload support.", buttonSize))
                    manager.NpcImages.Start(term);

            if (config.MiningHighlightEnabled && manager.Highlights is { } hl)
            {
                if (config.MiningHighlightShowKnownButton)
                {
                    ImGui.SameLine();
                    var known = hl.IsWordMarkedKnown(term.Expression, term.Reading);
                    var knownTip = known
                        ? (config.MiningHighlightSyncKnownToJiten ? "Marked as known on FFXIV & Jiten.moe (click to undo)" : "Marked as known (click to undo)")
                        : (config.MiningHighlightSyncKnownToJiten ? "Mark word as known (also syncs to Jiten.moe)" : "Mark word as known in highlighting");
                    using var dimKnown = known ? ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled)) : null;
                    if (IconButton(FontAwesomeIcon.CheckCircle, knownTip, buttonSize))
                    {
                        var added = hl.ToggleKnownWord(term.Expression, term.Reading);
                        manager.OnVocabActionNotice?.Invoke(added ? $"Marked {term.Expression} as known" : $"Removed {term.Expression} from known");
                    }
                }
                if (config.MiningHighlightShowIgnoreButton)
                {
                    ImGui.SameLine();
                    var ignored = hl.IsWordIgnored(term.Expression, term.Reading);
                    var ignoreTip = ignored
                        ? (config.MiningHighlightSyncIgnoreToJiten ? "Ignored for highlighting & Jiten.moe (click to un-ignore)" : "Ignored for highlighting (click to un-ignore)")
                        : (config.MiningHighlightSyncIgnoreToJiten ? "Ignore word in highlighting & blacklist on Jiten.moe" : "Ignore word in highlighting");
                    using var dim = ignored ? ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled)) : null;
                    if (IconButton(FontAwesomeIcon.Ban, ignoreTip, buttonSize))
                    {
                        var added = hl.ToggleIgnoreWord(term.Expression, term.Reading);
                        manager.OnVocabActionNotice?.Invoke(added ? $"Ignored {term.Expression}" : $"Un-ignored {term.Expression}");
                    }
                }
            }
        }
    }

    private static bool IconButton(FontAwesomeIcon icon, string tooltip, float size)
    {
        var clicked = ImGui.Button(icon.ToIconString(), new Vector2(size));
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            using (DalamudServices.PluginInterface.UiBuilder.DefaultFontHandle.Push()) ImGui.SetTooltip(tooltip);
        return clicked;
    }

    private void DrawPitch(float width)
    {
        if (pitchMorae.Count == 0 || pitchItems.Count == 0) return;
        var font = ImGui.GetFont();
        var size = ImGui.GetFontSize();
        var (labelFont, labelSize) = RichText.Sized(size * 0.8f);
        var draw = ImGui.GetWindowDrawList();
        uint textCol = ImGui.GetColorU32(ImGuiCol.Text), disCol = ImGui.GetColorU32(ImGuiCol.TextDisabled), pitchCol = CssColor.ToAbgr(theme.PitchLine);
        var x0 = ImGui.GetCursorScreenPos().X;
        var lineStart = true;

        Span<float> widths = pitchMorae.Count <= 32 ? stackalloc float[pitchMorae.Count] : new float[pitchMorae.Count];
        var moraeW = 0f;
        for (var i = 0; i < pitchMorae.Count; i++) moraeW += widths[i] = RichText.Measure(font, size, pitchMorae[i]);

        foreach (var (pitch, label, dict) in pitchItems)
        {
            var total = moraeW + RichText.Measure(labelFont, labelSize, label) + size * 0.8f;
            if (!lineStart && ImGui.GetCursorScreenPos().X + total > x0 + width) ImGui.NewLine();
            var pos = ImGui.GetCursorScreenPos();
            float top = pos.Y + 3f, x = pos.X;
            for (var i = 0; i < pitchMorae.Count; i++)
            {
                draw.AddText(font, size, new Vector2(x, top + 2), textCol, pitchMorae[i]);
                if (Japanese.IsMoraHigh(i, pitch))
                {
                    draw.AddLine(new Vector2(x, top), new Vector2(x + widths[i], top), pitchCol, 2f);
                    if (!Japanese.IsMoraHigh(i + 1, pitch)) draw.AddLine(new Vector2(x + widths[i], top), new Vector2(x + widths[i], top + size * 0.45f), pitchCol, 2f);
                }
                if (pitch.Nasal.Length > 0 && pitch.Nasal.Contains(i + 1)) draw.AddCircle(new Vector2(x + widths[i] - 2, top + 4), 2.5f, pitchCol);
                x += widths[i];
            }
            draw.AddText(labelFont, labelSize, new Vector2(x + size * 0.2f, top + 2 + size * 0.15f), disCol, label);
            ImGui.Dummy(new Vector2(total, size * 1.35f));
            if (ImGui.IsItemHovered() && dict.Length > 0)
                using (DalamudServices.PluginInterface.UiBuilder.DefaultFontHandle.Push()) ImGui.SetTooltip(dict);
            ImGui.SameLine();
            lineStart = false;
        }
        if (!lineStart) ImGui.NewLine();
    }
}
