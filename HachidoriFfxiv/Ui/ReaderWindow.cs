using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using HachidoriFfxiv.Capture;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Rendering;
using HachidoriFfxiv.Vocab;

namespace HachidoriFfxiv.Ui;

/// <summary>In-game texthooker showing the current dialogue line (and optional history) with hover lookup.</summary>
public sealed class ReaderWindow : Window
{
    private const double FollowResumeSeconds = 5;

    private readonly Configuration config;
    private readonly TextCapture capture;
    private readonly PopupManager popups;
    private readonly Fonts fonts;
    private readonly Func<GameLine, bool>? shouldBlurLine;
    private readonly MiningHighlightService? highlights;
    private readonly Func<bool>? showHighlights;
    private GameLine? scrolledTo, browsing;
    private Vector2 windowMin, windowMax;
    private bool revealed, hiddenStyle, following = true;
    private DateTime lastAttended = DateTime.UtcNow;

    public ReaderWindow(Configuration config, TextCapture capture, PopupManager popups, Fonts fonts, Func<GameLine, bool>? shouldBlurLine = null, MiningHighlightService? highlights = null, Func<bool>? showHighlights = null)
        : base("Hachidori Reader##hachidori-ffxiv-reader", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoCollapse)
    {
        (this.config, this.capture, this.popups, this.fonts, this.shouldBlurLine, this.highlights, this.showHighlights) = (config, capture, popups, fonts, shouldBlurLine, highlights, showHighlights);
        (Size, SizeCondition, RespectCloseHotkey, IsOpen) = (new Vector2(720, 140), ImGuiCond.FirstUseEver, false, config.ReaderEnabled);
    }

    public bool Pinned { get; set; }
    public override void OnClose() { Pinned = false; config.ReaderEnabled = false; config.Save(); }

    public override bool DrawConditions()
    {
        if (!config.ReaderEnabled) { Pinned = false; return false; }
        if (Pinned || !config.ReaderAutoShowWithDialogue || capture.TalkVisible || capture.BattleTalkVisible || popups.AnyOpen) return true;
        if (ImGui.IsMousePosValid() && ImGui.IsMouseHoveringRect(windowMin, windowMax, false)) return true;
        return capture.Current is { } line && (DateTime.UtcNow - line.Time).TotalSeconds < 6 && ImGui.IsMousePosValid();
    }

    public override void PreDraw()
    {
        BgAlpha = config.ReaderBackgroundAlpha;
        Flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus
            | (config.ReaderLocked ? ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoTitleBar : ImGuiWindowFlags.None)
            | (!config.ReaderShowHistory ? ImGuiWindowFlags.NoScrollWithMouse : ImGuiWindowFlags.None);

        var mouseInside = ImGui.IsMousePosValid() && ImGui.IsMouseHoveringRect(windowMin, windowMax, false);
        revealed = !config.ReaderHideUntilHovered || mouseInside || (revealed && popups.AnyOpen);
        if (mouseInside || (revealed && popups.AnyOpen)) lastAttended = DateTime.UtcNow;
        else if (!following && (DateTime.UtcNow - lastAttended).TotalSeconds >= FollowResumeSeconds) Follow();

        if (hiddenStyle = !revealed) { BgAlpha = 0f; Flags |= ImGuiWindowFlags.NoTitleBar; ImGui.PushStyleColor(ImGuiCol.Border, Vector4.Zero); }

        (Position, PositionCondition) = (null, ImGuiCond.None);
        if (config.ReaderAnchor != ReaderAnchor.Free && capture.TalkVisible)
        {
            var talk = DalamudServices.GameGui.GetAddonByName("Talk");
            if (!talk.IsNull && talk.IsVisible)
            {
                Vector2 size = talk.ScaledSize, pos = talk.Position;
                Size = Size is { } s ? new Vector2(Math.Max(size.X, 320), s.Y) : new Vector2(size.X, 140);
                Position = config.ReaderAnchor == ReaderAnchor.AboveTalk ? new Vector2(pos.X, pos.Y - Size.Value.Y - 8) : new Vector2(pos.X, pos.Y + size.Y + 8);
                SizeCondition = PositionCondition = ImGuiCond.Always;
                return;
            }
        }
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void PostDraw() { if (hiddenStyle) ImGui.PopStyleColor(); }

    public override void Draw()
    {
        (windowMin, windowMax) = (ImGui.GetWindowPos(), ImGui.GetWindowPos() + ImGui.GetWindowSize());
        if (!revealed) return;

        using var font = fonts.Reader.Push();
        var (width, current) = (ImGui.GetContentRegionAvail().X, capture.Current);
        if (current is null) { UiLayout.WrapText("Waiting for Japanese dialogue…  (/hachidori <text> to look something up)"); return; }

        if (config.ReaderShowHistory)
        {
            using var child = ImRaii.Child("##history", new Vector2(width, ImGui.GetContentRegionAvail().Y), false);
            if (!child.Success) return;
            var inner = ImGui.GetContentRegionAvail().X;
            foreach (var line in capture.History) DrawLine(line, inner);
            if (ImGui.IsWindowHovered() && ImGui.GetIO().MouseWheel != 0) following = ImGui.GetScrollY() >= ImGui.GetScrollMaxY() - 1f && ImGui.GetIO().MouseWheel < 0;
            if (following && scrolledTo != current) { ImGui.SetScrollHereY(1f); scrolledTo = current; }
            return;
        }

        var shown = SingleLine(current);
        DrawLine(shown, width);
        if (!following) using (fonts.Popup.Push()) UiLayout.WrapText($"{capture.History.Count - 1 - IndexOf(shown)} back — scroll down for latest");
    }

    private GameLine SingleLine(GameLine current)
    {
        var history = capture.History;
        var index = following || browsing is null ? history.Count - 1 : IndexOf(browsing);
        if (index < 0) { Follow(); index = history.Count - 1; }
        var wheel = ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows) ? ImGui.GetIO().MouseWheel : 0;
        if (wheel != 0)
        {
            index = Math.Clamp(index + (wheel > 0 ? -1 : 1), 0, history.Count - 1);
            (following, browsing) = (index >= history.Count - 1, index >= history.Count - 1 ? null : history[index]);
        }
        return following || browsing is null ? current : browsing;
    }

    private int IndexOf(GameLine line) { for (var i = capture.History.Count - 1; i >= 0; i--) if (ReferenceEquals(capture.History[i], line)) return i; return -1; }
    private void Follow() => (following, browsing, scrolledTo) = (true, null, null);

    private void DrawLine(GameLine line, float width)
    {
        if (line.Speaker.Length > 0) using (fonts.Popup.Push()) ImGui.TextColored(new Vector4(0.73f, 0.55f, 0.94f, 1f), line.Speaker);
        var hoveredWindow = ImGui.IsMousePosValid() && ImGui.IsMouseHoveringRect(windowMin, windowMax, false);
        if (shouldBlurLine?.Invoke(line) == true && !(config.VoicedBlurRevealOnHover && (hoveredWindow || popups.AnyOpen)))
        {
            var (scale, pos) = (ImGuiHelpers.GlobalScale, ImGui.GetCursorScreenPos());
            var sz = new Vector2(Math.Max(120f * scale, width), Math.Max(34f * scale, ImGui.GetTextLineHeight() * 1.6f));
            ImGui.GetWindowDrawList().AddRectFilled(pos, pos + sz, 0xCC242220u, 6f * scale);
            ImGui.Dummy(sz); ImGuiHelpers.ScaledDummy(2);
            return;
        }
        var wordSpans = (showHighlights?.Invoke() ?? true) ? highlights?.GetHighlights(line.Text) : null;
        popups.Report(RichText.Draw(line.Block, width, popups.HighlightFor(line.Block, 0), wordHighlights: wordSpans), 0,
            (_, i) => new ScanContext(line.Text, i, line.Speaker.Length > 0 ? $"{config.DocumentTitle} — {line.Speaker}" : config.DocumentTitle, line.Id));
        ImGuiHelpers.ScaledDummy(2);
    }
}

/// <summary>Type or paste Japanese and hover it, like Yomitan's search page.</summary>
public sealed class SearchWindow : Window
{
    internal const string SampleLine = "冒険者よ、エオルゼアの危機を救うため力を貸してほしい！";

    private readonly Configuration config;
    private readonly PopupManager popups;
    private readonly Fonts fonts;
    private readonly MiningHighlightService? highlights;
    private string input = string.Empty;
    private RichBlock block = new();

    public SearchWindow(Configuration config, PopupManager popups, Fonts fonts, MiningHighlightService? highlights = null) : base("Hachidori Search##hachidori-ffxiv-search")
    {
        (this.config, this.popups, this.fonts, this.highlights) = (config, popups, fonts, highlights);
        (Size, SizeCondition) = (new Vector2(540, 240), ImGuiCond.FirstUseEver);
    }

    public void SetText(string text) { input = text; block = new RichBlock().Add(text); IsOpen = true; }

    public override void Draw()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var clearW = input.Length > 0 ? MathF.Max(58f * scale, UiLayout.ButtonWidth("Clear", 8f * scale)) : 0f;
        using (fonts.Reader.Push())
        {
            ImGui.SetNextItemWidth(clearW > 0 ? MathF.Max(120 * scale, ImGui.GetContentRegionAvail().X - clearW - 6 * scale) : -1);
            if (ImGui.InputTextWithHint("##query", "検索… (type or paste Japanese)", ref input, 2048)) block = new RichBlock().Add(input);
        }
        if (clearW > 0) { UiLayout.FlowSameLine(clearW, 6 * scale); if (ImGui.Button("Clear", new Vector2(clearW, 0))) { input = string.Empty; block = new RichBlock(); } }
        ImGui.Spacing();
        if (input.Length == 0)
        {
            UiLayout.WrapText("Type or paste Japanese above, then hover any word to open the popup dictionary.");
            if (ImGui.SmallButton("Load sample FFXIV sentence")) SetText(SampleLine);
            return;
        }
        using (fonts.Reader.Push())
            popups.Report(RichText.Draw(block, ImGui.GetContentRegionAvail().X, popups.HighlightFor(block, 0), wordHighlights: highlights?.GetHighlights(input)), 0, (_, i) => new ScanContext(input, i, config.DocumentTitle));
    }
}
