using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.GamePad;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using HachidoriFfxiv.Rendering;

namespace HachidoriFfxiv.Ui;

/// <summary>Interactive Keybinds tab: Rubi-style dynamic SVG controller diagram with Pandora-inspired smooth hover/selection polish, live gamepad capture, and unified keyboard/mouse bindings.</summary>
public sealed class KeybindsTab
{
    private static readonly GamepadButtons[] AllSingleButtons =
    [
        GamepadButtons.South, GamepadButtons.East, GamepadButtons.West, GamepadButtons.North,
        GamepadButtons.L1, GamepadButtons.R1, GamepadButtons.L2, GamepadButtons.R2,
        GamepadButtons.L3, GamepadButtons.R3, GamepadButtons.Select, GamepadButtons.Start,
        GamepadButtons.DpadDown,
    ];

    private static readonly GamepadButtons[] ModeBindChoices =
    [
        GamepadButtons.South, GamepadButtons.East, GamepadButtons.West, GamepadButtons.North,
        GamepadButtons.L1, GamepadButtons.R1, GamepadButtons.L2, GamepadButtons.R2,
        GamepadButtons.L3, GamepadButtons.R3,
    ];

    private static readonly GamepadButtons[] HoldTriggerChoices =
    [
        GamepadButtons.Select, GamepadButtons.Start, GamepadButtons.L3, GamepadButtons.R3,
        GamepadButtons.L3 | GamepadButtons.R3, GamepadButtons.L1 | GamepadButtons.R1,
        GamepadButtons.Select | GamepadButtons.DpadDown,
    ];

    private static readonly GamepadButtons[] OutsideTriggerChoices =
    [
        GamepadButtons.R3, GamepadButtons.L3, GamepadButtons.L1, GamepadButtons.R1, GamepadButtons.L2, GamepadButtons.R2,
        GamepadButtons.Select, GamepadButtons.L1 | GamepadButtons.R1, GamepadButtons.L2 | GamepadButtons.R2, GamepadButtons.L3 | GamepadButtons.R3,
        GamepadButtons.L1 | GamepadButtons.L3, GamepadButtons.R1 | GamepadButtons.L3, GamepadButtons.L1 | GamepadButtons.R3, GamepadButtons.R1 | GamepadButtons.R3,
        GamepadButtons.Select | GamepadButtons.L3, GamepadButtons.Select | GamepadButtons.R3, GamepadButtons.Select | GamepadButtons.DpadDown,
    ];

    private sealed record BindingActionDef(
        string Id,
        string Label,
        string Detail,
        string Category,
        uint WireColor,
        Func<GamepadButtons> Get,
        Action<GamepadButtons> Set,
        GamepadButtons[] Choices,
        bool AllowCombos);

    private readonly Configuration config;
    private readonly Action<bool> onChanged;
    private readonly Action drawKeyboardAndMouseControls;
    private readonly Dictionary<uint, float> animState = new();
    private readonly Dictionary<string, double> changeFlashes = new(StringComparer.Ordinal);

    private KeybindsViewMode viewMode = KeybindsViewMode.ControllerMode;
    private string? selectedActionId;
    private string? hoveredActionId;
    private GamepadButtons hoveredSvgButton;
    private bool capturingGamepad;
    private bool captureWaitingForRelease;
    private GamepadButtons captureAccumulated;
    private double captureFirstPressTime;
    private string? statusBanner;
    private double statusBannerUntil;

    public KeybindsTab(Configuration config, Action<bool> onChanged, Action drawKeyboardAndMouseControls)
    {
        this.config = config;
        this.onChanged = onChanged;
        this.drawKeyboardAndMouseControls = drawKeyboardAndMouseControls;
    }

    public KeybindsViewMode ActiveMode => viewMode;

    public void CancelTransientState()
    {
        selectedActionId = null;
        capturingGamepad = false;
        captureWaitingForRelease = false;
        captureAccumulated = GamepadButtons.None;
    }

    private static readonly string[] HintsPositionChoices = ["Auto (avoid dialogue & popups)", "Top center", "Bottom center", "Top right", "Bottom right", "Top left", "Bottom left"];
    private static readonly Configuration Defaults = new();

    public void Draw(float scale, bool advanced = false)
    {
        if (ImGui.IsKeyPressed(ImGuiKey.Escape) && (capturingGamepad || selectedActionId is not null))
        {
            if (capturingGamepad) { capturingGamepad = false; captureAccumulated = GamepadButtons.None; }
            else selectedActionId = null;
        }

        DrawTopModeBar(scale);
        ImGui.Spacing();

        if (statusBanner is not null && ImGui.GetTime() < statusBannerUntil)
        {
            ImGui.TextColored(ConfigStyle.Good, statusBanner);
            ImGui.Spacing();
        }

        if (viewMode == KeybindsViewMode.KeyboardMouse)
        {
            CancelTransientState();
            drawKeyboardAndMouseControls();
            return;
        }

        var defs = viewMode == KeybindsViewMode.ControllerMode ? BuildControllerModeDefs() : BuildNormalDialogueDefs();
        if (selectedActionId is not null && defs.All(d => d.Id != selectedActionId)) CancelTransientState();

        if (capturingGamepad && selectedActionId is not null)
        {
            var target = defs.FirstOrDefault(d => d.Id == selectedActionId);
            if (target is not null) PollGamepadCapture(target);
            else capturingGamepad = false;
        }

        DrawControllerDiagram(defs, scale);
        DrawSelectedActionPicker(defs, scale);
        DrawModeFooterOptions(scale, advanced);
    }

    // ------------------------------------------------------------------ Top Mode Switcher (segmented pill bar)

    private void DrawTopModeBar(float scale)
    {
        var avail = ImGui.GetContentRegionAvail().X;
        var showStyleToggle = viewMode != KeybindsViewMode.KeyboardMouse;
        var styleW = showStyleToggle ? MeasureSegmentedWidth(["Xbox", "PlayStation"], scale) : 0f;
        var modeLabels = new[] { "Controller Mode", "Normal / Dialogue", "Keyboard & Mouse" };
        var modeW = MeasureSegmentedWidth(modeLabels, scale);
        var singleRow = !showStyleToggle || modeW + styleW + 14f * scale <= avail;

        var modeIdx = (int)viewMode;
        if (DrawSegmentedControl("##kb-mode-seg", modeLabels, ref modeIdx, scale, ConfigStyle.Secondary))
        {
            viewMode = (KeybindsViewMode)modeIdx;
            CancelTransientState();
        }

        if (showStyleToggle)
        {
            if (singleRow) ImGui.SameLine(0, MathF.Max(10f * scale, avail - modeW - styleW));
            else ImGui.Spacing();

            var psIdx = config.ControllerPlayStationLabels ? 1 : 0;
            if (DrawSegmentedControl("##kb-style-seg", ["Xbox", "PlayStation"], ref psIdx, scale, ConfigStyle.Secondary))
            {
                config.ControllerPlayStationLabels = psIdx == 1;
                config.Save();
            }
            UiLayout.Tooltip("Switch controller diagram and button labels between Xbox and PlayStation (DualSense).");
        }
    }

    // ------------------------------------------------------------------ Interactive Rubi-style SVG Controller Diagram

    private void DrawControllerDiagram(List<BindingActionDef> defs, float scale)
    {
        var ps = config.ControllerPlayStationLabels;
        var style = ps ? ControllerStyle.PlayStation : ControllerStyle.Xbox;
        var specs = BuildDiagramSpecs(defs, ps);
        var cardH = MathF.Max(38f * scale, ImGui.GetTextLineHeight() * 2.08f + 10f * scale);
        var availW = MathF.Max(480f * scale, ImGui.GetContentRegionAvail().X);
        var layout = ControllerDiagramLayout.ComputeLayout(style, specs, availW, scale, cardH);

        var prevHoverAction = hoveredActionId;
        var prevHoverButton = hoveredSvgButton;
        hoveredActionId = null;
        hoveredSvgButton = GamepadButtons.None;

        var canvasMin = ImGui.GetCursorScreenPos();
        var canvasMax = canvasMin + layout.CanvasSize;
        var draw = ImGui.GetWindowDrawList();
        var rounding = 5f * scale;

        // Regular grey card canvas matching ConfigStyle.Card (ImGuiCol.FrameBg + Separator).
        draw.AddRectFilled(canvasMin, canvasMax, ImGui.GetColorU32(ImGuiCol.FrameBg), rounding);
        draw.AddRect(canvasMin, canvasMax, ImGui.GetColorU32(ImGuiCol.Separator), rounding, ImDrawFlags.None, 1f);

        // Subtle mode header caption inside canvas top-left.
        var modeCaption = viewMode == KeybindsViewMode.ControllerMode
            ? (config.ControllerEnabled ? "CONTROLLER READING MODE · CLICK ANY ACTION TO REBIND" : "CONTROLLER READING MODE (DISABLED)")
            : "NORMAL GAMEPLAY & CUTSCENE TRIGGERS · CLICK ANY ACTION TO REBIND";
        draw.AddText(canvasMin + new Vector2(12f * scale, 6f * scale), ImGui.ColorConvertFloat4ToU32(ConfigStyle.Muted with { W = 0.85f }), modeCaption);

        // 1. Render controller SVG silhouette centered in the canvas.
        var svgOrigin = canvasMin + layout.SvgOrigin;
        DrawSvgVector(draw, ControllerDiagramLayout.GetSvg(style), svgOrigin, layout.SvgSize);
        DrawControllerButtonGlyphs(draw, style, svgOrigin, layout.SvgSize, scale);

        // Determine active highlight sets from previous frame hover & current selection.
        var selectedDef = selectedActionId is not null ? defs.FirstOrDefault(d => d.Id == selectedActionId) : null;
        var activeButtons = ToDiagram(selectedDef?.Get() ?? GamepadButtons.None);
        if (prevHoverButton != GamepadButtons.None) activeButtons |= ToDiagram(prevHoverButton);
        if (prevHoverAction is not null && specs.FirstOrDefault(s => s.Id == prevHoverAction) is { } hovSpec) activeButtons |= hovSpec.Binding;

        // 2. Render Rubi-style orthogonal leader wires (two passes: normal wires first, highlighted wires on top).
        var prevHoverDiagram = ToDiagram(prevHoverButton);
        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var c in layout.Callouts)
            {
                var isSelected = c.Action.Id == selectedActionId;
                var isHovered = c.Action.Id == prevHoverAction || (prevHoverDiagram != DiagramButton.None && c.Action.Binding != DiagramButton.None && (c.Action.Binding & prevHoverDiagram) == prevHoverDiagram);
                var flash = FlashIntensity(c.Action.Id);
                var emphasized = isSelected || isHovered || flash > 0.05f;
                if ((pass == 1) != emphasized) continue;

                var t = Ease(HashId("wire", c.Action.Id), emphasized ? 1f : 0f);
                var baseCol = c.Action.HasConflict ? ImGui.ColorConvertFloat4ToU32(ConfigStyle.Emphasis) : c.Action.AccentAbgr;
                var wireAlpha = c.Action.Remappable ? (0.58f + 0.42f * t) : (0.36f + 0.44f * t);
                var wireCol = WithAlpha(baseCol, wireAlpha);
                var thickness = (1.6f + 1.3f * MathF.Max(t, flash)) * scale;

                foreach (var wire in c.Wires)
                {
                    if (wire.Count < 2) continue;
                    for (var i = 0; i < wire.Count - 1; i++)
                    {
                        var p0 = canvasMin + wire[i];
                        var p1 = canvasMin + wire[i + 1];
                        draw.AddLine(p0, p1, 0x900E0E10u, thickness + 2.2f * scale);
                    }
                    for (var i = 0; i < wire.Count - 1; i++)
                    {
                        var p0 = canvasMin + wire[i];
                        var p1 = canvasMin + wire[i + 1];
                        draw.AddLine(p0, p1, wireCol, thickness);
                    }
                    // Anchor dot on the controller & port dot on the callout edge.
                    var start = canvasMin + wire[0];
                    var end = canvasMin + wire[^1];
                    if (t > 0.08f || flash > 0.08f)
                        draw.AddCircleFilled(start, (4.8f + 2.5f * MathF.Max(t, flash)) * scale, WithAlpha(baseCol, 0.28f * MathF.Max(t, flash)), 16);
                    draw.AddCircleFilled(start, (2.6f + 1.0f * t) * scale, wireCol, 12);
                    draw.AddCircleFilled(end, (2.3f + 0.7f * t) * scale, wireCol, 12);
                }
            }
        }

        // 3. Interactive physical button hotspots directly on the SVG controller!
        foreach (var anchor in ControllerDiagramLayout.GetAnchors(style))
        {
            if (anchor.Button == DiagramButton.None) continue;
            var gpButton = FromDiagram(anchor.Button);
            if (gpButton == GamepadButtons.None) continue;
            var center = svgOrigin + new Vector2(anchor.Point.X / ControllerDiagramLayout.SvgWidth * layout.SvgSize.X, anchor.Point.Y / ControllerDiagramLayout.SvgHeight * layout.SvgSize.Y);
            var radius = MathF.Max(11f * scale, anchor.Radius * (layout.SvgSize.X / ControllerDiagramLayout.SvgWidth));
            var canPickDirectly = selectedDef is not null && IsDirectSvgTarget(selectedDef, gpButton);
            var owners = defs.Where(d => d.Get() != GamepadButtons.None && (d.Get() & gpButton) == gpButton).ToList();

            ImGui.SetCursorScreenPos(center - new Vector2(radius));
            using var id = ImRaii.PushId($"svg-btn-{anchor.Button}");
            var clicked = ImGui.InvisibleButton("##hit", new Vector2(radius * 2f));
            var hovered = ImGui.IsItemHovered();
            if (hovered) hoveredSvgButton = gpButton;

            var isLit = hovered || (activeButtons & anchor.Button) == anchor.Button;
            var glowT = Ease(HashId("btn", anchor.Button.ToString()), isLit ? 1f : canPickDirectly ? 0.32f : 0f);
            if (glowT > 0.02f)
            {
                var ringCol = canPickDirectly && hovered ? 0xFF6CD98Fu : canPickDirectly ? 0xFFEBAA78u : 0xFFE8EEFFu;
                draw.AddCircleFilled(center, radius * 0.92f, WithAlpha(ringCol, 0.16f * glowT), 24);
                draw.AddCircle(center, radius * (0.95f + 0.08f * glowT), WithAlpha(ringCol, 0.78f * glowT), 24, (1.4f + 0.8f * glowT) * scale);
            }

            if (hovered)
            {
                var btnName = GamepadNavigator.ButtonLabel(gpButton, ps);
                var tip = selectedDef is not null
                    ? (canPickDirectly ? $"{btnName} — click to assign to {selectedDef.Label}" : $"{btnName} — not a single-button choice for {selectedDef.Label}")
                    : owners.Count > 0 ? $"{btnName}: {string.Join(", ", owners.Select(o => o.Label))}\nClick to rebind."
                    : $"{btnName} (unbound)";
                ImGui.SetTooltip(tip);
            }

            if (clicked)
            {
                if (selectedDef is not null && canPickDirectly)
                {
                    AssignBinding(selectedDef, gpButton, swapWithPeer: null);
                    selectedActionId = null;
                    capturingGamepad = false;
                }
                else if (owners.Count > 0)
                {
                    selectedActionId = owners[0].Id;
                    capturingGamepad = false;
                }
            }
        }

        // 4. Interactive Action Callout Cards around the perimeter.
        foreach (var c in layout.Callouts)
        {
            var a = c.Action;
            var min = canvasMin + c.CardMin;
            var max = canvasMin + c.CardMax;
            var size = max - min;

            ImGui.SetCursorScreenPos(min);
            using var id = ImRaii.PushId($"callout-{a.Id}");
            var clicked = ImGui.InvisibleButton("##card", size);
            var hovered = ImGui.IsItemHovered();
            var rightClicked = a.Remappable && ImGui.IsItemClicked(ImGuiMouseButton.Right);
            if (hovered) hoveredActionId = a.Id;

            var isSelected = a.Id == selectedActionId;
            var isBtnHovered = prevHoverDiagram != DiagramButton.None && a.Binding != DiagramButton.None && (a.Binding & prevHoverDiagram) == prevHoverDiagram;
            var hoverT = Ease(HashId("card", a.Id), (hovered || isSelected || isBtnHovered) ? 1f : 0f);
            var flash = FlashIntensity(a.Id);

            var cardRound = 5f * scale;
            var conflictCol = ImGui.ColorConvertFloat4ToU32(ConfigStyle.Emphasis);
            var accent = a.HasConflict ? conflictCol : a.AccentAbgr;
            var remappableIdle = ImGui.ColorConvertFloat4ToU32(new Vector4(0.14f, 0.14f, 0.15f, 0.92f));
            var remappableHover = ImGui.ColorConvertFloat4ToU32(isSelected ? new Vector4(0.21f, 0.21f, 0.25f, 0.98f) : new Vector4(0.19f, 0.195f, 0.21f, 0.96f));
            var fixedIdle = ImGui.ColorConvertFloat4ToU32(new Vector4(0.12f, 0.12f, 0.13f, 0.80f));
            var fixedHover = ImGui.ColorConvertFloat4ToU32(new Vector4(0.16f, 0.165f, 0.18f, 0.88f));
            var neutralBorder = ImGui.ColorConvertFloat4ToU32(new Vector4(0.32f, 0.32f, 0.35f, a.Remappable ? 0.85f : 0.60f));
            var bgCol = a.Remappable ? LerpColor(remappableIdle, remappableHover, hoverT) : LerpColor(fixedIdle, fixedHover, hoverT);
            var borderCol = isSelected
                ? WithAlpha(accent, 0.95f)
                : a.HasConflict
                    ? WithAlpha(conflictCol, 0.72f + 0.25f * hoverT)
                    : LerpColor(neutralBorder, WithAlpha(accent, 0.85f), hoverT);

            draw.AddRectFilled(min, max, bgCol, cardRound);
            if (flash > 0.01f)
                draw.AddRectFilled(min, max, WithAlpha(0xFF6CD98Fu, 0.22f * flash), cardRound);

            // Subtle accent bar on the wire-connected side.
            var barThick = (2.5f + 1.0f * hoverT) * scale;
            if (c.Side == CalloutSide.Left)
                draw.AddRectFilled(new Vector2(max.X - barThick, min.Y + 4f * scale), new Vector2(max.X, max.Y - 4f * scale), WithAlpha(accent, a.Remappable ? 0.88f : 0.45f), 2f * scale);
            else if (c.Side == CalloutSide.Right)
                draw.AddRectFilled(new Vector2(min.X, min.Y + 4f * scale), new Vector2(min.X + barThick, max.Y - 4f * scale), WithAlpha(accent, a.Remappable ? 0.88f : 0.45f), 2f * scale);
            else if (c.Side == CalloutSide.Top)
                draw.AddRectFilled(new Vector2(min.X + 6f * scale, max.Y - barThick), new Vector2(max.X - 6f * scale, max.Y), WithAlpha(accent, a.Remappable ? 0.88f : 0.45f), 2f * scale);
            else
                draw.AddRectFilled(new Vector2(min.X + 6f * scale, min.Y), new Vector2(max.X - 6f * scale, min.Y + barThick), WithAlpha(accent, a.Remappable ? 0.88f : 0.45f), 2f * scale);

            draw.AddRect(min, max, borderCol, cardRound, ImDrawFlags.None, isSelected ? 1.6f * scale : 1f);

            // Text & button pill inside callout card.
            var padX = 8f * scale;
            var padY = 5f * scale;
            var badgeText = a.FixedBadge ?? FormatShortCombo(FromDiagram(a.Binding), ps);
            var badgeSize = ImGui.CalcTextSize(badgeText) + new Vector2(10f * scale, 2f * scale);
            var badgePos = new Vector2(min.X + padX, min.Y + padY);
            draw.AddRectFilled(badgePos, badgePos + badgeSize, WithAlpha(accent, a.Remappable ? 0.22f : 0.13f), 4f * scale);
            draw.AddRect(badgePos, badgePos + badgeSize, WithAlpha(accent, a.Remappable ? 0.65f : 0.35f), 4f * scale);
            var textMain = ImGui.GetColorU32(ImGuiCol.Text);
            var textMuted = ImGui.ColorConvertFloat4ToU32(ConfigStyle.Muted);
            draw.AddText(badgePos + new Vector2(5f * scale, 1f * scale), a.Remappable ? textMain : textMuted, badgeText);

            var titleX = badgePos.X + badgeSize.X + 6f * scale;
            var titleAvail = MathF.Max(20f * scale, max.X - padX - titleX);
            var titleText = UiLayout.TruncateToWidth(a.Label, titleAvail);
            draw.AddText(new Vector2(titleX, badgePos.Y + 1f * scale), a.Remappable ? textMain : textMuted, titleText);

            var subY = badgePos.Y + badgeSize.Y + 2f * scale;
            var subText = a.HasConflict ? $"! {a.SharedNote}" : a.SharedNote ?? a.Detail;
            var subCol = a.HasConflict ? conflictCol : a.SharedNote is not null ? ImGui.ColorConvertFloat4ToU32(ConfigStyle.Primary) : textMuted;
            draw.AddText(new Vector2(min.X + padX, subY), subCol, UiLayout.TruncateToWidth(subText, MathF.Max(20f * scale, size.X - padX * 2f)));

            if (hovered)
            {
                var tip = a.Remappable
                    ? $"{a.Label} ({badgeText})\n{a.Detail}{(a.SharedNote is not null ? $"\n{a.SharedNote}" : "")}\nClick to change button · Right-click for quick menu."
                    : $"{a.Label} ({badgeText})\n{a.Detail}\nFixed directional control.";
                ImGui.SetTooltip(tip);
            }

            if (clicked && a.Remappable)
            {
                selectedActionId = isSelected ? null : a.Id;
                capturingGamepad = false;
            }
            if (rightClicked)
            {
                selectedActionId = a.Id;
                capturingGamepad = false;
                ImGui.OpenPopup($"ctx-bind-{a.Id}");
            }
            if (a.Remappable && defs.FirstOrDefault(d => d.Id == a.Id) is { } ctxDef)
                DrawContextBindPopup($"ctx-bind-{a.Id}", ctxDef, defs, ps);
        }

        // Advance layout cursor cleanly past the canvas.
        ImGui.SetCursorScreenPos(new Vector2(canvasMin.X, canvasMax.Y + 6f * scale));
        ImGui.Dummy(Vector2.Zero);

        // 5. Unbound actions tray (if any remappable action is set to None).
        if (layout.Unbound.Count > 0)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(ConfigStyle.Muted, "Unbound:");
            foreach (var u in layout.Unbound)
            {
                var chipLabel = $"+ {u.Label}##unbound-{u.Id}";
                UiLayout.FlowSameLine(UiLayout.ButtonWidth(chipLabel, 6f * scale), 6f * scale);
                var isSel = selectedActionId == u.Id;
                using var col = isSel ? ImRaii.PushColor(ImGuiCol.Button, ConfigStyle.Secondary with { W = 0.45f }) : null;
                if (ImGui.Button(chipLabel)) { selectedActionId = isSel ? null : u.Id; capturingGamepad = false; }
                UiLayout.Tooltip($"{u.Detail}\nClick to assign a controller button.");
            }
            ImGui.Spacing();
        }
    }

    // ------------------------------------------------------------------ Non-modal Action Rebind Panel + Live Gamepad Capture

    private void DrawSelectedActionPicker(List<BindingActionDef> defs, float scale)
    {
        if (selectedActionId is null) return;
        var def = defs.FirstOrDefault(d => d.Id == selectedActionId);
        if (def is null) return;

        var ps = config.ControllerPlayStationLabels;
        var current = def.Get();
        var currentLabel = current == GamepadButtons.None ? "Unbound" : FormatShortCombo(current, ps);

        ConfigStyle.Card($"rebind-panel-{def.Id}", $"Rebind: {def.Label}", () =>
        {
            ImGui.TextColored(ConfigStyle.Muted, "Click a button directly on the controller diagram above, pick below, or press a button on your controller.");
            ImGui.Spacing();

            // Live gamepad press capture button + Unbind + Done.
            var listenLabel = capturingGamepad ? "Press button on controller… (Esc cancels)" : "Listen for controller press…";
            using (capturingGamepad ? ImRaii.PushColor(ImGuiCol.Button, ConfigStyle.Secondary with { W = 0.50f }) : null)
            {
                if (ImGui.Button($"{listenLabel}##listen-pad"))
                {
                    capturingGamepad = !capturingGamepad;
                    captureWaitingForRelease = true;
                    captureAccumulated = GamepadButtons.None;
                    captureFirstPressTime = 0;
                }
            }
            UiLayout.FlowSameLine(UiLayout.ButtonWidth("Unbind"), 8f * scale);
            using (ImRaii.Disabled(current == GamepadButtons.None))
            {
                if (ImGui.Button("Unbind##rebind-none"))
                {
                    AssignBinding(def, GamepadButtons.None, swapWithPeer: null);
                    capturingGamepad = false;
                }
            }
            UiLayout.FlowSameLine(UiLayout.ButtonWidth("Done"), 8f * scale);
            if (ImGui.Button("Done##rebind-close")) CancelTransientState();

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.Spacing();

            // Responsive button/combo choice grid with conflict visibility and 1-click Swap.
            var avail = MathF.Max(200f * scale, UiLayout.CurrentContentRightScreenX - ImGui.GetCursorScreenPos().X);
            var cols = UiLayout.FitColumns(avail, def.AllowCombos ? 3 : 5, def.AllowCombos ? 165f : 108f, 6f * scale);
            using var tbl = ImRaii.Table("##rebind-choices-grid", cols, ImGuiTableFlags.SizingStretchSame);
            if (!tbl.Success) return;

            var choices = def.Choices.Contains(current) || current == GamepadButtons.None
                ? def.Choices
                : [.. def.Choices, current];

            foreach (var choice in choices)
            {
                ImGui.TableNextColumn();
                using var cid = ImRaii.PushId((int)choice);
                var isCur = choice == current;
                var owner = defs.FirstOrDefault(d => d.Id != def.Id && d.Get() == choice);
                var isIntentionalShare = owner is not null && !config.ControllerAutoScan
                    && ((def.Id == "scan" && owner.Id == "mine") || (def.Id == "mine" && owner.Id == "scan"));
                var label = FormatShortCombo(choice, ps);
                var sub = isCur ? "current" : owner is not null ? (isIntentionalShare ? $"shared: {owner.Label}" : $"used: {owner.Label}") : string.Empty;

                var cellAvail = ImGui.GetContentRegionAvail().X;
                var swapW = owner is not null && !isCur && !isIntentionalShare ? UiLayout.SmallButtonWidth("Swap") + 4f * scale : 0f;
                var btnW = MathF.Max(52f * scale, cellAvail - swapW);

                using (isCur ? ImRaii.PushColor(ImGuiCol.Button, ConfigStyle.Secondary with { W = 0.42f }) : null)
                using (owner is not null && !isCur && !isIntentionalShare ? ImRaii.PushColor(ImGuiCol.Border, ConfigStyle.Emphasis with { W = 0.7f }) : null)
                {
                    var text = string.IsNullOrEmpty(sub) ? label : $"{label}  ·  {sub}";
                    if (ImGui.Button(UiLayout.TruncateToWidth(text, btnW - 8f * scale) + "##pick", new Vector2(btnW, 0)))
                    {
                        AssignBinding(def, choice, swapWithPeer: null);
                        capturingGamepad = false;
                    }
                    if (ImGui.IsItemHovered() && !string.IsNullOrEmpty(sub))
                        ImGui.SetTooltip($"{label} ({sub})\nClick to bind{(owner is not null && !isIntentionalShare ? " (allows sharing) or click Swap to exchange buttons." : ".")}");
                }

                if (swapW > 0f && owner is not null)
                {
                    ImGui.SameLine(0, 4f * scale);
                    if (ImGui.SmallButton("Swap"))
                    {
                        AssignBinding(def, choice, swapWithPeer: owner);
                        capturingGamepad = false;
                    }
                    UiLayout.Tooltip($"Swap {def.Label} and {owner.Label} ({FormatShortCombo(current, ps)} ↔ {label}).");
                }
            }
        }, ConfigStyle.Primary, currentLabel, current == GamepadButtons.None ? ConfigStyle.Muted : ConfigStyle.Secondary);
    }

    private void DrawContextBindPopup(string popupId, BindingActionDef def, List<BindingActionDef> defs, bool ps)
    {
        using var pop = ImRaii.Popup(popupId);
        if (!pop.Success) return;

        ImGui.TextColored(ConfigStyle.Primary, def.Label);
        ImGui.Separator();
        var current = def.Get();
        if (ImGui.MenuItem("Listen for controller press…"))
        {
            selectedActionId = def.Id;
            capturingGamepad = true;
            captureWaitingForRelease = true;
            captureAccumulated = GamepadButtons.None;
            captureFirstPressTime = 0;
        }
        if (ImGui.MenuItem("Unbind (None)", "", current == GamepadButtons.None))
        {
            AssignBinding(def, GamepadButtons.None, swapWithPeer: null);
            selectedActionId = null;
        }
        ImGui.Separator();

        foreach (var choice in def.Choices)
        {
            var owner = defs.FirstOrDefault(d => d.Id != def.Id && d.Get() == choice);
            var label = FormatShortCombo(choice, ps);
            if (owner is not null)
            {
                if (ImGui.MenuItem($"{label}  (Swap with {owner.Label})", "", choice == current))
                {
                    AssignBinding(def, choice, swapWithPeer: owner);
                    selectedActionId = null;
                }
            }
            else if (ImGui.MenuItem(label, "", choice == current))
            {
                AssignBinding(def, choice, swapWithPeer: null);
                selectedActionId = null;
            }
        }
    }

    // ------------------------------------------------------------------ Context Footer Settings

    private void DrawModeFooterOptions(float scale, bool advanced)
    {
        if (viewMode == KeybindsViewMode.ControllerMode)
        {
            ConfigStyle.Card("kb-ctrl-quick", "Controller Reading Mode & Display", () =>
            {
                ConfigStyle.KeySetting(() =>
                {
                    var en = config.ControllerEnabled;
                    if (ImGui.Checkbox("Enable controller reading mode", ref en)) { config.ControllerEnabled = en; config.Save(); }
                });
                UiLayout.FlowSameLine(ImGui.CalcTextSize("Macro:").X + ImGui.CalcTextSize("/hachidori pad").X + UiLayout.SmallButtonWidth("Copy") + 10 * scale, 14 * scale);
                ImGui.TextColored(ConfigStyle.Muted, "Macro:"); ImGui.SameLine(0, 4 * scale);
                ImGui.TextColored(ConfigStyle.Secondary, "/hachidori pad"); ImGui.SameLine(0, 6 * scale);
                if (ImGui.SmallButton("Copy##kb-pad-macro")) { ImGui.SetClipboardText("/hachidori pad"); SetStatus("Copied /hachidori pad."); }

                if (!config.ControllerEnabled) return;
                ImGui.Spacing();

                ConfigStyle.Grid("##kb-ctrl-flags", 210f,
                    () =>
                    {
                        var auto = config.ControllerAutoScan;
                        if (ImGui.Checkbox("Auto-scan under cursor", ref auto)) { config.ControllerAutoScan = auto; onChanged(true); }
                        UiLayout.Tooltip("When off, press the Look up word button to open the popup for the selected word.");
                        var autoFocus = config.ControllerAutoFocusMiningTarget;
                        if (ImGui.Checkbox("Auto-focus highlighted word", ref autoFocus)) { config.ControllerAutoFocusMiningTarget = autoFocus; onChanged(true); }
                        UiLayout.Tooltip("When word highlighting (i+1 / Jiten.moe) is enabled, entering controller mode jumps directly to the first i+1 or unknown word in dialogue, subtitles, battle talk, speech bubbles, or backlog — never random UI menus.");
                        var hints = config.ControllerShowHints;
                        if (ImGui.Checkbox("Show button hints", ref hints)) { config.ControllerShowHints = hints; onChanged(true); }
                    },
                    () =>
                    {
                        var psLbl = config.ControllerPlayStationLabels;
                        if (ImGui.Checkbox("PlayStation labels", ref psLbl)) { config.ControllerPlayStationLabels = psLbl; onChanged(true); }
                        if (PlatformInfo.Current.IsSteamDeck)
                        {
                            using (ImRaii.Disabled()) { var off = false; ImGui.Checkbox("DualSense/DS4 touchpad", ref off); }
                            UiLayout.Tooltip("Steam Deck trackpads already move the reading cursor automatically via Steam Input mouse.");
                        }
                        else
                        {
                            var tp = config.ControllerUseTouchpad;
                            if (ImGui.Checkbox("DualSense/DS4 touchpad", ref tp)) { config.ControllerUseTouchpad = tp; onChanged(true); }
                        }
                    });

                if (config.ControllerShowHints)
                {
                    ImGui.Spacing();
                    var posIdx = Math.Clamp((int)config.ControllerHintsPosition, 0, HintsPositionChoices.Length - 1);
                    ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Hints position", 250f, 120f));
                    if (ImGui.Combo("Hints position", ref posIdx, HintsPositionChoices, HintsPositionChoices.Length)) { config.ControllerHintsPosition = (ControllerHintsPosition)posIdx; config.Save(); }
                    var compact = config.ControllerCompactHints;
                    if (ImGui.Checkbox("Compact button hints", ref compact)) { config.ControllerCompactHints = compact; onChanged(true); }
                    UiLayout.Tooltip("Shows only the core actions (move, mine/look up, audio, entry, backlog, exit) so the hints card stays minimal.");
                }
                if (!config.ControllerAutoScan && config.ControllerScanButton == GamepadButtons.None)
                    ImGui.TextColored(ConfigStyle.Emphasis, "Assign a Look up word button above so you can open popups.");

                if (!advanced) return;
                ConfigStyle.SubHeading("Advanced", ConfigStyle.Muted);
                ConfigStyle.Grid("##kb-ctrl-adv-flags", 210f,
                    () =>
                    {
                        var word = config.ControllerStartInWordMode;
                        if (ImGui.Checkbox("Start in word mode", ref word)) { config.ControllerStartInWordMode = word; onChanged(true); }
                        var autoBack = config.ControllerAutoOpenBacklog;
                        if (ImGui.Checkbox("Auto-open backlog in cutscenes", ref autoBack)) { config.ControllerAutoOpenBacklog = autoBack; onChanged(true); }
                        UiLayout.Tooltip("When opening controller mode during a cutscene with no dialogue box on screen, automatically open the backlog at the previous line. Never triggers in freeroam.");
                        var chatBack = config.ControllerBacklogIncludeChat;
                        if (ImGui.Checkbox("Include chat in backlog", ref chatBack)) { config.ControllerBacklogIncludeChat = chatBack; onChanged(true); }
                    },
                    () =>
                    {
                        var pin = config.ControllerPinOnAdvance;
                        if (ImGui.Checkbox("Pin line on auto-advance", ref pin)) { config.ControllerPinOnAdvance = pin; onChanged(true); }
                        var exitClose = config.ControllerExitWhenDialogueCloses;
                        if (ImGui.Checkbox("Exit when dialogue closes", ref exitClose)) { config.ControllerExitWhenDialogueCloses = exitClose; onChanged(true); }
                        var hideTint = config.ControllerHideScreenTint;
                        if (ImGui.Checkbox("Hide screen tint while active", ref hideTint)) { config.ControllerHideScreenTint = hideTint; onChanged(true); }
                        UiLayout.Tooltip("Removes Dalamud's slight dark screen tint while controller reading mode is active.");
                    });
                ImGui.Spacing();
                var speed = config.ControllerCursorSpeed;
                ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Left stick cursor speed", 240f, 120f));
                if (ImGui.SliderFloat("Left stick cursor speed", ref speed, 300f, 2000f, "%.0f px/s")) config.ControllerCursorSpeed = Math.Clamp(speed, 300f, 2000f);
                if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) { config.ControllerCursorSpeed = Defaults.ControllerCursorSpeed; config.Save(); }
                if (ImGui.IsItemDeactivatedAfterEdit()) config.Save();
            }, ConfigStyle.Primary, config.ControllerEnabled ? "ON" : "OFF", config.ControllerEnabled ? ConfigStyle.Good : ConfigStyle.Muted, defaultOpen: true);
            return;
        }

        // Normal / Dialogue trigger tuning options right beneath the Normal / Dialogue diagram.
        ConfigStyle.Card("kb-normal-opts", "Trigger Behavior (Normal Gameplay & Cutscenes)", () =>
        {
            var holdTrig = (int)config.ControllerTriggerMode;
            ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Controller mode trigger style", 200f, 110f));
            if (ImGui.Combo("Controller mode trigger style", ref holdTrig, ["Hold to toggle", "Press to toggle"], 2))
            {
                config.ControllerTriggerMode = (ControllerTriggerMode)holdTrig;
                config.Save();
            }

            if (config.ControllerQuickReplayButton != GamepadButtons.None)
            {
                var qrTrig = (int)config.ControllerQuickReplayTriggerMode;
                ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Voice repeat trigger style", 200f, 110f));
                if (ImGui.Combo("Voice repeat trigger style", ref qrTrig, ["Hold to repeat", "Press to repeat"], 2))
                {
                    config.ControllerQuickReplayTriggerMode = (ControllerTriggerMode)qrTrig;
                    config.Save();
                }
                var qrCut = config.ControllerQuickReplayCutsceneOnly;
                UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Cutscenes / dialogue only##kb-qr-cut"), 12f * scale);
                if (ImGui.Checkbox("Cutscenes / dialogue only##kb-qr-cut", ref qrCut)) { config.ControllerQuickReplayCutsceneOnly = qrCut; config.Save(); }
            }

            if (config.ControllerBlurToggleButton != GamepadButtons.None)
            {
                var blurTrig = (int)config.ControllerBlurToggleTriggerMode;
                ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Voiced blur trigger style", 200f, 110f));
                if (ImGui.Combo("Voiced blur trigger style", ref blurTrig, ["Hold to toggle", "Press to toggle"], 2))
                {
                    config.ControllerBlurToggleTriggerMode = (ControllerTriggerMode)blurTrig;
                    config.Save();
                }
                var blurAct = (int)config.ControllerBlurToggleAction;
                ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Blur button action", 240f, 120f));
                if (ImGui.Combo("Blur button action", ref blurAct, ["Toggle blur on / off", "Reveal current line (re-blurs next line)"], 2))
                {
                    config.ControllerBlurToggleAction = (VoicedBlurToggleAction)blurAct;
                    config.Save();
                }
                var blurCut = config.ControllerBlurToggleCutsceneOnly;
                UiLayout.FlowSameLine(UiLayout.CheckboxWidth("Cutscenes / dialogue only##kb-blur-cut"), 12f * scale);
                if (ImGui.Checkbox("Cutscenes / dialogue only##kb-blur-cut", ref blurCut)) { config.ControllerBlurToggleCutsceneOnly = blurCut; config.Save(); }
            }

            var anyHold = (config.ControllerHoldButton != GamepadButtons.None && config.ControllerTriggerMode == ControllerTriggerMode.Hold)
                || (config.ControllerQuickReplayButton != GamepadButtons.None && config.ControllerQuickReplayTriggerMode == ControllerTriggerMode.Hold)
                || (config.ControllerBlurToggleButton != GamepadButtons.None && config.ControllerBlurToggleTriggerMode == ControllerTriggerMode.Hold);
            if (anyHold)
            {
                var holdSec = config.ControllerHoldSeconds;
                ImGui.SetNextItemWidth(UiLayout.LabeledControlWidth("Hold duration", 200f, 110f));
                if (ImGui.SliderFloat("Hold duration", ref holdSec, 0.2f, 1.5f, "%.1f s")) config.ControllerHoldSeconds = Math.Clamp(holdSec, 0.2f, 1.5f);
                if (ImGui.IsItemDeactivatedAfterEdit()) config.Save();
            }
        }, ConfigStyle.Primary, defaultOpen: true);
    }

    // ------------------------------------------------------------------ Action Definitions & Conflict Mapping

    private List<BindingActionDef> BuildControllerModeDefs()
    {
        var defs = new List<BindingActionDef>(11);
        if (!config.ControllerAutoScan)
            defs.Add(new("scan", "Look up word", "Open popup under cursor", "Lookup", ControllerDiagramLayout.WireAccent, () => config.ControllerScanButton, v => config.ControllerScanButton = v, ModeBindChoices, false));
        defs.Add(new("mine", "Mine to Anki", "Save selected word to Anki", "Mining", ControllerDiagramLayout.WireAccent, () => config.ControllerMineButton, v => config.ControllerMineButton = v, ModeBindChoices, false));
        defs.Add(new("audio", "Play audio", "Play word pronunciation", "Audio", ControllerDiagramLayout.WireTeal, () => config.ControllerAudioButton, v => config.ControllerAudioButton = v, ModeBindChoices, false));
        defs.Add(new("wordmode", "Word / char mode", "Toggle word or character cursor", "Navigation", ControllerDiagramLayout.WirePrimary, () => config.ControllerWordModeButton, v => config.ControllerWordModeButton = v, ModeBindChoices, false));
        defs.Add(new("back", "Back / exit", "Close popup, step back, or exit", "Navigation", ControllerDiagramLayout.WireMuted, () => config.ControllerBackExitButton, v => config.ControllerBackExitButton = v, ModeBindChoices, false));
        defs.Add(new("prev", "Previous entry", "Previous dictionary entry", "Popup", ControllerDiagramLayout.WirePrimary, () => config.ControllerPrevEntryButton, v => config.ControllerPrevEntryButton = v, ModeBindChoices, false));
        defs.Add(new("next", "Next entry", "Next dictionary entry", "Popup", ControllerDiagramLayout.WirePrimary, () => config.ControllerNextEntryButton, v => config.ControllerNextEntryButton = v, ModeBindChoices, false));
        defs.Add(new("dive", "Dive into popup", "Look up words inside definitions", "Popup", ControllerDiagramLayout.WireViolet, () => config.ControllerDiveButton, v => config.ControllerDiveButton = v, ModeBindChoices, false));
        defs.Add(new("window", "Cycle UI window", "Jump between dialogue & UI windows", "Navigation", ControllerDiagramLayout.WireViolet, () => config.ControllerWindowButton, v => config.ControllerWindowButton = v, ModeBindChoices, false));
        defs.Add(new("history", "Dialogue backlog", "Toggle dialogue history drawer", "Backlog", ControllerDiagramLayout.WireAmber, () => config.ControllerHistoryButton, v => config.ControllerHistoryButton = v, ModeBindChoices, false));
        defs.Add(new("replay", "Replay line voice", "Repeat selected line's voice clip", "Audio", ControllerDiagramLayout.WireAmber, () => config.ControllerReplayVoiceButton, v => config.ControllerReplayVoiceButton = v, ModeBindChoices, false));
        defs.Add(new("known", "Mark word known", "Mark selected word as known (Jiten / highlights)", "Mining", ControllerDiagramLayout.WireTeal, () => config.ControllerKnownButton, v => config.ControllerKnownButton = v, ModeBindChoices, false));
        defs.Add(new("ignore", "Ignore word", "Hide selected word from highlights", "Mining", ControllerDiagramLayout.WireMuted, () => config.ControllerIgnoreButton, v => config.ControllerIgnoreButton = v, ModeBindChoices, false));
        return defs;
    }

    private List<BindingActionDef> BuildNormalDialogueDefs()
    {
        var holdDesc = config.ControllerTriggerMode == ControllerTriggerMode.Hold ? $"Hold {config.ControllerHoldSeconds:0.0}s to toggle" : "Press to toggle";
        var qrDesc = (config.ControllerQuickReplayTriggerMode == ControllerTriggerMode.Hold ? $"Hold {config.ControllerHoldSeconds:0.0}s" : "Press")
            + (config.ControllerQuickReplayCutsceneOnly ? " · cutscenes only" : " · anytime");
        var blurAct = config.ControllerBlurToggleAction == VoicedBlurToggleAction.RevealCurrentLine ? "Reveal line" : "Toggle blur";
        var blurDesc = (config.ControllerBlurToggleTriggerMode == ControllerTriggerMode.Hold ? $"Hold {config.ControllerHoldSeconds:0.0}s" : "Press")
            + $" · {blurAct}" + (config.ControllerBlurToggleCutsceneOnly ? " · cutscenes" : "");

        return
        [
            new("enter-pad", "Controller Reading Mode", holdDesc, "Activation", ControllerDiagramLayout.WireAccent, () => config.ControllerHoldButton, v => config.ControllerHoldButton = v, HoldTriggerChoices, true),
            new("quick-replay", "Cutscene Voice Repeat", qrDesc, "Voice", ControllerDiagramLayout.WireTeal, () => config.ControllerQuickReplayButton, v => config.ControllerQuickReplayButton = v, OutsideTriggerChoices, true),
            new("blur-toggle", "Voiced Dialogue Blur", blurDesc, "Listening", ControllerDiagramLayout.WireAmber, () => config.ControllerBlurToggleButton, v => config.ControllerBlurToggleButton = v, OutsideTriggerChoices, true),
        ];
    }

    private List<DiagramActionSpec> BuildDiagramSpecs(List<BindingActionDef> defs, bool ps)
    {
        var conflictInput = defs.Select(d => (d.Id, d.Label, ToDiagram(d.Get()), Remappable: true)).ToList();
        var conflicts = ControllerDiagramLayout.AnalyzeConflicts(conflictInput, config.ControllerAutoScan);

        var specs = new List<DiagramActionSpec>(defs.Count + 5);
        foreach (var d in defs)
        {
            conflicts.TryGetValue(d.Id, out var c);
            specs.Add(new DiagramActionSpec(
                d.Id, d.Label, d.Detail, d.Category, d.WireColor, ToDiagram(d.Get()),
                Remappable: true, AllowCombos: d.AllowCombos,
                SharedNote: c.SharedNote, HasConflict: c.HasConflict));
        }

        if (viewMode == KeybindsViewMode.ControllerMode)
        {
            // Read-only fixed directional & system controls (like Rubi's D-pad / sticks / touchscreen callouts).
            specs.Add(new("fixed-dpad", "Move cursor", "Word / char · ↑↓ backlog", "Fixed", ControllerDiagramLayout.WireTeal, DiagramButton.None, Remappable: false, IsDpad: true, FixedBadge: "D-Pad"));
            specs.Add(new("fixed-lstick", "Free pointer", "Move virtual cursor freely", "Fixed", ControllerDiagramLayout.WireTeal, DiagramButton.None, Remappable: false, IsLeftStick: true, FixedBadge: ps ? "L-Stick" : "LS"));
            specs.Add(new("fixed-rstick", "Scroll definitions", "Scroll popup or backlog list", "Fixed", ControllerDiagramLayout.WireTeal, DiagramButton.None, Remappable: false, IsRightStick: true, FixedBadge: ps ? "R-Stick" : "RS"));
            specs.Add(new("fixed-exit", "Quick exit", "Leave controller reading mode", "Fixed", ControllerDiagramLayout.WireMuted, DiagramButton.Select | DiagramButton.Start, Remappable: false, FixedBadge: ps ? "Create / Opt" : "View / Menu"));
            if (ps && config.ControllerUseTouchpad && !PlatformInfo.Current.IsSteamDeck)
                specs.Add(new("fixed-touchpad", "Touchpad cursor", "Slide finger to point at text", "Fixed", ControllerDiagramLayout.WirePrimary, DiagramButton.None, Remappable: false, IsTouchpad: true, FixedBadge: "Touchpad"));
        }

        return specs;
    }

    private static DiagramButton ToDiagram(GamepadButtons gp)
    {
        var mask = DiagramButton.None;
        if (gp.HasFlag(GamepadButtons.South)) mask |= DiagramButton.South;
        if (gp.HasFlag(GamepadButtons.East)) mask |= DiagramButton.East;
        if (gp.HasFlag(GamepadButtons.West)) mask |= DiagramButton.West;
        if (gp.HasFlag(GamepadButtons.North)) mask |= DiagramButton.North;
        if (gp.HasFlag(GamepadButtons.L1)) mask |= DiagramButton.L1;
        if (gp.HasFlag(GamepadButtons.R1)) mask |= DiagramButton.R1;
        if (gp.HasFlag(GamepadButtons.L2)) mask |= DiagramButton.L2;
        if (gp.HasFlag(GamepadButtons.R2)) mask |= DiagramButton.R2;
        if (gp.HasFlag(GamepadButtons.L3)) mask |= DiagramButton.L3;
        if (gp.HasFlag(GamepadButtons.R3)) mask |= DiagramButton.R3;
        if (gp.HasFlag(GamepadButtons.Select)) mask |= DiagramButton.Select;
        if (gp.HasFlag(GamepadButtons.Start)) mask |= DiagramButton.Start;
        if (gp.HasFlag(GamepadButtons.DpadDown)) mask |= DiagramButton.DpadDown;
        if (gp.HasFlag(GamepadButtons.DpadUp)) mask |= DiagramButton.DpadUp;
        if (gp.HasFlag(GamepadButtons.DpadLeft)) mask |= DiagramButton.DpadLeft;
        if (gp.HasFlag(GamepadButtons.DpadRight)) mask |= DiagramButton.DpadRight;
        return mask;
    }

    private static GamepadButtons FromDiagram(DiagramButton db)
    {
        var mask = GamepadButtons.None;
        if (db.HasFlag(DiagramButton.South)) mask |= GamepadButtons.South;
        if (db.HasFlag(DiagramButton.East)) mask |= GamepadButtons.East;
        if (db.HasFlag(DiagramButton.West)) mask |= GamepadButtons.West;
        if (db.HasFlag(DiagramButton.North)) mask |= GamepadButtons.North;
        if (db.HasFlag(DiagramButton.L1)) mask |= GamepadButtons.L1;
        if (db.HasFlag(DiagramButton.R1)) mask |= GamepadButtons.R1;
        if (db.HasFlag(DiagramButton.L2)) mask |= GamepadButtons.L2;
        if (db.HasFlag(DiagramButton.R2)) mask |= GamepadButtons.R2;
        if (db.HasFlag(DiagramButton.L3)) mask |= GamepadButtons.L3;
        if (db.HasFlag(DiagramButton.R3)) mask |= GamepadButtons.R3;
        if (db.HasFlag(DiagramButton.Select)) mask |= GamepadButtons.Select;
        if (db.HasFlag(DiagramButton.Start)) mask |= GamepadButtons.Start;
        if (db.HasFlag(DiagramButton.DpadDown)) mask |= GamepadButtons.DpadDown;
        if (db.HasFlag(DiagramButton.DpadUp)) mask |= GamepadButtons.DpadUp;
        if (db.HasFlag(DiagramButton.DpadLeft)) mask |= GamepadButtons.DpadLeft;
        if (db.HasFlag(DiagramButton.DpadRight)) mask |= GamepadButtons.DpadRight;
        return mask;
    }

    private void AssignBinding(BindingActionDef target, GamepadButtons desired, BindingActionDef? swapWithPeer)
    {
        var old = target.Get();
        var ps = config.ControllerPlayStationLabels;
        if (swapWithPeer is not null)
        {
            swapWithPeer.Set(old);
            target.Set(desired);
            Flash(swapWithPeer.Id);
            SetStatus($"Swapped {target.Label} ({FormatShortCombo(desired, ps)}) ↔ {swapWithPeer.Label} ({(old == GamepadButtons.None ? "Unbound" : FormatShortCombo(old, ps))}).");
        }
        else
        {
            target.Set(desired);
            SetStatus(desired == GamepadButtons.None
                ? $"Unbound {target.Label}."
                : $"Bound {target.Label} to {FormatShortCombo(desired, ps)}.");
        }
        Flash(target.Id);
        config.Save();
    }

    private static bool IsDirectSvgTarget(BindingActionDef def, GamepadButtons singleButton) =>
        def.Choices.Contains(singleButton) || (def.AllowCombos && singleButton != GamepadButtons.None);

    // ------------------------------------------------------------------ Live Gamepad Capture

    private void PollGamepadCapture(BindingActionDef target)
    {
        var raw = ReadCurrentGamepadButtons();
        if (captureWaitingForRelease)
        {
            if (raw == GamepadButtons.None) captureWaitingForRelease = false;
            return;
        }

        if (raw != GamepadButtons.None)
        {
            if (captureAccumulated == GamepadButtons.None) captureFirstPressTime = ImGui.GetTime();
            captureAccumulated |= raw;
            if (!target.AllowCombos)
            {
                // Pick the first valid single button from the mask.
                foreach (var b in target.Choices)
                {
                    if ((captureAccumulated & b) == b)
                    {
                        AssignBinding(target, b, swapWithPeer: null);
                        capturingGamepad = false;
                        captureAccumulated = GamepadButtons.None;
                        selectedActionId = null;
                        return;
                    }
                }
            }
            return;
        }

        // Released after pressing (or combo settled).
        if (captureAccumulated != GamepadButtons.None && ImGui.GetTime() - captureFirstPressTime >= 0.04)
        {
            var captured = captureAccumulated;
            capturingGamepad = false;
            captureAccumulated = GamepadButtons.None;
            if (target.AllowCombos || target.Choices.Contains(captured))
            {
                AssignBinding(target, captured, swapWithPeer: null);
                selectedActionId = null;
            }
            else
            {
                SetStatus($"Button {FormatShortCombo(captured, config.ControllerPlayStationLabels)} cannot be assigned to {target.Label}.");
            }
        }
    }

    private static GamepadButtons ReadCurrentGamepadButtons()
    {
        try
        {
            if (DalamudServices.Gamepad is null) return GamepadButtons.None;
            var mask = GamepadButtons.None;
            foreach (var b in AllSingleButtons)
                if (DalamudServices.Gamepad.Raw(b) > 0) mask |= b;
            return mask;
        }
        catch { return GamepadButtons.None; }
    }

    // ------------------------------------------------------------------ Vector & UI Drawing Helpers

    private static void DrawSvgVector(ImDrawListPtr draw, SvgImage vector, Vector2 origin, Vector2 size)
    {
        var textCol = ImGui.GetColorU32(ImGuiCol.Text);
        uint Resolve(uint color) => color == SvgImage.CurrentColor ? textCol : color;

        foreach (var prim in vector.Layout(origin, size))
        {
            if (prim is SvgShape shape)
            {
                if (shape.Fill is { } fill)
                {
                    var c = Resolve(fill);
                    for (var i = 0; i + 2 < shape.Triangles.Count; i += 3)
                        draw.AddTriangleFilled(shape.Points[shape.Triangles[i]], shape.Points[shape.Triangles[i + 1]], shape.Points[shape.Triangles[i + 2]], c);
                }
                if (shape.Stroke is { } stroke)
                {
                    var c = Resolve(stroke);
                    var count = shape.Closed ? shape.Points.Count : shape.Points.Count - 1;
                    for (var i = 0; i < count; i++)
                        draw.AddLine(shape.Points[i], shape.Points[(i + 1) % shape.Points.Count], c, shape.StrokeWidth);
                }
            }
        }
    }

    private static void DrawControllerButtonGlyphs(ImDrawListPtr draw, ControllerStyle style, Vector2 origin, Vector2 size, float scale)
    {
        var k = size.X / ControllerDiagramLayout.SvgWidth;
        Vector2 Pt(float x, float y) => origin + new Vector2(x * k, y * k);
        var font = ImGui.GetFont();
        var smallFont = MathF.Max(9f * scale, 11.5f * k);

        void CenteredText(float x, float y, string text, uint col, float fSize)
        {
            var sz = ImGui.CalcTextSize(text) * (fSize / MathF.Max(1f, ImGui.GetFontSize()));
            draw.AddText(font, fSize, Pt(x, y) - sz * 0.5f, col, text);
        }

        if (style == ControllerStyle.PlayStation)
        {
            // Shoulders & sticks (ABGR neutral cool-grey)
            CenteredText(122f, 33f, "L2", 0xFFDCC4B8u, smallFont);
            CenteredText(318f, 33f, "R2", 0xFFDCC4B8u, smallFont);
            CenteredText(120f, 64f, "L1", 0xFFECD9D0u, smallFont);
            CenteredText(320f, 64f, "R1", 0xFFECD9D0u, smallFont);
            CenteredText(166f, 198f, "L3", 0xFFC6AEA2u, smallFont * 0.92f);
            CenteredText(274f, 198f, "R3", 0xFFC6AEA2u, smallFont * 0.92f);

            // PlayStation geometric symbols (Triangle, Circle, Cross, Square) drawn cleanly with vector strokes!
            var r = 5.4f * k;
            var sw = MathF.Max(1.3f, 1.8f * k);
            // Triangle (North)
            var tri = Pt(320f, 118f);
            draw.AddTriangle(tri + new Vector2(0, -r), tri + new Vector2(r * 0.95f, r * 0.78f), tri + new Vector2(-r * 0.95f, r * 0.78f), 0xFFA7C95Cu, sw);
            // Circle (East)
            draw.AddCircle(Pt(344f, 142f), r * 0.92f, 0xFF867AE8u, 20, sw);
            // Cross (South)
            var crs = Pt(320f, 166f);
            var cr = r * 0.82f;
            draw.AddLine(crs + new Vector2(-cr, -cr), crs + new Vector2(cr, cr), 0xFFEBAA78u, sw);
            draw.AddLine(crs + new Vector2(cr, -cr), crs + new Vector2(-cr, cr), 0xFFEBAA78u, sw);
            // Square (West)
            var sq = Pt(296f, 142f);
            var sr = r * 0.8f;
            draw.AddRect(sq - new Vector2(sr), sq + new Vector2(sr), 0xFFE692C8u, 0f, ImDrawFlags.None, sw);
        }
        else
        {
            CenteredText(122f, 33f, "LT", 0xFFDCC4B8u, smallFont);
            CenteredText(318f, 33f, "RT", 0xFFDCC4B8u, smallFont);
            CenteredText(120f, 64f, "LB", 0xFFECD9D0u, smallFont);
            CenteredText(320f, 64f, "RB", 0xFFECD9D0u, smallFont);
            CenteredText(124f, 138f, "LS", 0xFFC6AEA2u, smallFont * 0.92f);
            CenteredText(274f, 196f, "RS", 0xFFC6AEA2u, smallFont * 0.92f);

            var faceFont = MathF.Max(10f * scale, 12.5f * k);
            CenteredText(318f, 114f, "Y", 0xFF58C1E5u, faceFont);
            CenteredText(342f, 138f, "B", 0xFF6D6DE3u, faceFont);
            CenteredText(318f, 162f, "A", 0xFF7FC465u, faceFont);
            CenteredText(294f, 138f, "X", 0xFFEBA46Cu, faceFont);
        }
    }

    private float MeasureSegmentedWidth(string[] labels, float scale)
    {
        float pad = 3f * scale, itemPadX = 11f * scale, total = pad * 2f;
        foreach (var l in labels) total += ImGui.CalcTextSize(l).X + itemPadX * 2f;
        return total;
    }

    private bool DrawSegmentedControl(string id, string[] labels, ref int selected, float scale, Vector4 accent)
    {
        var changed = false;
        var draw = ImGui.GetWindowDrawList();
        float pad = 3f * scale, itemPadX = 11f * scale, h = MathF.Max(26f * scale, ImGui.GetTextLineHeight() + 10f * scale), rounding = 6f * scale;
        var totalW = MeasureSegmentedWidth(labels, scale);
        var min = ImGui.GetCursorScreenPos();
        var max = new Vector2(min.X + totalW, min.Y + h);

        draw.AddRectFilled(min, max, ImGui.GetColorU32(ImGuiCol.FrameBg), rounding);
        draw.AddRect(min, max, ImGui.GetColorU32(ImGuiCol.Separator), rounding);

        using var scope = ImRaii.PushId(id);
        var x = min.X + pad;
        for (var i = 0; i < labels.Length; i++)
        {
            var textSz = ImGui.CalcTextSize(labels[i]);
            var w = textSz.X + itemPadX * 2f;
            var itemMin = new Vector2(x, min.Y + pad);
            var itemMax = new Vector2(x + w, max.Y - pad);

            ImGui.SetCursorScreenPos(itemMin);
            if (ImGui.InvisibleButton($"##seg-{i}", itemMax - itemMin) && selected != i) { selected = i; changed = true; }
            var hovered = ImGui.IsItemHovered();
            var active = selected == i;
            var t = Ease(HashId(id, labels[i]), active ? 1f : hovered ? 0.35f : 0f);

            if (t > 0.01f)
            {
                var pillCol = ImGui.ColorConvertFloat4ToU32(accent with { W = active ? 0.24f * t : 0.14f * t });
                var borderCol = ImGui.ColorConvertFloat4ToU32(accent with { W = active ? 0.72f * t : 0.32f * t });
                draw.AddRectFilled(itemMin, itemMax, pillCol, rounding - 1.5f * scale);
                draw.AddRect(itemMin, itemMax, borderCol, rounding - 1.5f * scale);
            }

            var textCol = active ? ImGui.GetColorU32(ImGuiCol.Text) : hovered ? ImGui.ColorConvertFloat4ToU32(new Vector4(0.86f, 0.88f, 0.92f, 1f)) : ImGui.ColorConvertFloat4ToU32(ConfigStyle.Muted);
            draw.AddText(new Vector2(itemMin.X + itemPadX, itemMin.Y + ((itemMax.Y - itemMin.Y) - textSz.Y) * 0.5f), textCol, labels[i]);
            x += w;
        }

        ImGui.SetCursorScreenPos(min);
        ImGui.Dummy(new Vector2(totalW, h));
        return changed;
    }

    private static string FormatShortCombo(GamepadButtons mask, bool ps)
    {
        if (mask == GamepadButtons.None) return "None";
        return string.Join(" + ", AllSingleButtons.Where(b => (mask & b) == b).Select(b => b switch
        {
            GamepadButtons.South => ps ? "Cross" : "A",
            GamepadButtons.East => ps ? "Circle" : "B",
            GamepadButtons.West => ps ? "Square" : "X",
            GamepadButtons.North => ps ? "Triangle" : "Y",
            GamepadButtons.L1 => ps ? "L1" : "LB",
            GamepadButtons.R1 => ps ? "R1" : "RB",
            GamepadButtons.L2 => ps ? "L2" : "LT",
            GamepadButtons.R2 => ps ? "R2" : "RT",
            GamepadButtons.L3 => ps ? "L3" : "LS",
            GamepadButtons.R3 => ps ? "R3" : "RS",
            GamepadButtons.Select => ps ? "Create" : "View",
            GamepadButtons.Start => ps ? "Options" : "Menu",
            GamepadButtons.DpadDown => "D-Down",
            _ => b.ToString(),
        }));
    }

    // Pandora-inspired frame-rate-independent exponential easing & change flash.
    private float Ease(uint key, float target, float rate = 18f)
    {
        if (!animState.TryGetValue(key, out var val)) { animState[key] = target; return target; }
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0.001f, 0.1f);
        val += (target - val) * (1f - MathF.Exp(-rate * dt));
        if (MathF.Abs(target - val) < 0.005f) val = target;
        animState[key] = val;
        return val;
    }

    private void Flash(string actionId) => changeFlashes[actionId] = ImGui.GetTime();

    private float FlashIntensity(string actionId)
    {
        if (!changeFlashes.TryGetValue(actionId, out var t0)) return 0f;
        var elapsed = (float)(ImGui.GetTime() - t0);
        if (elapsed >= 0.55f) { changeFlashes.Remove(actionId); return 0f; }
        return 1f - elapsed / 0.55f;
    }

    private void SetStatus(string msg) { statusBanner = msg; statusBannerUntil = ImGui.GetTime() + 3.5; }

    private static uint HashId(string a, string b)
    {
        unchecked
        {
            var h = 2166136261u;
            foreach (var c in a) h = (h ^ c) * 16777619u;
            h = (h ^ 31u) * 16777619u;
            foreach (var c in b) h = (h ^ c) * 16777619u;
            return h;
        }
    }

    private static uint WithAlpha(uint abgr, float alpha) =>
        (abgr & 0x00FFFFFFu) | ((uint)Math.Clamp(MathF.Round(alpha * 255f), 0f, 255f) << 24);

    private static uint LerpColor(uint a, uint b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        static byte LerpByte(uint x, uint y, int shift, float f) =>
            (byte)Math.Clamp(MathF.Round(((x >> shift) & 0xFFu) + (((int)((y >> shift) & 0xFFu) - (int)((x >> shift) & 0xFFu)) * f)), 0f, 255f);
        return (uint)LerpByte(a, b, 0, t)
            | ((uint)LerpByte(a, b, 8, t) << 8)
            | ((uint)LerpByte(a, b, 16, t) << 16)
            | ((uint)LerpByte(a, b, 24, t) << 24);
    }
}
