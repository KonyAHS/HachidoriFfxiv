using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.GamePad;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using HachidoriFfxiv.Audio;
using HachidoriFfxiv.Capture;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Media;
using HachidoriFfxiv.Rendering;
using HachidoriFfxiv.Rendering.Css;
using HachidoriFfxiv.Vocab;

namespace HachidoriFfxiv.Ui;

/// <summary>On-demand dialogue backlog drawer with cached screenshot preview, media badges, and voice replay.</summary>
public sealed class DialogueBacklog : IDisposable
{
    public sealed record RenderedLine(GameLine Line, Vector2 CardMin, Vector2 CardMax, IReadOnlyList<(int Index, Vector2 Min, Vector2 Max)> ClippedCells);

    private readonly Configuration config;
    private readonly TextCapture capture;
    private readonly MediaMiner media;
    private readonly PopupManager popups;
    private readonly HachidoriService service;
    private readonly AudioPlayer audio;
    private readonly Fonts fonts;
    private readonly MiningHighlightService? highlights;

    private readonly List<GameLine> filteredLines = new();
    private readonly List<long> filteredIds = new();
    private readonly List<RenderedLine> renderedLines = new();

    private bool pendingScrollToSelected;
    private float pendingListScrollDelta;
    private Vector2 windowMin, windowMax;
    private long previewLineId;
    private byte[]? previewBytes;
    private Task<IDalamudTextureWrap>? previewTask;
    private IDalamudTextureWrap? previewTexture;
    private int replaySequence;
    private ExpiringNotice replayNotice;
    private volatile bool disposed;

    public DialogueBacklog(Configuration config, TextCapture capture, MediaMiner media, PopupManager popups, HachidoriService service, AudioPlayer audio, Fonts fonts, MiningHighlightService? highlights = null) =>
        (this.config, this.capture, this.media, this.popups, this.service, this.audio, this.fonts, this.highlights) = (config, capture, media, popups, service, audio, fonts, highlights);

    public ControllerBacklogState State { get; } = new();
    public bool Open => State.Open;
    public int LineCount => RefreshFilter();
    public GameLine? SelectedLine => FindSelectedLine();
    public long? LatestDialogueLineId => GetLatestDialogueLineId();
    public bool Standalone { get; private set; }
    public (Vector2 Min, Vector2 Max)? Bounds => Open && windowMax.X > windowMin.X && windowMax.Y > windowMin.Y ? (windowMin, windowMax) : null;
    public bool ContainsPoint(Vector2 pos) => Open && pos.X >= windowMin.X && pos.X <= windowMax.X && pos.Y >= windowMin.Y && pos.Y <= windowMax.Y;
    public void ScrollList(float deltaY) => pendingListScrollDelta += deltaY;
    public void ShowNotice(string text, double seconds = 1.8) => replayNotice.Set(text, seconds);
    public ScanContext ContextFor(GameLine line, int index) => new(line.Text, index, line.Speaker.Length > 0 ? $"{config.DocumentTitle} — {line.Speaker}" : config.DocumentTitle, line.Id);
    public RenderedLine? SelectedTarget() => Open ? renderedLines.FirstOrDefault(item => item.Line.Id == State.SelectedLineId && item.ClippedCells.Count > 0) : null;

    public bool OpenAtOffset(int offsetFromLatest, bool autoOpened = false, bool standalone = false, BacklogSnapEdge snap = BacklogSnapEdge.FirstStop, float snapX = 0f)
    {
        RefreshFilter();
        if (!State.OpenAt(filteredIds, offsetFromLatest, null, autoOpened, false, snap, snapX)) return false;
        (Standalone, pendingScrollToSelected) = (standalone, true);
        PrewarmAroundSelection();
        return true;
    }

    public bool OpenPinned(long lineId)
    {
        RefreshFilter();
        if (!State.OpenAt(filteredIds, 0, lineId, false, true, BacklogSnapEdge.None)) return false;
        (Standalone, pendingScrollToSelected) = (false, true);
        PrewarmAroundSelection();
        return true;
    }

    public void Close()
    {
        if (!Open) return;
        State.Close();
        Standalone = pendingScrollToSelected = false;
        pendingListScrollDelta = 0f;
        renderedLines.Clear();
        ReleasePreview();
    }

    public bool StepLine(int delta, float cursorX)
    {
        RefreshFilter();
        if (!State.Step(filteredIds, delta, cursorX)) return false;
        pendingScrollToSelected = true;
        PrewarmAroundSelection();
        return true;
    }

    public bool TrySelectLineAt(Vector2 pointer)
    {
        if (!Open) return false;
        foreach (var item in renderedLines)
            if (pointer.X >= item.CardMin.X && pointer.X <= item.CardMax.X && pointer.Y >= item.CardMin.Y && pointer.Y <= item.CardMax.Y)
            {
                if (item.Line.Id == State.SelectedLineId) return false;
                RefreshFilter();
                if (State.SelectLine(filteredIds, item.Line.Id)) { PrewarmAroundSelection(); return true; }
            }
        return false;
    }

    public void ReplayVoice(long lineId)
    {
        if (lineId <= 0) { replayNotice.Set("No dialogue line captured yet", 2.0); return; }
        var seq = Interlocked.Increment(ref replaySequence);
        replayNotice.Set("Loading voice…", 2.5);
        _ = Task.Run(async () =>
        {
            try
            {
                var data = await media.GetLineVoiceReplayAsync(lineId).ConfigureAwait(false);
                if (disposed || seq != replaySequence) return;
                if (data is null || data.Length == 0) { replayNotice.Set("No cached voice for this line", 2.5); return; }
                if (!disposed) audio.Play(data);
                replayNotice.Set("Repeating voice", 1.8);
            }
            catch (Exception ex) { DiagnosticLog.Write("audio", $"Voice replay failed: {ex.Message}"); replayNotice.Set("Voice replay failed", 2.5); }
        });
    }

    public void ReplayLatestDialogue() { if (GetLatestDialogueLineId() is { } id) ReplayVoice(id); else replayNotice.Set("No dialogue line captured yet", 2.0); }

    public void DrawReplayNoticeOverlay()
    {
        if (Open || !replayNotice.TryGet(out var text)) return;
        var (vp, draw, font, size, scale) = (ImGui.GetMainViewport(), ImGui.GetForegroundDrawList(), ImGui.GetFont(), ImGui.GetFontSize(), ImGuiHelpers.GlobalScale);
        var (margin, pad) = (16f * scale, new Vector2(size * 0.65f, size * 0.32f));
        var maxW = MathF.Max(120f * scale, MathF.Min(vp.Size.X - (margin + pad.X) * 2f, 440f * UiLayout.TextScale));
        var boxSize = ImGui.CalcTextSize(text, false, maxW) + pad * 2f;
        var boxMin = new Vector2(Math.Clamp(vp.Pos.X + vp.Size.X - margin - boxSize.X, vp.Pos.X + margin, vp.Pos.X + vp.Size.X - margin - boxSize.X), vp.Pos.Y + margin);
        draw.AddRectFilled(boxMin, boxMin + boxSize, 0xCC10131C, size * 0.45f);
        draw.AddRect(boxMin, boxMin + boxSize, CssColor.ToAbgr(PopupTheme.Current.Accent with { W = 0.85f }), size * 0.45f);
        draw.AddText(font, size, boxMin + pad, 0xFFFFFFFF, text, maxW);
    }

    public void Draw(bool controllerActive, float hintsBottomReserve = 0f)
    {
        renderedLines.Clear();
        if (!Open) return;
        if (Standalone && !controllerActive && ImGui.IsKeyPressed(ImGuiKey.Escape, false)) { Close(); return; }

        RefreshFilter();
        var selectedIdx = State.Sync(filteredIds);
        if (selectedIdx < 0 || !Open) { ReleasePreview(); return; }

        var selectedLine = filteredLines[selectedIdx];
        UpdatePreviewTexture(selectedLine.Id);

        var (vp, scale, textScale) = (ImGui.GetMainViewport(), ImGuiHelpers.GlobalScale, UiLayout.TextScale);
        var drawerW = MathF.Min(MathF.Min(vp.Size.X * 0.88f, MathF.Max(vp.Size.X * 0.74f, 880f * textScale)), MathF.Max(320f * scale, vp.Size.X - 32f * scale));
        var drawerH = MathF.Min(vp.Size.Y * 0.56f, MathF.Max(430f * scale, 430f * textScale));
        var hintsReserve = controllerActive && hintsBottomReserve > 0f ? hintsBottomReserve : 24f * scale;
        var pos = new Vector2(vp.Pos.X + (vp.Size.X - drawerW) * 0.5f, MathF.Max(vp.Pos.Y + 20f * scale, vp.Pos.Y + vp.Size.Y - drawerH - hintsReserve));
        drawerH = MathF.Min(drawerH, MathF.Max(180f * scale, vp.Pos.Y + vp.Size.Y - hintsReserve - pos.Y));

        ImGui.SetNextWindowPos(pos, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(drawerW, drawerH), ImGuiCond.Always);

        var accentVec = PopupTheme.Current.Accent with { W = 1f };
        const ImGuiWindowFlags flags = ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoDocking | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;

        using var bg = ImRaii.PushColor(ImGuiCol.WindowBg, new Vector4(0.07f, 0.08f, 0.11f, 0.92f));
        using var border = ImRaii.PushColor(ImGuiCol.Border, accentVec with { W = 0.65f });
        using var rounding = ImRaii.PushStyle(ImGuiStyleVar.WindowRounding, 10f * scale);
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(14f * scale, 10f * scale));

        if (ImGui.Begin("##hachidori-dialogue-backlog", flags))
        {
            (windowMin, windowMax) = (ImGui.GetWindowPos(), ImGui.GetWindowPos() + ImGui.GetWindowSize());
            var showSidebar = config.CaptureScreenshot || previewTexture is not null;
            DrawHeader(selectedIdx, selectedLine, controllerActive, showSidebar, scale, accentVec);
            if (!Open) { ImGui.End(); return; }
            ImGui.Separator(); ImGuiHelpers.ScaledDummy(3f);

            var avail = ImGui.GetContentRegionAvail();
            var sidebarW = showSidebar ? MathF.Min(MathF.Max(210f * textScale, 210f * scale), avail.X * 0.34f) : 0f;
            if (showSidebar && avail.X - sidebarW - 10f * scale < 220f * scale) showSidebar = false;
            DrawLineList(selectedIdx, showSidebar ? MathF.Max(200f * scale, avail.X - sidebarW - 10f * scale) : avail.X, avail.Y, controllerActive, scale, CssColor.ToAbgr(accentVec));
            if (showSidebar) { ImGui.SameLine(0f, 10f * scale); DrawPreviewSidebar(selectedLine, sidebarW, avail.Y, controllerActive, scale, accentVec); }
        }
        ImGui.End();
    }

    private string ReplayBindSuffix() => config.ControllerReplayVoiceButton != GamepadButtons.None
        ? $" ({GamepadNavigator.ButtonLabel(config.ControllerReplayVoiceButton, config.ControllerPlayStationLabels)})" : string.Empty;

    private void DrawHeader(int selectedIdx, GameLine selectedLine, bool controllerActive, bool showSidebar, float scale, Vector4 accentVec)
    {
        var backOffset = filteredLines.Count - 1 - selectedIdx;
        float contentMaxX = ImGui.GetWindowContentRegionMax().X, startY = ImGui.GetCursorPosY();
        var closeX = contentMaxX - MathF.Max(ImGui.GetFrameHeight(), UiLayout.SmallButtonWidth("×"));
        var repeatLabel = showSidebar ? null : $"Repeat line{ReplayBindSuffix()}";
        var repeatX = repeatLabel is not null ? closeX - UiLayout.SmallButtonWidth(repeatLabel) - 8f * scale : closeX;

        ImGui.TextColored(accentVec, "Dialogue Backlog");
        var countLabel = $"{(backOffset == 0 ? "Latest" : $"-{backOffset}")}  ({selectedIdx + 1}/{filteredLines.Count})";
        if (ImGui.GetCursorPosX() + ImGui.CalcTextSize(countLabel).X + 10f * scale <= (showSidebar ? closeX : repeatX) - 8f * scale) { ImGui.SameLine(0f, 10f * scale); ImGui.TextDisabled(countLabel); }

        if (repeatLabel is not null && repeatX > ImGui.GetCursorPosX() + 8f * scale)
        {
            var canReplay = media.CanReplayLineVoice(selectedLine.Id);
            ImGui.SameLine(repeatX);
            using (ImRaii.Disabled(!canReplay)) if (ImGui.SmallButton($"{repeatLabel}##backlog-header-replay")) ReplayVoice(selectedLine.Id);
            UiLayout.Tooltip(canReplay ? "Repeat the cached voice for the selected line" : "No cached voice for this line");
        }
        if (closeX > 0f)
        {
            ImGui.SetCursorPos(new Vector2(closeX, startY));
            if (ImGui.SmallButton("×##backlog-close")) Close();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(controllerActive ? "Close backlog" : "Close backlog (Esc)");
        }

        var (statusMsg, statusCol) = State.PinnedFromLiveLineId is not null ? ("Dialogue advanced — ↓ for newer", new Vector4(0.98f, 0.78f, 0.36f, 1f))
            : State.HasNewerSinceOpen ? ("New line arrived — ↓ for latest", new Vector4(0.55f, 0.88f, 0.65f, 1f)) : (null, Vector4.One);
        var hasNotice = replayNotice.TryGet(out var noticeMsg);
        if (statusMsg is not null || hasNotice)
        {
            ImGui.PushTextWrapPos(0f);
            if (statusMsg is not null) ImGui.TextColored(statusCol, statusMsg);
            if (hasNotice) ImGui.TextColored(new Vector4(0.68f, 0.85f, 1f, 1f), statusMsg is not null && UiLayout.FlowSameLine(ImGui.CalcTextSize($"· {noticeMsg}").X, 10f * scale) ? $"· {noticeMsg}" : noticeMsg);
            ImGui.PopTextWrapPos();
        }
    }

    private void DrawLineList(int selectedIdx, float width, float height, bool controllerActive, float scale, uint accentCol)
    {
        using var child = ImRaii.Child("##hachidori-backlog-lines", new Vector2(width, height), false, ImGuiWindowFlags.NoNav | ImGuiWindowFlags.HorizontalScrollbar);
        if (!child.Success) return;
        if (MathF.Abs(pendingListScrollDelta) > 0.5f) { ImGui.SetScrollY(Math.Clamp(ImGui.GetScrollY() + pendingListScrollDelta, 0f, ImGui.GetScrollMaxY())); pendingListScrollDelta = 0f; }

        Vector2 clipMin = ImGui.GetWindowPos(), clipMax = clipMin + ImGui.GetWindowSize();
        var draw = ImGui.GetWindowDrawList();
        float innerW = MathF.Max(80f, ImGui.GetContentRegionAvail().X - 4f * scale), cardPadX = 10f * scale, cardPadY = 6f * scale;
        var now = DateTime.UtcNow;

        for (var i = 0; i < filteredLines.Count; i++)
        {
            var (line, isSelected, offset) = (filteredLines[i], i == selectedIdx, filteredLines.Count - 1 - i);
            using var id = ImRaii.PushId((int)(line.Id & 0x7FFFFFFF));
            var (cardTop, startY) = (ImGui.GetCursorScreenPos(), ImGui.GetCursorPosY());
            ImGui.SetCursorPos(new Vector2(ImGui.GetCursorPosX() + cardPadX, startY + cardPadY));

            var status = media.GetLineMediaStatus(line.Id);
            UiLayout.PushContentRightEdge(cardTop.X + innerW - cardPadX);
            try
            {
                ImGui.TextDisabled(offset == 0 ? "NOW" : $"-{offset}");
                void FlowOrIndent(string txt) { if (!UiLayout.FlowSameLine(ImGui.CalcTextSize(txt).X, 8f * scale) || ImGui.GetCursorPosX() < cardPadX) ImGui.SetCursorPosX(cardPadX); }
                if (line.Speaker.Length > 0) { FlowOrIndent(line.Speaker); ImGui.TextColored(new Vector4(0.76f, 0.62f, 0.96f, isSelected ? 1f : 0.72f), line.Speaker); }
                if (line.Source == LineSource.BattleTalk) { FlowOrIndent("[Battle]"); ImGui.TextColored(new Vector4(0.95f, 0.72f, 0.42f, isSelected ? 0.95f : 0.6f), "[Battle]"); }
                else if (line.Source == LineSource.Chat) { FlowOrIndent("[Chat]"); ImGui.TextDisabled("[Chat]"); }

                var parts = new List<string>(3);
                if (status.HasVoice) parts.Add("Voice"); if (status.HasClip) parts.Add("Clip"); if (status.HasScreenshot) parts.Add("Shot");
                var age = FormatAge(now - line.Time);
                var meta = parts.Count > 0 ? $"{age} · {string.Join(" · ", parts)}" : age;
                FlowOrIndent(meta); ImGui.TextDisabled(meta);

                var cardReplayClicked = false;
                if (media.CanReplayLineVoice(line.Id))
                {
                    var btnW = UiLayout.SmallButtonWidth("Repeat");
                    var btnX = innerW - cardPadX - btnW;
                    if (btnX > ImGui.GetCursorPosX() + 8f * scale) ImGui.SameLine(btnX);
                    else if (!UiLayout.FlowSameLine(btnW, 8f * scale)) ImGui.SetCursorPosX(cardPadX);
                    if (ImGui.SmallButton("Repeat##line-replay")) { cardReplayClicked = true; State.SelectLine(filteredIds, line.Id); PrewarmAroundSelection(); ReplayVoice(line.Id); }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("Repeat the cached voice for this line");
                }

                ImGui.SetCursorPosX(cardPadX);
                TextHit? mouseHit;
                using (fonts.Reader.Push())
                using (ImRaii.PushColor(ImGuiCol.Text, isSelected ? new Vector4(0.97f, 0.98f, 1f, 1f) : new Vector4(0.75f, 0.78f, 0.84f, 0.82f)))
                    mouseHit = RichText.Draw(line.Block, MathF.Max(60f, innerW - cardPadX * 2f), popups.HighlightFor(line.Block, 0), hitTest: true, wordHighlights: highlights?.GetHighlights(line.Text));
                if (mouseHit is { } hit) { if (!controllerActive) State.SelectLine(filteredIds, line.Id); popups.Report(hit, 0, (_, idx) => ContextFor(line, idx)); }

                Vector2 cardMin = cardTop, cardMax = new(cardTop.X + innerW, ImGui.GetCursorScreenPos().Y + cardPadY);
                if (isSelected)
                {
                    draw.AddRectFilled(cardMin, cardMax, (accentCol & 0x00FFFFFF) | 0x26000000, 6f * scale);
                    draw.AddRect(cardMin, cardMax, (accentCol & 0x00FFFFFF) | 0x99000000, 6f * scale, ImDrawFlags.None, 1.4f);
                    draw.AddRectFilled(cardMin + new Vector2(1f, 3f), new Vector2(cardMin.X + 4f * scale, cardMax.Y - 3f), accentCol, 2f);
                }
                else draw.AddRectFilled(cardMin, cardMax, 0x1EFFFFFF, 6f * scale);

                if (!cardReplayClicked && ImGui.IsMouseClicked(ImGuiMouseButton.Left) && ImGui.IsMouseHoveringRect(cardMin, cardMax, true) && !popups.ContainsMouse(ImGui.GetMousePos()))
                    { State.SelectLine(filteredIds, line.Id); PrewarmAroundSelection(); }

                var visibleCard = cardMax.Y >= clipMin.Y && cardMin.Y <= clipMax.Y;
                if (visibleCard)
                {
                    var clipped = RichText.GlyphRects(line.Block).Where(c => { var cy = (c.Min.Y + c.Max.Y) * 0.5f; return cy >= clipMin.Y && cy <= clipMax.Y; }).ToList();
                    renderedLines.Add(new(line, Vector2.Max(cardMin, clipMin), Vector2.Min(cardMax, clipMax), clipped));
                }

                if (isSelected && pendingScrollToSelected) { ImGui.SetScrollHereY(0.55f); pendingScrollToSelected = false; }
                else if (isSelected && controllerActive && (!visibleCard || (renderedLines.Count > 0 && renderedLines[^1].Line.Id == line.Id && renderedLines[^1].ClippedCells.Count == 0)))
                    pendingScrollToSelected = true;
            }
            finally { UiLayout.PopContentRightEdge(); }
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + cardPadY + 4f * scale);
        }
    }

    private void DrawPreviewSidebar(GameLine line, float width, float height, bool controllerActive, float scale, Vector4 accentVec)
    {
        using var side = ImRaii.Child("##hachidori-backlog-preview", new Vector2(width, height), false, ImGuiWindowFlags.NoNav);
        if (!side.Success) return;
        ImGui.PushTextWrapPos(0f);
        try
        {
            var innerW = MathF.Max(60f, ImGui.GetContentRegionAvail().X);
            var thumbH = MathF.Min(MathF.Round(innerW * 9f / 16f), MathF.Max(56f * scale, height * 0.42f));
            var thumbW = MathF.Min(innerW, MathF.Round(thumbH * 16f / 9f));
            var thumbMin = ImGui.GetCursorScreenPos() + new Vector2(MathF.Max(0f, (innerW - thumbW) * 0.5f), 0f);
            var (thumbMax, draw) = (thumbMin + new Vector2(thumbW, thumbH), ImGui.GetWindowDrawList());

            if (previewTexture is not null)
            {
                draw.AddImageRounded(previewTexture.Handle, thumbMin, thumbMax, Vector2.Zero, Vector2.One, 0xFFFFFFFF, 5f * scale);
                draw.AddRect(thumbMin, thumbMax, 0x55FFFFFF, 5f * scale);
            }
            else
            {
                draw.AddRectFilled(thumbMin, thumbMax, 0x44161A24, 5f * scale);
                draw.AddRect(thumbMin, thumbMax, 0x33FFFFFF, 5f * scale);
                var (msg, msgMaxW) = (previewTask is not null ? "Loading…" : "No cached shot", MathF.Max(20f, thumbW - 8f * scale));
                draw.AddText(ImGui.GetFont(), ImGui.GetFontSize(), thumbMin + (new Vector2(thumbW, thumbH) - ImGui.CalcTextSize(msg, false, msgMaxW)) * 0.5f, 0x99CBD4E1, msg, msgMaxW);
            }
            ImGui.Dummy(new Vector2(innerW, thumbH)); ImGuiHelpers.ScaledDummy(6f);

            var status = media.GetLineMediaStatus(line.Id);
            ImGui.TextDisabled("Cached for Anki:");
            static void Bullet(string lbl, bool ok) => ImGui.TextColored(ok ? new Vector4(0.46f, 0.88f, 0.58f, 1f) : new Vector4(0.55f, 0.58f, 0.65f, 0.7f), ok ? $"● {lbl}" : $"○ {lbl}");
            Bullet("Screenshot", status.HasScreenshot); Bullet("Game voice", status.HasVoice); Bullet("Animation clip", status.HasClip);

            ImGuiHelpers.ScaledDummy(6f);
            var (bind, canReplay) = (ReplayBindSuffix(), media.CanReplayLineVoice(line.Id));
            var btnText = UiLayout.ButtonWidth($"Repeat voice{bind}") > innerW ? $"Repeat{bind}" : $"Repeat voice{bind}";
            using (ImRaii.Disabled(!canReplay)) if (ImGui.Button($"{btnText}##backlog-replay", new Vector2(innerW, 0f))) ReplayVoice(line.Id);
            UiLayout.Tooltip(canReplay ? "Repeat the cached voice for this line" : "No cached voice for this line");

            if (!controllerActive || accentVec.W > 0f) { ImGuiHelpers.ScaledDummy(4f); ImGui.TextDisabled(controllerActive ? "D-Pad ↑/↓ crosses lines." : "Hover any word to look up & mine."); }
        }
        finally { ImGui.PopTextWrapPos(); }
    }

    private static string FormatAge(TimeSpan age) =>
        age.TotalSeconds < 5 ? "just now" : age.TotalSeconds < 60 ? $"{(int)age.TotalSeconds}s ago" : age.TotalMinutes < 60 ? $"{(int)age.TotalMinutes}m ago" : $"{(int)age.TotalHours}h ago";

    private int RefreshFilter()
    {
        filteredLines.Clear(); filteredIds.Clear();
        var includeChat = config.ControllerBacklogIncludeChat;
        foreach (var line in capture.History)
            if (line.Source is LineSource.Talk or LineSource.BattleTalk || (includeChat && line.Source == LineSource.Chat)) { filteredLines.Add(line); filteredIds.Add(line.Id); }
        return filteredLines.Count;
    }

    private GameLine? FindSelectedLine()
    {
        if (!Open) return null;
        RefreshFilter();
        for (var i = filteredLines.Count - 1; i >= 0; i--) if (filteredLines[i].Id == State.SelectedLineId) return filteredLines[i];
        return null;
    }

    private long? GetLatestDialogueLineId()
    {
        var history = capture.History;
        for (var i = history.Count - 1; i >= 0; i--) if (history[i].Source is LineSource.Talk or LineSource.BattleTalk) return history[i].Id;
        return null;
    }

    private void PrewarmAroundSelection()
    {
        if (!config.TokenizedHover) return;
        var idx = State.Sync(filteredIds);
        if (idx < 0) return;
        for (var i = Math.Max(0, idx - 2); i <= Math.Min(filteredLines.Count - 1, idx + 2); i++) _ = service.SegmentAsync(filteredLines[i].Text);
    }

    private void UpdatePreviewTexture(long lineId)
    {
        var bytes = media.GetLineScreenshot(lineId);
        if (lineId != previewLineId || !ReferenceEquals(bytes, previewBytes))
        {
            ReleasePreview();
            (previewLineId, previewBytes) = (lineId, bytes);
            if (bytes is { Length: > 0 }) previewTask = DalamudServices.TextureProvider.CreateFromImageAsync(bytes);
        }
        if (previewTask is { IsCompleted: true }) { if (previewTask.IsCompletedSuccessfully) previewTexture = previewTask.Result; previewTask = null; }
    }

    private void ReleasePreview()
    {
        previewTexture?.Dispose(); previewTexture = null;
        if (previewTask is { IsCompletedSuccessfully: true }) previewTask.Result.Dispose();
        else if (previewTask is not null) _ = previewTask.ContinueWith(static t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); }, TaskScheduler.Default);
        (previewTask, previewLineId, previewBytes) = (null, 0, null);
    }

    public void Dispose() { disposed = true; ReleasePreview(); }
}
