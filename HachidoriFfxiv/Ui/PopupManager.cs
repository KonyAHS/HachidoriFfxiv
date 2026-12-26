using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Rendering;
using HachidoriFfxiv.Rendering.Css;

namespace HachidoriFfxiv.Ui;

/// <summary>Yomitan-style popups with nesting, WebView2 delegation, Anki preflight/mining, and controller support.</summary>
public sealed class PopupManager : IDisposable, Capture.INativeHoverSink
{
    private static readonly string[] PopupWindowIds = Enumerable.Range(0, 8).Select(static i => $"##hachidori-ffxiv-popup-{i}").ToArray();

    private readonly Configuration config;
    private readonly HachidoriService service;
    private readonly Audio.AudioPlayer audio;
    private readonly Fonts fonts;
    private readonly List<PopupLayer> layers = new();
    private readonly ConcurrentQueue<(string Expression, string Reading)> pendingNpcCaptures = new();
    private readonly Media.PendingAttachments attachments = new();

    private PendingHit? frameHit;
    private DateTime ankiStatusAt = DateTime.MinValue, webSustainedAt = DateTime.MinValue, mouseMovedAt = DateTime.MinValue;
    private Task<AnkiStatus>? ankiStatus;
    private RichBlock? webSourceBlock;
    private int webSourceIndex = -1, webLastOffset = -1, sustainDepth = -1;
    private string? webLastSentence, webLastTitle;
    private long? webLastLineId;
    private float webLastAnchorY = float.NaN;
    private (int Depth, RichBlock Block, int Index)? webNestedLast;
    private bool wasWebViewActive, controllerActive;
    private Vector2 lastMouse;

    public PopupManager(Configuration config, HachidoriService service, Audio.AudioPlayer audio, Fonts fonts)
    {
        (this.config, this.service, this.audio, this.fonts) = (config, service, audio, fonts);
        (Images, NpcImages, Themes) = (new DictionaryImages(service), new NpcImageCapture(service), new PopupThemeProvider(config, service));
        Action resetAnki = () => ankiStatusAt = DateTime.MinValue;
        service.Link.WordStatusChanged += resetAnki;
        service.Link.ConnectionChanged += resetAnki;
        service.CacheCleared += resetAnki;
    }

    public WebView.WebViewPopupController? WebView { get; set; }
    public bool UsingWebView => WebView is { Active: true };
    public bool AnyOpen => UsingWebView ? WebView!.AnyOpen : layers.Any(static l => l.Visible);
    public DictionaryImages Images { get; }
    public NpcImageCapture NpcImages { get; }
    public PopupThemeProvider Themes { get; }
    public Media.MediaMiner? Media { get; set; }
    public Stats.StatsTracker? Stats { get; set; }
    public Vocab.MiningHighlightService? Highlights { get; set; }
    public Action<string>? OnVocabActionNotice { get; set; }

    /// <summary>Reports what happened after the card already showed as saved.</summary>
    public Action<string, double>? OnMiningNotice { get; set; }

    public bool ContainsMouse(Vector2 mouse) => UsingWebView ? WebView!.ContainsScreenPoint(mouse) : layers.Any(l => l.Visible && l.Contains(mouse));
    public void QueueNpcCapture(string expression, string reading) { if (!string.IsNullOrWhiteSpace(expression)) pendingNpcCaptures.Enqueue((expression, reading)); }
    public void CloseAll() { layers.Clear(); frameHit = null; sustainDepth = -1; ClearWebSource(); WebView?.CloseAll(); }
    public void Dispose() { CloseAll(); WebView?.Dispose(); Images.Dispose(); NpcImages.Dispose(); }

    private void ClearWebSource() => (webSourceBlock, webSourceIndex, webLastOffset, webLastSentence, webLastTitle, webLastLineId, webLastAnchorY, webNestedLast) = (null, -1, -1, null, null, null, float.NaN, null);

    internal sealed record PendingHit(TextHit Hit, int Depth, ScanContext Context, bool Kanji, int? TokenEnd = null, bool Forced = false, bool KeepPrevious = true);

    // ------------------------------------------------------------ controller

    public bool ControllerActive { get => controllerActive; set { if (controllerActive != value) { controllerActive = value; WebView?.SetControllerMode(value); } } }
    private bool MouseRecentlyMoved => (DateTime.UtcNow - mouseMovedAt).TotalSeconds < 0.75;
    public void Sustain(int depth) => sustainDepth = Math.Max(sustainDepth, depth);
    public int VisibleCount => UsingWebView ? WebView!.VisibleCount : layers.TakeWhile(static l => l.Visible).Count();
    public bool HasScanTargets(int depth) => UsingWebView ? WebView!.GetScanTargets(depth).Count > 0 : ScanImGuiBlocks(depth).Count > 0;
    public void SetWebControllerCursor(IReadOnlyList<(Vector2 Min, Vector2 Max)>? segments, string? colorCss = null) { if (UsingWebView) WebView!.SetControllerCursor(segments, colorCss); }
    public void MineSelected(int depth) { if (UsingWebView) WebView!.SendCommand("addNote"); else SelectedEntry(depth)?.RequestAnki(); }
    public void PlaySelected(int depth) { if (UsingWebView) WebView!.SendCommand("playAudio"); else if (SelectedEntry(depth) is { } e) audio.PlayTerm(service, e.Result.Term.Expression, e.Result.Term.Reading); }
    public void MarkKnownSelected(int depth)
    {
        if (UsingWebView) { WebView!.SendCommand("markKnown"); return; }
        if (SelectedEntry(depth) is { IsKanji: false } e && Highlights is not null)
        {
            var term = e.Result.Term;
            var known = Highlights.ToggleKnownWord(term.Expression, term.Reading);
            OnVocabActionNotice?.Invoke(known ? $"Marked {term.Expression} as known" : $"Removed {term.Expression} from known");
        }
    }
    public void IgnoreSelected(int depth)
    {
        if (UsingWebView) { WebView!.SendCommand("ignoreWord"); return; }
        if (SelectedEntry(depth) is { IsKanji: false } e && Highlights is not null)
        {
            var term = e.Result.Term;
            var ignored = Highlights.ToggleIgnoreWord(term.Expression, term.Reading);
            OnVocabActionNotice?.Invoke(ignored ? $"Ignored {term.Expression}" : $"Un-ignored {term.Expression}");
        }
    }
    public void Scroll(int depth, float pixels) { if (UsingWebView) WebView!.ScrollPopup(depth, pixels); else if (depth < layers.Count) layers[depth].PendingScroll += pixels; }

    public (Vector2 Min, Vector2 Max)? LayerRect(int depth) =>
        UsingWebView ? WebView!.PopupRectScreen(depth)
        : depth < layers.Count && layers[depth].Visible ? (layers[depth].WindowPos, layers[depth].WindowPos + layers[depth].WindowSize) : null;

    private List<RichBlock> ScanImGuiBlocks(int depth) =>
        depth >= layers.Count || layers[depth].Showing is not { } shown ? []
        : shown.Entries.SelectMany(static e => e.Definitions).SelectMany(static d => d.Blocks).Where(static b => b.Image is null && !b.IsEmpty).ToList();

    public IReadOnlyList<(RichBlock Block, IReadOnlyList<(int Index, Vector2 Min, Vector2 Max)> Cells)> ScanTargets(int depth)
    {
        if (UsingWebView) return WebView!.GetScanTargets(depth);
        var result = new List<(RichBlock, IReadOnlyList<(int, Vector2, Vector2)>)>();
        foreach (var block in ScanImGuiBlocks(depth))
            if (RichText.GlyphRects(block) is { Count: > 0 } cells) result.Add((block, cells));
        return result;
    }

    public void SelectEntry(int depth, int delta)
    {
        if (UsingWebView) { WebView!.SendCommand(delta >= 0 ? "nextEntry" : "previousEntry"); return; }
        if (depth >= layers.Count || layers[depth].Showing is not { Entries.Count: > 0 } shown) return;
        layers[depth].SelectedEntry = Math.Clamp(layers[depth].SelectedEntry + delta, 0, shown.Entries.Count - 1);
        layers[depth].ScrollToSelected = true;
    }

    public EntryView? SelectedEntry(int depth) =>
        depth < layers.Count && layers[depth].Showing is { Entries.Count: > 0 } shown
            ? shown.Entries[Math.Clamp(layers[depth].SelectedEntry, 0, shown.Entries.Count - 1)] : null;

    public void CloseFrom(int depth)
    {
        if (frameHit is { } pending && pending.Depth >= depth) frameHit = null;
        sustainDepth = Math.Min(sustainDepth, depth - 1);
        if (UsingWebView)
        {
            if (depth <= 0) CloseAll();
            else { if (webNestedLast is { } nested && nested.Depth >= depth) webNestedLast = null; WebView!.CloseFrom(depth); }
            return;
        }
        if (depth < layers.Count) layers.RemoveRange(depth, layers.Count - depth);
    }

    void Capture.INativeHoverSink.Report(TextHit? hit, int depth, Func<RichBlock, int, ScanContext>? context, bool keepPrevious) =>
        Report(hit, depth, context, forced: false, keepPrevious: keepPrevious);

    public void Report(TextHit? hit, int depth, Func<RichBlock, int, ScanContext>? context = null, bool forced = false, bool keepPrevious = true, bool bypassTokenize = false)
    {
        if (hit is not { } h || (ControllerActive && !forced && (!MouseRecentlyMoved || !config.ControllerAutoScan))) return;
        int? tokenEnd = null;
        if (config.TokenizedHover && !bypassTokenize)
        {
            var task = service.SegmentAsync(h.Block.ScanText);
            if (!task.IsCompleted) { if (UsingWebView && !keepPrevious && h.Block != webSourceBlock) webSourceBlock = null; return; }
            if (task.IsCompletedSuccessfully && WordSpan.At(task.Result, h.CharIndex) is { } span) (h, tokenEnd) = (h with { CharIndex = span.Start }, span.End);
            else if (task.IsFaulted) _ = task.Exception;
        }
        var ctx = context?.Invoke(h.Block, h.CharIndex) ?? new ScanContext(h.Block.ScanText, h.CharIndex, config.DocumentTitle);
        frameHit = new PendingHit(h, depth, ctx, false, tokenEnd, forced, keepPrevious);
    }

    public void OpenQuery(string text, bool kanji = false)
    {
        var (block, mouse) = (new RichBlock().Add(text), ImGui.GetMousePos());
        if (UsingWebView)
        {
            (webSourceBlock, webSourceIndex, webLastSentence, webLastOffset, webLastTitle, webSustainedAt) = (block, 0, text, 0, config.DocumentTitle, DateTime.UtcNow);
            WebView!.ShowLookup(text, 0, mouse, mouse + new Vector2(16, 20), config.DocumentTitle, text.Length);
            return;
        }
        layers.Clear();
        StartLayer(new PendingHit(new TextHit(block, 0, mouse, mouse + new Vector2(1, 16)), 0, new ScanContext(text, 0, config.DocumentTitle), kanji), text);
    }

    public (int Start, int End)? HighlightFor(RichBlock block, int depth)
    {
        if (UsingWebView)
            return depth == 0 && block == webSourceBlock && webSourceIndex >= 0 && WebView!.AnyOpen
                ? (webSourceIndex, webSourceIndex + Math.Max(1, SourceLengthForMatch(block.ScanText, webSourceIndex, Math.Max(1, WebView.MatchedLength)))) : null;
        return depth < layers.Count && layers[depth] is { Visible: true } layer && layer.Source == block
            ? (layer.SourceIndex, layer.SourceIndex + Math.Max(1, layer.MatchLength)) : null;
    }

    private bool ModifierHeld() => config.ScanModifier switch { ScanModifier.Shift => ImGui.GetIO().KeyShift, ScanModifier.Ctrl => ImGui.GetIO().KeyCtrl, ScanModifier.Alt => ImGui.GetIO().KeyAlt, _ => true };
    private bool ShouldScanAt(string text, int index) => index < text.Length && (!config.ScanOnlyJapanese || Japanese.IsJapanese(Japanese.CodePointAt(text, index)));

    public void Draw()
    {
        Images.FlushPendingDisposals();
        while (pendingNpcCaptures.TryDequeue(out var req)) NpcImages.Start(new TermInfo { Expression = req.Expression, Reading = req.Reading });
        Themes.Update();
        var (mouse, now, usingWeb) = (ImGui.GetMousePos(), DateTime.UtcNow, UsingWebView);
        WebView?.Draw(mouse);

        if (usingWeb != wasWebViewActive)
        {
            wasWebViewActive = usingWeb; audio.Stop(); layers.Clear(); ClearWebSource();
            if (usingWeb && controllerActive) WebView?.SetControllerMode(true);
            else if (!usingWeb) WebView?.CloseAll();
        }
        if (Vector2.DistanceSquared(mouse, lastMouse) > 4) (lastMouse, mouseMovedAt) = (mouse, now);

        var hit = frameHit; frameHit = null;
        if (usingWeb) { DrawWebView(mouse, now, hit); return; }

        var theme = PopupTheme.Current;
        theme.Scale = ImGuiHelpers.GlobalScale * config.PopupFontSize / MathF.Max(8f, theme.BaseFontPx);

        if (hit is not null && hit.Depth <= layers.Count && hit.Depth < config.MaxPopupDepth)
        {
            var (text, index, existing) = (hit.Hit.Block.ScanText, hit.Hit.CharIndex, hit.Depth < layers.Count ? layers[hit.Depth] : null);
            var sameSpot = existing is not null && existing.Source == hit.Hit.Block && existing.SourceIndex == index && existing.IsKanji == hit.Kanji;
            var insideMatch = existing is not null && existing.Source == hit.Hit.Block && index >= existing.SourceIndex && index < existing.SourceIndex + Math.Max(1, existing.MatchLength);
            var scanning = hit.Forced || ModifierHeld();
            if (sameSpot || (insideMatch && !scanning)) { existing!.SustainedAt = now; if (sameSpot) existing.MoveAnchor(hit.Hit); }
            else if (scanning && ShouldScanAt(text, index)) { var q = Slice(text, index, hit.Kanji ? 1 : config.ScanLength); if (q.Length > 0) StartLayer(hit, q); }
            else if (insideMatch) existing!.SustainedAt = now;
        }

        for (var i = 0; i < layers.Count; i++) layers[i].Poll(this);
        for (var i = 0; i < layers.Count; i++) if (layers[i].Dead) { layers.RemoveRange(i, layers.Count - i); break; }

        var mouseInsideAnyLayer = false;
        for (var i = layers.Count - 1; i >= 0; i--)
            if (layers[i].Visible && layers[i].Contains(mouse)) { mouseInsideAnyLayer = true; for (var j = 0; j <= i; j++) layers[j].SustainedAt = now; break; }

        if (sustainDepth >= 0) { for (var j = 0; j <= Math.Min(sustainDepth, layers.Count - 1); j++) layers[j].SustainedAt = now; sustainDepth = -1; }
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && layers.Count > 0 && !mouseInsideAnyLayer && hit is not { Depth: 0 }) layers.Clear();

        for (var i = layers.Count - 1; i >= 0; i--)
        {
            var (layer, idle) = (layers[i], (now - layers[i].SustainedAt).TotalSeconds);
            if ((layer.Visible && (i > 0 || config.AutoHideRootPopup) && idle > config.HideDelaySeconds) || (!layer.Visible && idle > 2))
                layers.RemoveRange(i, layers.Count - i);
        }

        using (fonts.Popup.Push())
            for (var i = 0; i < layers.Count; i++) if (layers[i].Visible) DrawLayer(layers[i], i);
    }

    private void DrawWebView(Vector2 mouse, DateTime now, PendingHit? hit)
    {
        var wv = WebView!;
        if (hit is { Depth: 0 })
        {
            var (text, index) = (hit.Hit.Block.ScanText, hit.Hit.CharIndex);
            var matchSpan = SourceLengthForMatch(text, Math.Max(0, webSourceIndex), Math.Max(1, wv.MatchedLength));
            var sameSpot = (webSourceBlock is not null && hit.Hit.Block == webSourceBlock && index == webSourceIndex)
                || (webLastSentence is not null && hit.Context.MatchOffset == webLastOffset && hit.Context.LineId == webLastLineId
                    && string.Equals(hit.Context.Sentence, webLastSentence, StringComparison.Ordinal) && string.Equals(hit.Context.DocumentTitle, webLastTitle, StringComparison.Ordinal));
            var insideMatch = wv.AnyOpen && hit.Hit.Block == webSourceBlock && index >= webSourceIndex && index < webSourceIndex + Math.Max(1, matchSpan);
            var (scanning, tokenLen) = (hit.Forced || ModifierHeld(), hit.TokenEnd is { } end && end > index ? end - index : 1);

            if (sameSpot)
            {
                (webSourceBlock, webSourceIndex, webSustainedAt) = (hit.Hit.Block, index, now);
                if (wv.AnyOpen && !wv.ContainsScreenPoint(mouse) && !float.IsNaN(webLastAnchorY) && MathF.Abs(hit.Hit.Min.Y - webLastAnchorY) > 10f)
                    { webLastAnchorY = hit.Hit.Min.Y; wv.ShowLookup(hit.Context.Sentence, hit.Context.MatchOffset, hit.Hit.Min, hit.Hit.Max, hit.Context.DocumentTitle, tokenLen, hit.Context.LineId); }
            }
            else if (insideMatch && !scanning) webSustainedAt = now;
            else if (scanning && ShouldScanAt(text, index))
            {
                (webSourceBlock, webSourceIndex, webLastSentence, webLastOffset, webLastTitle, webLastLineId, webLastAnchorY, webSustainedAt) =
                    (hit.Hit.Block, index, hit.Context.Sentence, hit.Context.MatchOffset, hit.Context.DocumentTitle, hit.Context.LineId, hit.Hit.Min.Y, now);
                wv.ShowLookup(hit.Context.Sentence, hit.Context.MatchOffset, hit.Hit.Min, hit.Hit.Max, hit.Context.DocumentTitle, tokenLen, hit.Context.LineId);
            }
            else if (insideMatch) webSustainedAt = now;
        }
        else if (hit is not null && hit.Depth > 0 && hit.Depth <= config.MaxPopupDepth)
        {
            webSustainedAt = now;
            if ((hit.Forced || ModifierHeld()) && ShouldScanAt(hit.Hit.Block.ScanText, hit.Hit.CharIndex))
            {
                var key = (hit.Depth, hit.Hit.Block, hit.Hit.CharIndex);
                if (webNestedLast != key) { webNestedLast = key; wv.ScanPopupAt(hit.Depth - 1, (hit.Hit.Min + hit.Hit.Max) * 0.5f); }
            }
        }

        if (wv.AnyOpen && (wv.ContainsScreenPoint(mouse) || wv.IsPointerCaptured)) webSustainedAt = now;
        if (sustainDepth >= 0) { webSustainedAt = now; sustainDepth = -1; }
        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && wv.AnyOpen && !wv.ContainsScreenPoint(mouse) && !wv.IsPointerCaptured && hit is not { Depth: 0 }) { ClearWebSource(); wv.CloseAll(); }

        var idle = (now - webSustainedAt).TotalSeconds;
        if (wv.AnyOpen && config.AutoHideRootPopup && idle > config.HideDelaySeconds) { ClearWebSource(); wv.CloseAll(); }
        else if (!wv.AnyOpen && webLastSentence is not null && idle > Math.Max(0.35, config.HideDelaySeconds)) ClearWebSource();
    }

    private static bool TrySkipSingleLineBreak(string text, ref int end)
    {
        if (text[end] is not ('\r' or '\n')) return false;
        var next = end + 1 + (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? 1 : 0);
        if (next < text.Length && text[next] is '\r' or '\n') return false;
        end = next;
        return true;
    }

    private static string Slice(string text, int index, int codepoints)
    {
        var sb = new StringBuilder(Math.Min(codepoints * 2, Math.Max(0, text.Length - index)));
        for (int end = index, count = 0; count < codepoints && end < text.Length;)
        {
            if (text[end] is '\r' or '\n') { if (!TrySkipSingleLineBreak(text, ref end)) break; continue; }
            var step = char.IsHighSurrogate(text[end]) && end + 1 < text.Length ? 2 : 1;
            sb.Append(text, end, step); end += step; count++;
        }
        return sb.ToString();
    }

    internal static int SourceLengthForMatch(string text, int index, int matchedChars)
    {
        if (matchedChars <= 0 || index >= text.Length) return 0;
        var end = index;
        for (var rem = matchedChars; rem > 0 && end < text.Length;) { if (text[end] is '\r' or '\n') { if (!TrySkipSingleLineBreak(text, ref end)) break; continue; } end++; rem--; }
        return end - index;
    }

    private void StartLayer(PendingHit hit, string query)
    {
        var depth = hit.Depth;
        if (depth < 0 || depth >= config.MaxPopupDepth || depth > layers.Count || string.IsNullOrEmpty(query)) return;
        var previous = depth < layers.Count ? layers[depth] : null;
        if (previous is not null) layers.RemoveRange(depth, layers.Count - depth);
        var lookup = hit.Kanji ? service.KanjiAsync(query[..Math.Min(query.Length, char.IsHighSurrogate(query[0]) ? 2 : 1)]) : service.LookupAsync(query);
        layers.Add(new PopupLayer(hit, PrepareLookupAsync(lookup, config)) { Previous = hit.KeepPrevious && previous is { Visible: true } ? previous : null });
    }

    private static Task<(LookupReply Reply, List<EntryView> Entries)> PrepareLookupAsync(Task<LookupReply> lookup, Configuration cfg)
    {
        if (lookup.IsCompleted)
            return Task.Run(() => BuildEntries(lookup.GetAwaiter().GetResult(), cfg));
        return AwaitAndBuildAsync(lookup, cfg);

        static async Task<(LookupReply Reply, List<EntryView> Entries)> AwaitAndBuildAsync(Task<LookupReply> task, Configuration c) =>
            BuildEntries(await task.ConfigureAwait(false), c);

        static (LookupReply Reply, List<EntryView> Entries) BuildEntries(LookupReply reply, Configuration c)
        {
            if (reply.Results.Count == 0) return (reply, []);
            var entries = new List<EntryView>(reply.Results.Count);
            for (var i = 0; i < reply.Results.Count; i++) entries.Add(new EntryView(reply.Results[i], c, reply.IsKanji));
            return (reply, entries);
        }
    }

    // --------------------------------------------------------------- drawing

    private void DrawLayer(PopupLayer layer, int depth)
    {
        var (shown, vp, scale) = (layer.Showing, ImGui.GetMainViewport(), ImGuiHelpers.GlobalScale);
        float width = Math.Min(config.PopupWidth * scale, Math.Max(240f, vp.Size.X - 16f)), maxHeight = Math.Min(config.PopupMaxHeight * scale, Math.Max(160f, vp.Size.Y - 24f));
        var height = Math.Clamp(layer.ContentHeight > 0 ? layer.ContentHeight : maxHeight, 40f, maxHeight);

        var pos = new Vector2(layer.AnchorMin.X, layer.AnchorMax.Y + 4);
        if (pos.Y + height > vp.Pos.Y + vp.Size.Y && layer.AnchorMin.Y - 4 - height >= vp.Pos.Y) pos.Y = layer.AnchorMin.Y - 4 - height;
        pos = new Vector2(Math.Clamp(pos.X, vp.Pos.X, Math.Max(vp.Pos.X, vp.Pos.X + vp.Size.X - width)), Math.Clamp(pos.Y, vp.Pos.Y, Math.Max(vp.Pos.Y, vp.Pos.Y + vp.Size.Y - height)));

        ImGui.SetNextWindowPos(pos, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(width, height), ImGuiCond.Always);
        var theme = PopupTheme.Current;
        if (theme.IsPlugin) ImGui.SetNextWindowBgAlpha(config.PopupBackgroundAlpha);

        const ImGuiWindowFlags flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoFocusOnAppearing;
        var popupWinId = depth < PopupWindowIds.Length ? PopupWindowIds[depth] : $"##hachidori-ffxiv-popup-{depth}";
        using var window = new PopupWindowScope(popupWinId, flags, layer.FirstFrame);
        if (window.Visible)
        {
            (layer.WindowPos, layer.WindowSize) = (ImGui.GetWindowPos(), ImGui.GetWindowSize());
            var contentWidth = ImGui.GetContentRegionAvail().X;
            if (layer.ResetScroll) { ImGui.SetScrollY(0); layer.ResetScroll = false; layer.SelectedEntry = 0; }
            if (layer.PendingScroll != 0) { ImGui.SetScrollY(Math.Clamp(ImGui.GetScrollY() + layer.PendingScroll, 0, ImGui.GetScrollMaxY())); layer.PendingScroll = 0; }

            if (shown?.Error is { } error) { ImGui.TextColored(new Vector4(1f, 0.55f, 0.55f, 1f), "Hachidori"); ImGui.TextWrapped(error); }
            else if (shown?.Reply is { } reply)
            {
                for (var e = 0; e < shown.Entries.Count; e++)
                {
                    if (e > 0) DrawEntrySeparator(theme, contentWidth);
                    var entry = shown.Entries[e];
                    using var entryId = ImRaii.PushId(e);
                    entry.TopY = ImGui.GetCursorPosY();
                    if (ControllerActive && e == layer.SelectedEntry && shown.Entries.Count > 1)
                    {
                        var (top, mx) = (ImGui.GetCursorScreenPos(), ImGui.GetStyle().WindowPadding.X * 0.6f);
                        ImGui.GetWindowDrawList().AddRectFilled(top - new Vector2(mx, 0), top - new Vector2(mx - 3, -ImGui.GetFontSize() * 2.2f), ImGui.GetColorU32(ImGuiCol.ScrollbarGrabActive), 2f);
                    }
                    if (layer.ScrollToSelected && e == layer.SelectedEntry) { ImGui.SetScrollY(Math.Max(0, entry.TopY - ImGui.GetStyle().WindowPadding.Y)); layer.ScrollToSelected = false; }

                    if (DrawEntry(theme, entry, depth, contentWidth, reply) is { } eh)
                    {
                        var kanji = eh.Block == entry.Headword && Japanese.IsKanji(Japanese.CodePointAt(eh.Block.ScanText, eh.CharIndex)) && (ImGui.IsMouseClicked(ImGuiMouseButton.Left) || ImGui.GetIO().KeyAlt);
                        if (kanji) frameHit = new PendingHit(eh, depth + 1, new ScanContext(shown.Context.Sentence, shown.Context.MatchOffset, config.DocumentTitle), true);
                        else if (eh.Block != entry.Headword) Report(eh, depth + 1, (b, i) => new ScanContext(b.ScanText, i, config.DocumentTitle));
                        else if (depth + 1 < layers.Count) layers[depth + 1].SustainedAt = DateTime.UtcNow;
                    }
                }
            }
            layer.ContentHeight = ImGui.GetCursorPosY() + ImGui.GetStyle().WindowPadding.Y;
        }
        layer.FirstFrame = false;
    }

    private static void DrawEntrySeparator(PopupTheme theme, float width)
    {
        if (theme.IsPlugin) { ImGui.Spacing(); ImGui.Separator(); ImGui.Spacing(); return; }
        ImGui.Dummy(new Vector2(1, 4 * theme.Scale));
        if (theme.Separator is { } color)
        {
            var (thickness, start) = (MathF.Max(1f, theme.SeparatorWidth * theme.Scale), ImGui.GetCursorScreenPos());
            ImGui.GetWindowDrawList().AddLine(start, start + new Vector2(width, 0), CssColor.ToAbgr(color), thickness);
            ImGui.Dummy(new Vector2(1, thickness));
        }
        ImGui.Dummy(new Vector2(1, 4 * theme.Scale));
    }

    private TextHit? DrawEntry(PopupTheme theme, EntryView entry, int depth, float width, LookupReply reply)
    {
        var card = theme.IsPlugin || !theme.Entry.HasPaint ? null : theme.Entry;
        if (card is null) return entry.Draw(this, depth + 1, width, service, audio, reply);
        var (scale, top, pad) = (theme.Scale, ImGui.GetCursorScreenPos(), card.Padding * theme.Scale);
        if (entry.CardHeight > 0) ThemePainter.Paint(ImGui.GetWindowDrawList(), top, top + new Vector2(width, entry.CardHeight), card, scale);
        ImGui.Dummy(new Vector2(1, MathF.Max(pad.X, 2 * scale)));
        if (pad.W > 0) ImGui.Indent(pad.W);
        var hit = entry.Draw(this, depth + 1, width - pad.W - pad.Y, service, audio, reply);
        if (pad.W > 0) ImGui.Unindent(pad.W);
        ImGui.Dummy(new Vector2(1, MathF.Max(pad.Z, 2 * scale)));
        entry.CardHeight = ImGui.GetCursorScreenPos().Y - top.Y;
        return hit;
    }

    // ------------------------------------------------------------- lookups & Anki

    private void OnLoaded(LookupState state)
    {
        if (state.Reply is not { } reply || state.Entries.Count == 0) return;
        var first = state.Entries[0];
        if (!reply.IsKanji) Stats?.RecordLookup(first.Result);

        if (config.ShowLookupCounts && service.OptionBool("showLookupCounts", true) && !reply.IsKanji)
        {
            var term = first.Result.Term;
            _ = service.LookupStatsAsync(term.Expression, term.Reading, record: true).ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully) return;
                first.SetLookupCount(t.Result);
                if (config.HonourDefinitionBlur && service.OptionBool("definitionBlurCountEnabled", false) && t.Result is { } count && count >= service.OptionNumber("definitionBlurThreshold", 5))
                    first.BlurUntil = DateTime.UtcNow.AddMilliseconds(service.OptionNumber("definitionBlurDelayMs", 3000));
            }, TaskScheduler.Default);
        }

        if (config.AutoPlayAudio && !reply.IsKanji) audio.PlayTerm(service, first.Result.Term.Expression, first.Result.Term.Reading);
        foreach (var entry in state.Entries) entry.OnAnkiClicked += (e, force) => _ = MineAsync(state, e, force);
        _ = CheckAnkiEntriesAsync(state, state.Entries);
    }

    private Task<AnkiStatus> AnkiStatus()
    {
        if (ankiStatus is null || (DateTime.UtcNow - ankiStatusAt).TotalSeconds > 30 || ankiStatus.IsFaulted)
            (ankiStatus, ankiStatusAt) = (service.AnkiStatusAsync(), DateTime.UtcNow);
        return ankiStatus;
    }

    private async Task CheckAnkiEntriesAsync(LookupState state, IReadOnlyList<EntryView> entries)
    {
        if (entries.Count == 0) return;
        foreach (var e in entries) e.Anki = AnkiState.Checking;
        try
        {
            var status = await AnkiStatus().ConfigureAwait(false);
            if (!status.Available)
            {
                var err = status.Error ?? "Anki mining is unavailable in Hachidori.";
                if (entries.Count > 1) DiagnosticLog.Write("anki", $"Anki unavailable: {err}", DiagLevel.Warn);
                foreach (var e in entries) (e.Anki, e.AnkiMessage) = (AnkiState.Error, err);
                return;
            }
            var requests = entries.Select(e => e.MiningRequest = service.BuildMiningRequest(state.Reply!, e.Result, state.Context, status.ConfigKey)).ToList();
            if (entries.Count == 1) ApplyAnkiDecision(entries[0], await service.AnkiPreflightAsync(requests[0]).ConfigureAwait(false));
            else { var decisions = await service.AnkiPreflightManyAsync(requests).ConfigureAwait(false); for (var i = 0; i < entries.Count && i < decisions.Length; i++) ApplyAnkiDecision(entries[i], decisions[i]); }
        }
        catch (Exception ex) { foreach (var e in entries) (e.Anki, e.AnkiMessage) = (AnkiState.Error, ex.Message); }
    }

    private static void ApplyAnkiDecision(EntryView entry, AnkiDecision decision)
    {
        entry.Decision = decision;
        entry.Anki = decision.State switch { "duplicate" => AnkiState.Duplicate, "invalid" or "error" => AnkiState.Error, _ => decision.CanAdd ? AnkiState.Ready : AnkiState.Error };
        if (entry.Anki == AnkiState.Error) entry.AnkiMessage = decision.Error ?? "Anki rejected this note.";
    }

    private async Task MineAsync(LookupState state, EntryView entry, bool force)
    {
        if (entry.Saving) return;
        var showedAdded = false;
        try
        {
            if (entry.Anki is AnkiState.Added || (entry.Anki is AnkiState.Duplicate && !force))
            {
                var noteIds = entry.Decision?.NoteIds ?? [];
                // Anki drops field updates for a note that is open in its browser, so let the media land first.
                await attachments.WaitAsync(noteIds, TimeSpan.FromSeconds(8)).ConfigureAwait(false);
                await service.AnkiBrowseAsync(noteIds, entry.Result.Term.Expression, (await AnkiStatus().ConfigureAwait(false)).ConfigKey).ConfigureAwait(false);
                return;
            }
            if (entry.Anki is AnkiState.Error) { ankiStatusAt = DateTime.MinValue; await CheckAnkiEntriesAsync(state, [entry]).ConfigureAwait(false); return; }

            // Anki already said this note can be added, so show it as added now and roll back if the save fails.
            showedAdded = entry.Decision is { CanAdd: true };
            (entry.Saving, entry.Anki, entry.AnkiMessage) = (true, showedAdded ? AnkiState.Added : AnkiState.Busy, showedAdded ? null : "Saving to Anki…");
            var request = (JsonObject)(entry.MiningRequest ?? service.BuildMiningRequest(state.Reply!, entry.Result, state.Context, (await AnkiStatus().ConfigureAwait(false)).ConfigKey)).DeepClone();
            if (force) request["allowDuplicate"] = true;
            if (entry.Decision?.ClientSpeech is { } speech) request["clientSpeech"] = speech.DeepClone();

            ScreenshotMedia? screenshot = null;
            string? screenshotWarning = null;
            if (Media is not null && config.CaptureScreenshot && entry.Decision?.Screenshot == true)
            {
                try { screenshot = await Media.ScreenshotAsync(state.Context.LineId, state.Context.Sentence).ConfigureAwait(false); }
                catch (Exception ex) { screenshotWarning = $" Screenshot skipped: {ex.Message}"; }
            }

            var result = await service.AnkiSubmitAsync(request, screenshot).ConfigureAwait(false);
            if (result.State is "added" or "updated")
            {
                var (noteId, warnings) = (result.NoteIds.FirstOrDefault(), result.Warnings.Length > 0 ? " " + string.Join(" ", result.Warnings) : string.Empty);
                var added = $"{(result.State == "added" ? "Added" : "Updated")} note {noteId}.{screenshotWarning}{warnings}";
                (entry.Decision, entry.AnkiMessage, entry.Anki) = (result, added, AnkiState.Added);
                var expr = entry.Result.Term.Expression.Length > 0 ? entry.Result.Term.Expression : entry.Result.Matched;
                service.NotifyWordMined(expr, entry.Result.Term.Reading);
                DalamudServices.NotifyAnkiCardCreated(config.NotifyOnAnkiMine, expr, entry.Result.Term.Reading, updated: result.State == "updated");
                if (Media is { AttachesMedia: true } media && noteId != 0)
                {
                    entry.AnkiMessage = $"{added} Adding media…";
                    _ = attachments.Run(noteId, () => AttachMediaAsync(media, state, entry, noteId, added, screenshot));
                }
                else RecordMinedStats(noteId, entry.Result, state.Context, screenshot is not null, string.Empty);
                return;
            }
            if (result.State == "duplicate") (entry.Anki, entry.Decision, entry.AnkiMessage) = (AnkiState.Duplicate, result, "Already in Anki.");
            else (entry.Anki, entry.AnkiMessage) = (AnkiState.Error, result.Error ?? $"Anki answered {result.State}.");
            if (showedAdded) OnMiningNotice?.Invoke($"Card not saved: {entry.AnkiMessage}", 6);
        }
        catch (Exception ex)
        {
            (entry.Anki, entry.AnkiMessage) = (AnkiState.Error, ex.Message);
            if (showedAdded) OnMiningNotice?.Invoke($"Card not saved: {ex.Message}", 6);
        }
        finally { entry.Saving = false; }
    }

    private async Task AttachMediaAsync(Media.MediaMiner media, LookupState state, EntryView entry, long noteId, string added, ScreenshotMedia? screenshot)
    {
        var attached = string.Empty;
        try
        {
            attached = await media.AttachAsync(noteId, state.Context.Sentence, screenshot?.Filename, state.Context.LineId).ConfigureAwait(false);
            entry.AnkiMessage = attached.Length > 0 ? $"{added} {attached}" : added;
            DiagnosticLog.Write("anki", $"Media attach for note {noteId}: {(attached.Length > 0 ? attached : "(nothing added)")}");
        }
        catch (Exception ex)
        {
            entry.AnkiMessage = $"{added} Media not attached: {ex.Message}";
            DiagnosticLog.Write("anki", $"Media attach failed for note {noteId}: {ex}");
            OnMiningNotice?.Invoke($"Card saved without its media: {ex.Message}", 6);
        }
        RecordMinedStats(noteId, entry.Result, state.Context, screenshot is not null, attached);
    }

    private void RecordMinedStats(long noteId, LookupResult result, ScanContext context, bool hadScreenshot, string attached)
    {
        if (Stats is null) return;
        var sep = context.DocumentTitle.IndexOf(" — ", StringComparison.Ordinal);
        var speaker = sep >= 0 && sep + 3 < context.DocumentTitle.Length ? context.DocumentTitle[(sep + 3)..].Trim()
            : Media?.Timeline.Find(context.Sentence) is { Line.Speaker.Length: > 0 } span ? span.Line.Speaker : string.Empty;
        static bool Has(string s, params string[] keys) => keys.Any(k => s.Contains(k, StringComparison.OrdinalIgnoreCase));
        Stats.RecordMinedCard(noteId, result, context.Sentence, speaker, hadScreenshot,
            Has(attached, "voice line", "TTS audio"), Has(attached, "AVIF", "WEBP", "GIF"), Has(attached, "translation"));
    }

    internal sealed class LookupState { public LookupReply? Reply; public string? Error; public List<EntryView> Entries = new(); public required ScanContext Context; }

    internal sealed class PopupLayer(PendingHit hit, Task<(LookupReply Reply, List<EntryView> Entries)> task)
    {
        private readonly LookupState state = new() { Context = hit.Context };
        private bool polled;
        public RichBlock Source { get; } = hit.Hit.Block;
        public int SourceIndex { get; } = hit.Hit.CharIndex;
        private int? TokenLength { get; } = hit.TokenEnd - hit.Hit.CharIndex;
        public bool IsKanji { get; } = hit.Kanji;
        public Vector2 AnchorMin { get; private set; } = hit.Hit.Min;
        public Vector2 AnchorMax { get; private set; } = hit.Hit.Max;
        public void MoveAnchor(TextHit h) => (AnchorMin, AnchorMax) = (h.Min, h.Max);
        public DateTime SustainedAt { get; set; } = DateTime.UtcNow;
        public PopupLayer? Previous { get; set; }
        public bool Dead { get; private set; }
        public bool FirstFrame { get; set; } = true;
        public bool ResetScroll { get; set; } = true;
        public float ContentHeight { get; set; }
        public Vector2 WindowPos { get; set; }
        public Vector2 WindowSize { get; set; }
        public int SelectedEntry { get; set; }
        public bool ScrollToSelected { get; set; }
        public float PendingScroll { get; set; }
        public bool Visible => polled ? !Dead : Previous is not null;
        public LookupState? Showing => polled ? state : Previous?.Showing;

        public int MatchLength => !polled ? Math.Max(TokenLength ?? 0, Previous?.MatchLength ?? 1)
            : state.Reply?.Results.FirstOrDefault() is var first
                ? Math.Clamp(Math.Max(TokenLength ?? 0, SourceLengthForMatch(Source.ScanText, SourceIndex, first is null ? 0 : first.Matched.Length > 0 ? first.Matched.Length : first.Term.Expression.Length)), 1, Math.Max(1, Source.ScanText.Length - SourceIndex))
                : 1;

        public bool Contains(Vector2 pt) => pt.X >= WindowPos.X && pt.Y >= WindowPos.Y && pt.X <= WindowPos.X + WindowSize.X && pt.Y <= WindowPos.Y + WindowSize.Y;

        public void Poll(PopupManager manager)
        {
            if (polled || !task.IsCompleted) return;
            polled = true;
            if (Previous is not null) (WindowPos, WindowSize, FirstFrame, ResetScroll, Previous) = (Previous.WindowPos, Previous.WindowSize, false, true, null);
            if (task.IsFaulted) { state.Error = task.Exception?.GetBaseException().Message ?? "Lookup failed."; DiagnosticLog.Fault("lookup", task.Exception!.GetBaseException(), "Lookup failed"); return; }
            if (task.IsCanceled || task.Result.Reply.Results.Count == 0) { Dead = true; return; }
            (state.Reply, state.Entries) = task.Result;
            manager.OnLoaded(state);
        }
    }
}
