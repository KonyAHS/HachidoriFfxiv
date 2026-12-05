using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Services;
using HachidoriFfxiv.Capture;
using HachidoriFfxiv.Media;

namespace HachidoriFfxiv.Ui;

/// <summary>Click-through frosted-glass blur and voice-finished indicator over FFXIV's native dialogue boxes.</summary>
public sealed class VoicedDialogueBlurOverlay : IDisposable
{
    private sealed class HoverState { public long LineId; public bool WasRevealed; public DateTime LastHoveredUtc; }

    private const double HoverLeaveGraceMs = 120;
    private static readonly Vector2[] BlurOffsets = BuildBlurKernel();
    private static readonly uint[] BlurTints = BuildBlurTints(BlurOffsets.Length);

    private readonly Configuration config;
    private readonly MediaMiner media;
    private readonly PopupManager popups;
    private readonly List<DialogueBoxTarget> frameTargets = new(4);
    private readonly HashSet<string> blurredAddons = new(StringComparer.Ordinal);
    private readonly HashSet<long> blurredLineIds = new();
    private readonly Dictionary<string, HoverState> hoverStates = new(StringComparer.Ordinal);
    private DialogueBoxTarget[] targets = [];
    private long manualRevealedLineId, activeDialogueLineId;

    public VoicedDialogueBlurOverlay(Configuration config, MediaMiner media, PopupManager popups)
    {
        (this.config, this.media, this.popups) = (config, media, popups);
        DalamudServices.Framework.Update += OnFrameworkUpdate;
    }

    public bool IsAddonBlurred(string addonName) => blurredAddons.Contains(addonName);
    public bool IsLineBlurred(GameLine line) => blurredLineIds.Contains(line.Id);

    public string ToggleFromController()
    {
        if (config.ControllerBlurToggleAction == VoicedBlurToggleAction.RevealCurrentLine && config.BlurVoicedDialogue)
        {
            var id = activeDialogueLineId > 0 ? activeDialogueLineId
                : media.Timeline.CurrentOpenSpan(LineSource.Talk)?.Line.Id ?? media.Timeline.CurrentOpenSpan(LineSource.BattleTalk)?.Line.Id ?? 0;
            if (id <= 0) return "No voiced dialogue to reveal";
            if (manualRevealedLineId == id) { manualRevealedLineId = 0; return "Dialogue blurred"; }
            manualRevealedLineId = id;
            return "Dialogue revealed";
        }
        config.BlurVoicedDialogue = !config.BlurVoicedDialogue;
        manualRevealedLineId = 0;
        config.Save();
        return config.BlurVoicedDialogue ? "Voiced blur: ON" : "Voiced blur: OFF";
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (!config.BlurVoicedDialogue && !config.ShowVoiceFinishedIndicator) { targets = []; return; }
        try
        {
            GameUiInterop.CollectVisibleDialogueBoxes(config.CaptureTalk, config.CaptureBattleTalk && config.BlurVoicedDialogue && config.VoicedBlurIncludeBattleTalk, frameTargets);
            if (!TargetsUnchanged(targets, frameTargets))
                targets = frameTargets.Count == 0 ? [] : frameTargets.ToArray();
        }
        catch { targets = []; }
    }

    private static bool TargetsUnchanged(DialogueBoxTarget[] current, List<DialogueBoxTarget> next)
    {
        if (current.Length != next.Count) return false;
        for (var i = 0; i < current.Length; i++)
            if (current[i] != next[i]) return false;
        return true;
    }

    public void Draw(bool controllerActive, bool freezeFrameActive)
    {
        blurredAddons.Clear();
        blurredLineIds.Clear();
        if ((!config.BlurVoicedDialogue && !config.ShowVoiceFinishedIndicator) || freezeFrameActive) return;

        var snapshot = targets;
        activeDialogueLineId = 0;
        if (snapshot.Length == 0) return;

        var vp = ImGui.GetMainViewport();
        if (vp.Size.X <= 1f || vp.Size.Y <= 1f) return;

        var draw = ImGui.GetBackgroundDrawList();
        var scale = ImGuiHelpers.GlobalScale;
        var mouse = ImGui.GetMousePos();
        var mouseValid = ImGui.IsMousePosValid() && !ImGui.GetIO().AppFocusLost;
        var nowUtc = DateTime.UtcNow;
        var nowTicks = Stopwatch.GetTimestamp();
        var viewportTex = config.BlurVoicedDialogue ? media.Frames.LiveViewportTexture : null;
        var pad = new Vector2(6f * scale, 4f * scale);
        float rounding = 8f * scale, radius = Math.Clamp(config.VoicedBlurStrength, 6f, 32f) * scale, scrim = Math.Clamp(config.VoicedBlurOpacity, 0f, 0.95f);

        foreach (var target in snapshot)
        {
            var span = media.Timeline.CurrentOpenSpan(target.Source);
            if (span is null) continue;
            var voice = media.Timeline.VoiceOf(span);
            Vector2 min = Vector2.Max(vp.Pos, target.Min + vp.Pos - pad), max = Vector2.Min(vp.Pos + vp.Size, target.Max + vp.Pos + pad);
            if (max.X <= min.X + 4f || max.Y <= min.Y + 4f) continue;

            if (VoicedDialogueBlurPolicy.ShouldBlur(config.BlurVoicedDialogue, config.VoicedBlurExceptNonSpoken, config.VoicedBlurRevealAfterVoice,
                config.VoicedBlurIncludeBattleTalk, target.Source is LineSource.Talk or LineSource.BattleTalk, target.Source == LineSource.BattleTalk,
                span.Line.Speaker, voice, nowTicks, Stopwatch.Frequency, config.VoicedBlurExcludedSpeakers))
            {
                if (activeDialogueLineId == 0 || target.Source == LineSource.Talk) activeDialogueLineId = span.Line.Id;
                if (manualRevealedLineId > 0 && manualRevealedLineId != span.Line.Id && target.Source == LineSource.Talk) manualRevealedLineId = 0;

                var state = GetOrCreateHoverState(target.Addon, span.Line.Id);
                var revealed = controllerActive || manualRevealedLineId == span.Line.Id;
                if (!revealed && config.VoicedBlurRevealOnHover)
                {
                    if (mouseValid && mouse.X >= min.X && mouse.X <= max.X && mouse.Y >= min.Y && mouse.Y <= max.Y)
                        (revealed, state.WasRevealed, state.LastHoveredUtc) = (true, true, nowUtc);
                    else if (state.WasRevealed && popups.AnyOpen)
                        (revealed, state.LastHoveredUtc) = (true, nowUtc);
                    else if (state.WasRevealed && (nowUtc - state.LastHoveredUtc).TotalMilliseconds < HoverLeaveGraceMs)
                        revealed = true;
                    else state.WasRevealed = false;
                }
                if (!revealed)
                {
                    blurredAddons.Add(target.Addon);
                    blurredLineIds.Add(span.Line.Id);
                    DrawFrostedBlur(draw, viewportTex, vp.Pos, vp.Size, min, max, target, radius, scrim, rounding);
                }
            }

            if (config.ShowVoiceFinishedIndicator && target.Source == LineSource.Talk && voice is not null
                && VoicedDialogueBlurPolicy.SecondsSinceVoiceFinished(voice, nowTicks, Stopwatch.Frequency) is { } age)
                DrawVoiceFinishedIndicator(draw, vp.Pos, vp.Size, target, min, max, age, scale);
        }
    }

    private static void DrawVoiceFinishedIndicator(ImDrawListPtr draw, Vector2 vpPos, Vector2 vpSize, DialogueBoxTarget target, Vector2 paddedMin, Vector2 paddedMax, double age, float scale)
    {
        var fade = (float)Math.Clamp(age / 0.16, 0.0, 1.0);
        float alpha = fade * (2f - fade), pulse = age < 0.45 ? MathF.Sin((float)(age / 0.45) * MathF.PI) : 0f;
        var dotR = 6.5f * scale * (0.85f + 0.15f * alpha);
        var center = target.Addon == "TalkSubtitle"
            ? new Vector2(paddedMax.X + dotR + 6f * scale, (paddedMin.Y + paddedMax.Y) * 0.5f)
            : new Vector2(target.Max.X + vpPos.X + 4f * scale, target.Max.Y + vpPos.Y - 6f * scale);
        center = Vector2.Clamp(center, vpPos + new Vector2(dotR + 4f * scale), vpPos + vpSize - new Vector2(dotR + 4f * scale));

        static uint Alpha(uint rgb, float a) => ((uint)Math.Clamp((int)MathF.Round(a * 255f), 0, 255) << 24) | (rgb & 0x00FFFFFFu);
        draw.AddCircleFilled(center, dotR + (3.2f + 2.5f * pulse) * scale, Alpha(0x008FE8B0u, (0.20f + 0.22f * pulse) * alpha), 20);
        draw.AddCircleFilled(center, dotR + 1.1f * scale, Alpha(0x0016221Cu, 0.72f * alpha), 20);
        draw.AddCircleFilled(center, dotR, Alpha(0x008EE058u, 0.94f * alpha), 20);
        var checkCol = Alpha(0x00122216u, 0.95f * alpha);
        var thick = MathF.Max(1.6f, 1.8f * scale);
        Vector2 p1 = center + new Vector2(-2.9f, 0.1f) * scale, p2 = center + new Vector2(-0.8f, 2.3f) * scale, p3 = center + new Vector2(3.1f, -2.1f) * scale;
        draw.AddLine(p1, p2, checkCol, thick);
        draw.AddLine(p2, p3, checkCol, thick);
    }

    private HoverState GetOrCreateHoverState(string addon, long lineId)
    {
        if (!hoverStates.TryGetValue(addon, out var s)) return hoverStates[addon] = new HoverState { LineId = lineId };
        if (s.LineId != lineId) (s.LineId, s.WasRevealed, s.LastHoveredUtc) = (lineId, false, DateTime.MinValue);
        return s;
    }

    private static void DrawFrostedBlur(ImDrawListPtr draw, IDalamudTextureWrap? tex, Vector2 vpPos, Vector2 vpSize, Vector2 min, Vector2 max, DialogueBoxTarget target, float radius, float scrim, float rounding)
    {
        if (tex is null)
        {
            var alpha = (uint)Math.Clamp((int)MathF.Round(Math.Max(0.92f, scrim) * 255f), 0, 255);
            draw.AddRectFilled(min, max, (alpha << 24) | (target.Addon == "Talk" ? 0x00BFD0DCu : 0x0024201Cu), rounding);
            return;
        }
        Vector2 uvMin = (min - vpPos) / vpSize, uvMax = (max - vpPos) / vpSize, uvScale = new(radius / vpSize.X, radius / vpSize.Y);
        for (var i = 0; i < BlurOffsets.Length; i++)
        {
            var dUv = BlurOffsets[i] * uvScale;
            draw.AddImageRounded(tex.Handle, min, max, Vector2.Clamp(uvMin + dUv, Vector2.Zero, Vector2.One), Vector2.Clamp(uvMax + dUv, Vector2.Zero, Vector2.One), BlurTints[i], rounding);
        }
        if (scrim <= 0.005f) return;
        if (target.HasBgSample)
        {
            var a = (uint)Math.Clamp((int)MathF.Round(scrim * 255f), 0, 255);
            draw.AddImageRounded(tex.Handle, min, max, Vector2.Clamp(target.BgSampleMin / vpSize, Vector2.Zero, Vector2.One), Vector2.Clamp(target.BgSampleMax / vpSize, Vector2.Zero, Vector2.One), (a << 24) | 0x00FFFFFFu, rounding);
        }
        else if ((uint)Math.Clamp((int)MathF.Round(scrim * 0.35f * 255f), 0, 255) is > 0 and var a)
            draw.AddRectFilled(min, max, (a << 24) | 0x00262422u, rounding);
    }

    private static uint[] BuildBlurTints(int count)
    {
        var tints = new uint[count];
        for (var i = 0; i < count; i++) tints[i] = ((i == 0 ? 255u : (uint)Math.Clamp((int)MathF.Round(255f / (i + 1)), 1, 255)) << 24) | 0x00FFFFFFu;
        return tints;
    }

    private static Vector2[] BuildBlurKernel()
    {
        var taps = new List<Vector2>(40);
        foreach (var (count, r, phase) in new[] { (14, 1.15f, 0.13f), (12, 0.82f, 0.47f), (8, 0.52f, 0.89f), (6, 0.26f, 1.31f) })
            for (var i = 0; i < count; i++) { var a = phase + i * MathF.Tau / count; taps.Add(new Vector2(MathF.Cos(a) * r, MathF.Sin(a) * r)); }
        return taps.ToArray();
    }

    public void Dispose() { DalamudServices.Framework.Update -= OnFrameworkUpdate; targets = []; blurredAddons.Clear(); blurredLineIds.Clear(); hoverStates.Clear(); }
}
