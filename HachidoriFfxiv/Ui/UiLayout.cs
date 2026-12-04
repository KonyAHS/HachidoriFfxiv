using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;

namespace HachidoriFfxiv.Ui;

/// <summary>Responsive ImGui layout helpers tracking Dalamud's rendered font size and container bounds.</summary>
internal static class UiLayout
{
    private const float BaseDalamudFontPx = 17f;
    private static readonly Stack<float> ContentRightEdgeStack = new(4);

    public static float TextScale
    {
        get
        {
            var global = MathF.Max(0.5f, ImGuiHelpers.GlobalScale);
            var font = ImGui.GetFontSize();
            return font > 1f ? MathF.Max(global, font / BaseDalamudFontPx) : global;
        }
    }

    public static void PushContentRightEdge(float screenX) => ContentRightEdgeStack.Push(screenX);
    public static void PopContentRightEdge() { if (ContentRightEdgeStack.Count > 0) ContentRightEdgeStack.Pop(); }
    public static float CurrentContentRightScreenX =>
        ContentRightEdgeStack.Count > 0 ? ContentRightEdgeStack.Peek() : ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X;

    public static ReadOnlySpan<char> VisibleLabel(string label)
    {
        if (string.IsNullOrEmpty(label)) return ReadOnlySpan<char>.Empty;
        var idx = label.IndexOf("##", StringComparison.Ordinal);
        return idx >= 0 ? label.AsSpan(0, idx) : label.AsSpan();
    }

    public static float CalcLabelWidth(string label) => VisibleLabel(label) is { IsEmpty: false } v ? ImGui.CalcTextSize(v).X : 0f;
    public static float ButtonWidth(string label, float extraPad = 0f) => CalcLabelWidth(label) + ImGui.GetStyle().FramePadding.X * 2f + extraPad;
    public static float SmallButtonWidth(string label, float extraPad = 0f) => ButtonWidth(label, extraPad);
    public static float CheckboxWidth(string label) => ImGui.GetFrameHeight() + (CalcLabelWidth(label) is > 0f and var w ? ImGui.GetStyle().ItemInnerSpacing.X + w : 0f);
    public static float RadioButtonWidth(string label) => CheckboxWidth(label);

    public static float LabeledControlWidth(string label, float preferredBasePx, float minBasePx = 110f, bool hasHelpMarker = false)
    {
        var (scale, style) = (ImGuiHelpers.GlobalScale, ImGui.GetStyle());
        var avail = MathF.Max(60f * scale, CurrentContentRightScreenX - ImGui.GetCursorScreenPos().X);
        var labelW = CalcLabelWidth(label);
        var rightReserve = (labelW > 0f ? style.ItemInnerSpacing.X + labelW : 0f) + (hasHelpMarker ? style.ItemSpacing.X + ImGui.CalcTextSize("(?)").X : 0f);
        float preferred = preferredBasePx * TextScale, minW = MathF.Min(minBasePx * scale, avail * 0.45f), maxFit = avail - rightReserve - 4f * scale;
        return maxFit < minW ? MathF.Max(minW, MathF.Min(preferred, avail * 0.55f)) : Math.Clamp(preferred, minW, maxFit);
    }

    public static float ColumnWidth(float minBasePx, float extraPadBasePx = 16f, params string[] samples)
    {
        float width = minBasePx * TextScale, pad = extraPadBasePx * ImGuiHelpers.GlobalScale;
        foreach (var s in samples) if (!string.IsNullOrEmpty(s)) width = MathF.Max(width, ImGui.CalcTextSize(s).X + pad);
        return width;
    }

    public static bool FlowSameLine(float nextItemWidth, float spacing = -1f)
    {
        var gap = spacing >= 0f ? spacing : ImGui.GetStyle().ItemSpacing.X;
        if (ImGui.GetItemRectMax().X + gap + nextItemWidth <= CurrentContentRightScreenX + 0.5f) { ImGui.SameLine(0f, gap); return true; }
        return false;
    }

    public static bool FlowText(string text, float spacing = -1f) => FlowSameLine(ImGui.CalcTextSize(text).X, spacing);
    public static void FlowLabel(string text, Vector4? color = null, float gap = -1f)
    {
        FlowSameLine(ImGui.CalcTextSize(text).X, gap);
        if (color is { } c) ImGui.TextColored(c, text); else ImGui.TextUnformatted(text);
    }

    public static void WrapText(string text, Vector4? color = null)
    {
        ImGui.PushTextWrapPos(0f);
        if (color is { } c) ImGui.TextColored(c, text); else ImGui.TextDisabled(text);
        ImGui.PopTextWrapPos();
    }

    public static void Tooltip(string text) { if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(text); }

    public static int FitColumns(float availWidth, int maxCols, float minColBasePx, float gapPx)
    {
        var minCol = minColBasePx * TextScale;
        for (var cols = maxCols; cols >= 2; cols--)
            if ((availWidth - gapPx * (cols - 1)) / cols >= minCol) return cols;
        return 1;
    }

    public static string TruncateToWidth(string text, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0f || ImGui.CalcTextSize(text).X <= maxWidth || text.Length <= 2) return text;
        var ellipsisW = ImGui.CalcTextSize("…").X;
        if (ellipsisW >= maxWidth) return "…";
        int lo = 1, hi = text.Length - 1, best = 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (ImGui.CalcTextSize(text.AsSpan(0, mid)).X + ellipsisW <= maxWidth) { best = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return text[..best] + "…";
    }
}

/// <summary>Auto-expiring UI notice message with optional error styling.</summary>
internal struct ExpiringNotice
{
    public string? Text;
    public bool IsError;
    public DateTime Until;

    public void Set(string message, double seconds = 4.0, bool isError = false) =>
        (Text, IsError, Until) = (message, isError, DateTime.UtcNow.AddSeconds(seconds));
    public void Clear() => Text = null;
    public bool TryGet(out string text)
    {
        if (Text is not null && DateTime.UtcNow < Until) { text = Text; return true; }
        Text = null; text = string.Empty; return false;
    }
}

/// <summary>Unified design tokens, collapsible cards, grids, preset tiles, and buttons shared across Config and Stats windows.</summary>
internal static class ConfigStyle
{
    public static readonly Vector4 Primary = new(0.47f, 0.66f, 0.92f, 1f);
    public static readonly Vector4 HeaderHover = new(0.62f, 0.78f, 1.00f, 1f);
    public static readonly Vector4 Secondary = new(0.75f, 0.66f, 0.96f, 1f);
    public static readonly Vector4 Emphasis = new(0.93f, 0.74f, 0.38f, 1f);
    public static readonly Vector4 Good = new(0.45f, 0.78f, 0.55f, 1f);
    public static readonly Vector4 Bad = new(0.92f, 0.50f, 0.50f, 1f);
    public static readonly Vector4 Muted = new(0.68f, 0.70f, 0.76f, 1f);

    private static readonly Dictionary<string, bool> CardOpenState = new(StringComparer.Ordinal);

    /// <summary>Highlights a primary/key setting control inside a card with the unified key-setting color.</summary>
    public static void KeySetting(Action draw)
    {
        using var col = ImRaii.PushColor(ImGuiCol.Text, Secondary);
        draw();
    }

    public static void StatusPill(string text, Vector4 accent) =>
        ImGui.Dummy(DrawPill(ImGui.GetWindowDrawList(), ImGui.GetCursorScreenPos(), text, accent, ImGuiHelpers.GlobalScale));

    private static Vector2 DrawPill(ImDrawListPtr draw, Vector2 pos, string text, Vector4 accent, float scale, float borderAlpha = 0.50f)
    {
        float padX = 7f * scale, padY = 2f * scale;
        var size = ImGui.CalcTextSize(text) + new Vector2(padX * 2, padY * 2);
        draw.AddRectFilled(pos, pos + size, ImGui.ColorConvertFloat4ToU32(accent with { W = 0.16f }), 4f * scale);
        draw.AddRect(pos, pos + size, ImGui.ColorConvertFloat4ToU32(accent with { W = borderAlpha }), 4f * scale);
        draw.AddText(pos + new Vector2(padX, padY), ImGui.ColorConvertFloat4ToU32(accent), text);
        return size;
    }

    public static void Card(string id, string title, Action body, Vector4? accent = null, string? badge = null, Vector4? badgeColor = null, string? subtitle = null, bool defaultOpen = true)
    {
        using var scope = Card(id, title, accent, badge, badgeColor, subtitle, defaultOpen);
        if (scope.IsOpen) body();
    }

    public static CardScope Card(string id, string title, Vector4? accent = null, string? badge = null, Vector4? badgeColor = null, string? subtitle = null, bool defaultOpen = true)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var headerAccent = accent ?? Primary;
        if (!CardOpenState.TryGetValue(id, out var isOpen)) CardOpenState[id] = isOpen = defaultOpen;

        ImGui.Spacing();
        var startPos = ImGui.GetCursorScreenPos();
        float availW = Math.Max(140f * scale, ImGui.GetContentRegionAvail().X), headerH = Math.Max(28f * scale, ImGui.GetTextLineHeight() + 12f * scale);
        var draw = ImGui.GetWindowDrawList();
        draw.ChannelsSplit(2); draw.ChannelsSetCurrent(1);
        ImGui.BeginGroup(); ImGui.PushID(id); ImGui.SetCursorScreenPos(startPos);
        if (ImGui.InvisibleButton("##card-hdr", new Vector2(availW, headerH))) CardOpenState[id] = isOpen = !isOpen;
        var hovered = ImGui.IsItemHovered();

        float lineH = ImGui.GetTextLineHeight(), r = MathF.Max(4f * scale, lineH * 0.22f);
        var c = startPos + new Vector2(10f * scale + r, headerH * 0.5f);
        var chevCol = ImGui.ColorConvertFloat4ToU32(hovered ? HeaderHover : headerAccent);
        if (isOpen) draw.AddTriangleFilled(c + new Vector2(-r, -r * 0.6f), c + new Vector2(r, -r * 0.6f), c + new Vector2(0, r * 0.85f), chevCol);
        else draw.AddTriangleFilled(c + new Vector2(-r * 0.6f, -r), c + new Vector2(r * 0.85f, 0), c + new Vector2(-r * 0.6f, r), chevCol);

        var badgeReserve = 12f * scale;
        if (!string.IsNullOrEmpty(badge))
        {
            var pillSize = ImGui.CalcTextSize(badge) + new Vector2(14f * scale, 4f * scale);
            DrawPill(draw, new Vector2(startPos.X + availW - 10f * scale - pillSize.X, startPos.Y + (headerH - pillSize.Y) * 0.5f), badge, badgeColor ?? headerAccent, scale, 0.45f);
            badgeReserve = pillSize.X + 20f * scale;
        }

        var titleX = 18f * scale + r * 2f;
        draw.AddText(startPos + new Vector2(titleX, (headerH - lineH) * 0.5f), ImGui.ColorConvertFloat4ToU32(hovered ? HeaderHover : headerAccent),
            UiLayout.TruncateToWidth(title, MathF.Max(40f * scale, availW - titleX - badgeReserve)));

        if (isOpen)
        {
            var ruleY = startPos.Y + headerH;
            draw.AddLine(new Vector2(startPos.X + 10f * scale, ruleY), new Vector2(startPos.X + availW - 10f * scale, ruleY), ImGui.GetColorU32(ImGuiCol.Separator));
            var padX = 12f * scale;
            ImGui.SetCursorScreenPos(new Vector2(startPos.X + padX, ruleY + 8f * scale));
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + MathF.Max(60f * scale, availW - padX * 2f));
            UiLayout.PushContentRightEdge(startPos.X + availW - padX);
            if (!string.IsNullOrEmpty(subtitle))
            {
                ImGui.TextColored(Muted, subtitle);
                ImGui.Dummy(new Vector2(0, 3f * scale));
                ImGui.SetCursorScreenPos(new Vector2(startPos.X + padX, ImGui.GetCursorScreenPos().Y));
            }
            ImGui.BeginGroup();
        }
        return new CardScope(draw, startPos, availW, headerH, headerAccent, hovered, isOpen, scale);
    }

    public readonly struct CardScope(ImDrawListPtr draw, Vector2 startPos, float width, float headerH, Vector4 accent, bool hovered, bool isOpen, float scale) : IDisposable
    {
        public bool IsOpen => isOpen;
        public void Dispose()
        {
            if (isOpen) { ImGui.EndGroup(); UiLayout.PopContentRightEdge(); ImGui.PopTextWrapPos(); ImGui.Dummy(new Vector2(0, 8f * scale)); }
            ImGui.PopID(); ImGui.EndGroup();
            var endY = isOpen ? Math.Max(startPos.Y + headerH + 12f * scale, ImGui.GetItemRectMax().Y + 2f * scale) : startPos.Y + headerH;
            var maxPos = new Vector2(startPos.X + width, endY);
            var rounding = 5f * scale;
            draw.ChannelsSetCurrent(0);
            draw.AddRectFilled(startPos, maxPos, ImGui.GetColorU32(ImGuiCol.FrameBg), rounding);
            if (hovered) draw.AddRectFilled(startPos, new Vector2(maxPos.X, startPos.Y + headerH), ImGui.ColorConvertFloat4ToU32(accent with { W = 0.08f }), rounding, isOpen ? ImDrawFlags.RoundCornersTop : ImDrawFlags.RoundCornersAll);
            draw.AddRect(startPos, maxPos, isOpen ? ImGui.GetColorU32(ImGuiCol.Separator) : ImGui.ColorConvertFloat4ToU32(accent with { W = 0.25f }), rounding);
            draw.ChannelsMerge();
            ImGui.SetCursorScreenPos(new Vector2(startPos.X, endY + 2f * scale));
            ImGui.Dummy(Vector2.Zero);
        }
    }

    public static void Grid(string id, float minColBasePx, params Action[] columns)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var cols = UiLayout.FitColumns(UiLayout.CurrentContentRightScreenX - ImGui.GetCursorScreenPos().X, columns.Length, minColBasePx, 8f * scale);
        using var tbl = ImRaii.Table(id, cols, ImGuiTableFlags.SizingStretchSame);
        if (!tbl.Success) return;
        for (var i = 0; i < columns.Length; i++)
        {
            if (i == 0 || cols > 1) ImGui.TableNextColumn();
            columns[i]();
        }
    }

    public static void PresetTileRow(float minColBasePx, params (string Id, string Title, string Subtitle, bool Selected, Action OnClick)[] tiles)
    {
        var scale = ImGuiHelpers.GlobalScale;
        float avail = MathF.Max(140f * scale, UiLayout.CurrentContentRightScreenX - ImGui.GetCursorScreenPos().X), gap = 8f * scale;
        var cols = UiLayout.FitColumns(avail, tiles.Length, minColBasePx, gap);
        var tileW = (avail - gap * (cols - 1)) / cols;
        var rowH = cols > 1 ? tiles.Max(t => MeasureTileHeight(tileW, t.Title, t.Subtitle)) : 0f;
        for (var i = 0; i < tiles.Length; i++)
        {
            if (i > 0 && i % cols != 0) ImGui.SameLine(0, gap);
            if (PresetTile(tiles[i].Id, tiles[i].Title, tiles[i].Subtitle, tiles[i].Selected, tileW, rowH)) tiles[i].OnClick();
        }
    }

    private static float MeasureTileHeight(float tileW, string title, string subtitle)
    {
        var scale = ImGuiHelpers.GlobalScale;
        float padX = 10f * scale, padY = 9f * scale, innerW = Math.Max(40f * scale, tileW - padX * 2f);
        return Math.Max(68f * scale, padY * 2 + ImGui.CalcTextSize(title, false, innerW).Y + 5f * scale + ImGui.CalcTextSize(subtitle, false, innerW).Y);
    }

    public static bool PresetTile(string id, string title, string subtitle, bool selected, float width, float minHeight = 0f)
    {
        var scale = ImGuiHelpers.GlobalScale;
        float padX = 10f * scale, padY = 9f * scale, innerW = Math.Max(40f * scale, width - padX * 2f);
        var titleH = ImGui.CalcTextSize(title, false, innerW).Y;
        var height = Math.Max(minHeight > 0 ? minHeight : 72f * scale, padY * 2 + titleH + 5f * scale + ImGui.CalcTextSize(subtitle, false, innerW).Y);
        var pos = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton(id, new Vector2(width, height));
        var hovered = ImGui.IsItemHovered();
        var (draw, max) = (ImGui.GetWindowDrawList(), pos + new Vector2(width, height));
        draw.AddRectFilled(pos, max, ImGui.ColorConvertFloat4ToU32(selected ? Secondary with { W = 0.18f } : hovered ? Secondary with { W = 0.10f } : new Vector4(0.11f, 0.115f, 0.13f, 0.55f)), 5f * scale);
        draw.AddRect(pos, max, ImGui.ColorConvertFloat4ToU32(selected ? Secondary with { W = 0.85f } : hovered ? Secondary with { W = 0.50f } : new Vector4(0.34f, 0.35f, 0.39f, 0.45f)), 5f * scale, ImDrawFlags.None, selected ? 1.6f : 1f);
        var (font, fontSize) = (ImGui.GetFont(), ImGui.GetFontSize());
        draw.PushClipRect(pos + new Vector2(2f), max - new Vector2(2f), true);
        draw.AddText(font, fontSize, pos + new Vector2(padX, padY), ImGui.ColorConvertFloat4ToU32(selected ? Secondary : new Vector4(0.95f, 0.96f, 0.98f, 1f)), title, innerW);
        draw.AddText(font, fontSize, pos + new Vector2(padX, padY + titleH + 5f * scale), ImGui.ColorConvertFloat4ToU32(Muted), subtitle, innerW);
        draw.PopClipRect();
        return clicked;
    }

    public static void SubHeading(string text, Vector4? color = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.Dummy(new Vector2(0, 4f * scale));
        float startX = ImGui.GetCursorScreenPos().X, maxRight = UiLayout.CurrentContentRightScreenX - 4f * scale;
        ImGui.TextColored(color ?? Secondary, text);
        if (ImGui.CalcTextSize(text).X + 16f * scale < MathF.Max(40f * scale, maxRight - startX))
        {
            ImGui.SameLine();
            var pos = ImGui.GetCursorScreenPos();
            var y = pos.Y + ImGui.GetTextLineHeight() * 0.5f;
            if (maxRight > pos.X) ImGui.GetWindowDrawList().AddLine(new Vector2(pos.X, y), new Vector2(maxRight, y), ImGui.GetColorU32(ImGuiCol.Separator));
            ImGui.NewLine();
        }
    }

    public static bool AccentButton(string label, Vector4? accent = null, Vector2 size = default)
    {
        var c = accent ?? Secondary;
        using var c1 = ImRaii.PushColor(ImGuiCol.Button, c with { W = 0.24f });
        using var c2 = ImRaii.PushColor(ImGuiCol.ButtonHovered, c with { W = 0.38f });
        using var c3 = ImRaii.PushColor(ImGuiCol.ButtonActive, c with { W = 0.50f });
        using var c4 = ImRaii.PushColor(ImGuiCol.Border, c with { W = 0.55f });
        using var bw = ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 1f);
        return ImGui.Button(label, size);
    }

    public static bool ConfirmButton(string idleLabel, string confirmLabel, ref bool armed, Vector4 confirmColor, Vector4 idleColor, bool small = true, string? tooltip = null)
    {
        var label = armed ? confirmLabel : idleLabel;
        using var col = ImRaii.PushColor(ImGuiCol.Button, armed ? confirmColor : idleColor);
        var clicked = small ? ImGui.SmallButton(label) : ImGui.Button(label);
        if (clicked) { if (armed) { armed = false; return true; } armed = true; }
        else if (armed && !ImGui.IsItemHovered()) armed = false;
        if (tooltip is not null && !armed && ImGui.IsItemHovered()) ImGui.SetTooltip(tooltip);
        return false;
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GB",
    };

    public static string FormatAgo(DateTimeOffset? time) => time is not { } t ? "never" : (DateTimeOffset.UtcNow - t) switch
    {
        { TotalMinutes: < 1 } => "just now",
        { TotalHours: < 1 } a => $"{(int)a.TotalMinutes} min ago",
        { TotalDays: < 1 } a => $"{(int)a.TotalHours} h ago",
        _ => t.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
    };
}
