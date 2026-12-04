using Dalamud.Bindings.ImGui;
using HachidoriFfxiv.Rendering;
using HachidoriFfxiv.Rendering.Css;

namespace HachidoriFfxiv.Ui;

/// <summary>Paints CssBoxes with an ImGui draw list and builds themed chips.</summary>
internal static class ThemePainter
{
    private static uint U(Vector4 c) => CssColor.ToAbgr(c);

    public static void Paint(ImDrawListPtr draw, Vector2 min, Vector2 max, CssBox box, float scale, bool fill = true, bool border = true, ImDrawListPtr? shadowDraw = null)
    {
        var radius = MathF.Min(box.Radius * scale, MathF.Min(max.X - min.X, max.Y - min.Y) * 0.5f);
        var shadows = box.Shadows;
        for (var s = 0; s < shadows.Count; s++)
        {
            var shadow = shadows[s];
            if (shadow.Inset) continue;
            var offset = new Vector2(shadow.OffsetX, shadow.OffsetY) * scale;
            float spread = shadow.Spread * scale, blur = shadow.Blur * scale;
            if (blur <= 0.5f)
            {
                if (spread > 0) draw.AddRect(min + offset - new Vector2(spread * 0.5f), max + offset + new Vector2(spread * 0.5f), U(shadow.Color), radius + spread * 0.5f, ImDrawFlags.None, spread);
                continue;
            }
            var target = shadowDraw ?? draw;
            const int steps = 16;
            var layerAlpha = shadow.Color.W / steps;
            var col = U(shadow.Color with { W = layerAlpha });
            for (var i = 0; i < steps; i++)
            {
                var grow = spread - blur * 0.5f + blur * (i + 1) / steps;
                target.AddRectFilled(min + offset - new Vector2(grow), max + offset + new Vector2(grow), col, MathF.Max(0, radius + grow));
            }
        }
        if (fill && box.Background is { W: > 0 } bg) draw.AddRectFilled(min, max, U(bg), radius);
        if (box.GradientTop is { } top && box.GradientBottom is { } bottom) VerticalGradient(draw, min, max, radius, top, bottom);
        if (shadows.Count > 0) DrawInsetRings(draw, min, max, radius, scale, shadows);
        if (border && box.BorderWidth > 0 && box.BorderColor is { W: > 0 } bc)
        {
            var w = MathF.Max(1f, box.BorderWidth * scale);
            draw.AddRect(min + new Vector2(w * 0.5f), max - new Vector2(w * 0.5f), U(bc), MathF.Max(0, radius - w * 0.5f), ImDrawFlags.None, w);
        }
    }

    private static void DrawInsetRings(ImDrawListPtr draw, Vector2 min, Vector2 max, float radius, float scale, List<CssShadow> shadows)
    {
        Span<int> indices = shadows.Count <= 16 ? stackalloc int[shadows.Count] : new int[shadows.Count];
        var count = 0;
        for (var i = 0; i < shadows.Count; i++)
            if (shadows[i].Inset && shadows[i].Blur <= 0.5f && shadows[i].Spread > 0) indices[count++] = i;
        if (count == 0) return;
        for (var i = 1; i < count; i++)
        {
            var key = indices[i];
            var spread = shadows[key].Spread;
            var j = i - 1;
            while (j >= 0 && shadows[indices[j]].Spread < spread) { indices[j + 1] = indices[j]; j--; }
            indices[j + 1] = key;
        }
        for (var i = 0; i < count; i++)
        {
            var ring = shadows[indices[i]];
            var w = ring.Spread * scale;
            draw.AddRect(min + new Vector2(w * 0.5f), max - new Vector2(w * 0.5f), U(ring.Color), MathF.Max(0, radius - w * 0.5f), ImDrawFlags.None, w);
        }
    }

    private static void VerticalGradient(ImDrawListPtr draw, Vector2 min, Vector2 max, float radius, Vector4 top, Vector4 bottom)
    {
        var height = max.Y - min.Y;
        var strips = Math.Clamp((int)(height / 3), 8, 96);
        for (var i = 0; i < strips; i++)
        {
            float y0 = min.Y + height * i / strips, y1 = min.Y + height * (i + 1) / strips, mid = (y0 + y1) * 0.5f;
            var dy = radius <= 0 ? 0f : mid < min.Y + radius ? min.Y + radius - mid : mid > max.Y - radius ? mid - (max.Y - radius) : 0f;
            var inset = dy > 0 ? radius - MathF.Sqrt(MathF.Max(0, radius * radius - dy * dy)) : 0f;
            var color = Vector4.Lerp(top, bottom, (mid - min.Y) / height);
            if (color.W > 0.003f) draw.AddRectFilled(new Vector2(min.X + inset, y0), new Vector2(max.X - inset, y1), U(color));
        }
    }

    public static void DecorateWindow(PopupTheme theme, Vector2 min, Vector2 max)
    {
        if (theme.IsPlugin) return;
        var draw = ImGui.GetWindowDrawList();
        var scale = theme.Scale;
        var margin = new Vector2(64 * scale);
        draw.PushClipRect(min - margin, max + margin, false);
        Paint(draw, min, max, theme.Popup, scale, fill: false, border: false, shadowDraw: ImGui.GetBackgroundDrawList());
        if (theme.Frame is { } frame) { var inset = new Vector2(frame.Inset * scale); Paint(draw, min + inset, max - inset, frame, scale); }
        if (theme.Crest) Crest(draw, new Vector2((min.X + max.X) * 0.5f, min.Y), scale, theme);
        draw.PopClipRect();
    }

    private static void Crest(ImDrawListPtr draw, Vector2 top, float scale, PopupTheme theme)
    {
        var s = scale * 0.8f;
        uint gold = U(theme.CrestGold), goldDark = U(CssColor.Mix(theme.CrestGold, 0.55f, new Vector4(0, 0, 0, 1), 0.45f)), light = U(CssColor.Mix(theme.CrestGold, 0.4f, Vector4.One, 0.6f));
        var center = top + new Vector2(0, 6 * s);
        Span<Vector2> pts = stackalloc Vector2[6];
        for (var side = -1; side <= 1; side += 2)
        {
            pts[0] = center + new Vector2(side * 9, -6) * s; pts[1] = center + new Vector2(side * 30, -11) * s; pts[2] = center + new Vector2(side * 58, -9) * s;
            pts[3] = center + new Vector2(side * 34, -4) * s; pts[4] = center + new Vector2(side * 22, 2) * s; pts[5] = center + new Vector2(side * 10, 3) * s;
            for (var i = 1; i < pts.Length - 1; i++) draw.AddTriangleFilled(pts[0], pts[i], pts[i + 1], gold);
            for (var i = 0; i < pts.Length; i++) draw.AddLine(pts[i], pts[(i + 1) % pts.Length], goldDark, 1f);
            draw.AddLine(center + new Vector2(side * 12, -7) * s, center + new Vector2(side * 50, -9.5f) * s, light, 1f);
        }
        Span<Vector2> m = [center + new Vector2(0, -15) * s, center + new Vector2(11, -1) * s, center + new Vector2(0, 21) * s, center + new Vector2(-11, -1) * s];
        draw.AddQuadFilled(m[0], m[1], m[2], m[3], gold);
        draw.AddQuad(m[0], m[1], m[2], m[3], goldDark, 1f);
        var gem = theme.CrestGem;
        var gemDark = CssColor.Mix(gem, 0.5f, new Vector4(0.04f, 0.16f, 0.4f, 1), 0.5f);
        Span<Vector2> g = [center + new Vector2(0, -12) * s, center + new Vector2(8.5f, -1) * s, center + new Vector2(0, 17) * s, center + new Vector2(-8.5f, -1) * s];
        var mid = center + new Vector2(0, -1) * s;
        draw.AddQuadFilled(g[0], g[1], g[2], g[3], U(gem));
        draw.AddTriangleFilled(g[0], g[1], mid, U(Vector4.Lerp(gem, Vector4.One, 0.55f)));
        draw.AddTriangleFilled(g[2], g[1], mid, U(gemDark));
        draw.AddTriangleFilled(g[0], g[3], g[2], U(gemDark with { W = 0.35f }));
        draw.AddLine(g[3], g[1], U(new Vector4(0.84f, 0.95f, 1, 0.8f)), 0.8f);
        draw.AddTriangleFilled(center + new Vector2(-1.5f, -9) * s, center + new Vector2(-6, -1.5f) * s, center + new Vector2(-2.5f, -1.5f) * s, 0xEEFFFFFF);
    }

    public static RichRun Chip(string text, CssBox box, PopupTheme theme) => new()
    {
        Text = text, Chip = true,
        Background = box.Background is { W: > 0 } bg ? CssColor.ToAbgr(bg) : 0,
        ChipBorder = box.BorderWidth > 0 && box.BorderColor is { W: > 0 } border ? CssColor.ToAbgr(border) : 0,
        ChipRadiusEm = theme.IsPlugin ? 0.3f : box.Radius / MathF.Max(8f, box.FontSize ?? 12f),
        Color = box.Color is { } c ? CssColor.ToAbgr(c) : 0xFFFFFFFF, Scale = 0.75f,
    };

    public static (int Vars, int Colors) Push(PopupTheme theme)
    {
        if (theme.IsPlugin)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 8f);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1f);
            ImGui.PushStyleColor(ImGuiCol.Border, theme.Accent);
            return (2, 1);
        }

        var scale = theme.Scale;
        var popup = theme.Popup;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, popup.Radius * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, popup.BorderColor is { W: > 0 } ? popup.BorderWidth * scale : 0);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, WindowPadding(theme));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, theme.ButtonRadius * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.ScrollbarRounding, 6 * scale);

        var bg = popup.Background ?? new Vector4(0, 0, 0, 0.85f);
        var grab = theme.Scrollbar ?? theme.TextMuted with { W = 0.45f };
        ImGui.PushStyleColor(ImGuiCol.WindowBg, bg);
        ImGui.PushStyleColor(ImGuiCol.PopupBg, bg with { W = 1 });
        ImGui.PushStyleColor(ImGuiCol.Border, popup.BorderColor ?? CssColor.Transparent);
        ImGui.PushStyleColor(ImGuiCol.BorderShadow, CssColor.Transparent);
        ImGui.PushStyleColor(ImGuiCol.Text, theme.Text);
        ImGui.PushStyleColor(ImGuiCol.TextDisabled, theme.TextMuted);
        ImGui.PushStyleColor(ImGuiCol.TextSelectedBg, theme.Highlight);
        ImGui.PushStyleColor(ImGuiCol.Separator, theme.Separator ?? theme.TextMuted with { W = 0.4f });
        ImGui.PushStyleColor(ImGuiCol.Button, theme.Button);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, theme.ButtonHovered);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, theme.ButtonHovered with { W = MathF.Min(1, theme.ButtonHovered.W + 0.2f) });
        ImGui.PushStyleColor(ImGuiCol.ScrollbarBg, CssColor.Transparent);
        ImGui.PushStyleColor(ImGuiCol.ScrollbarGrab, grab);
        ImGui.PushStyleColor(ImGuiCol.ScrollbarGrabHovered, grab with { W = MathF.Min(1, grab.W + 0.2f) });
        ImGui.PushStyleColor(ImGuiCol.ScrollbarGrabActive, theme.Accent);
        return (5, 15);
    }

    public static (int Vars, int Colors) PushInner(PopupTheme theme)
    {
        if (theme.IsPlugin || theme.ButtonBorder is not { } border) return (0, 0);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, MathF.Max(1, theme.Scale));
        ImGui.PushStyleColor(ImGuiCol.Border, border);
        return (1, 1);
    }

    public static Vector2 WindowPadding(PopupTheme theme)
    {
        var p = theme.Popup.Padding;
        float x = MathF.Max(p.W, p.Y), y = MathF.Max(p.X, p.Z);
        var min = theme.Frame is { } f ? f.Inset + f.BorderWidth + 6 : 8f;
        if (theme.Crest) y = MathF.Max(y, 14);
        return new Vector2(MathF.Max(x, min), MathF.Max(y, min)) * theme.Scale;
    }
}

/// <summary>Zero-allocation scope restoring ImGui style/color stacks, window, and RichText state even if drawing throws.</summary>
internal ref struct PopupWindowScope
{
    private int outerVars, outerColors, innerVars, innerColors;
    private bool began, restoreLink, restoreContrast;
    private uint prevLink;
    private (uint Background, uint Text) prevContrast;

    public PopupWindowScope(string name, ImGuiWindowFlags flags, bool firstFrame)
    {
        Visible = false;
        try
        {
            var theme = PopupTheme.Current;
            (outerVars, outerColors) = ThemePainter.Push(theme);
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, firstFrame ? 0f : 1f);
            outerVars++;
            Visible = ImGui.Begin(name, flags);
            began = true;
            if (Visible)
            {
                ThemePainter.DecorateWindow(theme, ImGui.GetWindowPos(), ImGui.GetWindowPos() + ImGui.GetWindowSize());
                (innerVars, innerColors) = ThemePainter.PushInner(theme);
                prevLink = RichText.LinkColor;
                RichText.LinkColor = theme.IsPlugin ? RichText.DefaultLinkColor : CssColor.ToAbgr(theme.Link);
                restoreLink = true;
                prevContrast = RichText.Contrast;
                var bg = ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg] with { W = 1 };
                RichText.SetContrast(CssColor.ToAbgr(bg), ImGui.GetColorU32(ImGuiCol.Text) | 0xFF000000);
                restoreContrast = true;
            }
            unsafe { ImGuiP.BringWindowToDisplayFront(ImGuiP.GetCurrentWindow()); }
        }
        catch { Dispose(); throw; }
    }

    public bool Visible { get; }

    public void Dispose()
    {
        if (restoreContrast) { restoreContrast = false; RichText.SetContrast(prevContrast.Background, prevContrast.Text); }
        if (restoreLink) { restoreLink = false; RichText.LinkColor = prevLink; }
        if (innerColors > 0) { var n = innerColors; innerColors = 0; ImGui.PopStyleColor(n); }
        if (innerVars > 0) { var n = innerVars; innerVars = 0; ImGui.PopStyleVar(n); }
        if (began) { began = false; ImGui.End(); }
        if (outerColors > 0) { var n = outerColors; outerColors = 0; ImGui.PopStyleColor(n); }
        if (outerVars > 0) { var n = outerVars; outerVars = 0; ImGui.PopStyleVar(n); }
    }
}
