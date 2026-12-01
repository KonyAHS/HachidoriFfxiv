using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Services;
using HachidoriFfxiv.Capture;
using HachidoriFfxiv.Media;

namespace HachidoriFfxiv.Ui;

/// <summary>
/// Renders a click-through frosted-glass blur directly over FFXIV's native dialogue text boxes
/// (<c>Talk</c>, <c>TalkSubtitle</c>, and optionally <c>_BattleTalk</c>) whenever a line has
/// localized voice acting, while automatically exempting dragons (Dragonspeak) and creatures
/// whose audio is language-independent rather than spoken words.
/// </summary>
public sealed class VoicedDialogueBlurOverlay : IDisposable
{
    private sealed class HoverState
    {
        public long LineId;
        public bool WasRevealed;
        public DateTime LastHoveredUtc;
    }

    private const double HoverLeaveGraceMs = 120;

    // 40 taps arranged in 4 golden-rotated concentric rings so horizontal/vertical kanji strokes
    // melt smoothly into the dialogue box's own color without grid ghosting.
    private static readonly Vector2[] BlurOffsets = BuildBlurKernel();
    private static readonly uint[] BlurTints = BuildBlurTints(BlurOffsets.Length);

    private readonly Configuration config;
    private readonly MediaMiner media;
    private readonly PopupManager popups;

    private readonly List<DialogueBoxTarget> frameTargets = new(4);
    private DialogueBoxTarget[] targets = [];
    private readonly HashSet<string> blurredAddons = new(StringComparer.Ordinal);
    private readonly HashSet<long> blurredLineIds = new();
    private readonly Dictionary<string, HoverState> hoverStates = new(StringComparer.Ordinal);
    private long manualRevealedLineId;
    private long activeDialogueLineId;

    public VoicedDialogueBlurOverlay(Configuration config, MediaMiner media, PopupManager popups)
    {
        this.config = config;
        this.media = media;
        this.popups = popups;
        DalamudServices.Framework.Update += OnFrameworkUpdate;
    }

    /// <summary>True if <paramref name="addonName"/> is currently obscured by the blur overlay on this frame.</summary>
    public bool IsAddonBlurred(string addonName) => blurredAddons.Contains(addonName);

    /// <summary>True if <paramref name="line"/> is currently blurred (used to keep ReaderWindow in sync).</summary>
    public bool IsLineBlurred(GameLine line) => blurredLineIds.Contains(line.Id);

    /// <summary>
    /// Handles the outside-controller-mode blur button or keybind: either toggles global voiced
    /// dialogue blur on/off, or reveals/re-blurs only the currently visible voiced dialogue line.
    /// Returns a short user-facing status label for the foreground feedback pill.
    /// </summary>
    public string ToggleFromController()
    {
        if (config.ControllerBlurToggleAction == VoicedBlurToggleAction.RevealCurrentLine
            && config.BlurVoicedDialogue)
        {
            var currentId = activeDialogueLineId;
            if (currentId <= 0)
                currentId = media.Timeline.CurrentOpenSpan(LineSource.Talk)?.Line.Id
                            ?? media.Timeline.CurrentOpenSpan(LineSource.BattleTalk)?.Line.Id
                            ?? 0;
            if (currentId <= 0)
                return "No voiced dialogue to reveal";

            if (manualRevealedLineId == currentId)
            {
                manualRevealedLineId = 0;
                return "Dialogue blurred";
            }

            manualRevealedLineId = currentId;
            return "Dialogue revealed";
        }

        config.BlurVoicedDialogue = !config.BlurVoicedDialogue;
        manualRevealedLineId = 0;
        config.Save();
        return config.BlurVoicedDialogue ? "Voiced blur: ON" : "Voiced blur: OFF";
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (!config.BlurVoicedDialogue && !config.ShowVoiceFinishedIndicator)
        {
            targets = [];
            return;
        }

        try
        {
            GameUiInterop.CollectVisibleDialogueBoxes(
                includeTalk: config.CaptureTalk,
                includeBattleTalk: config.CaptureBattleTalk && config.BlurVoicedDialogue && config.VoicedBlurIncludeBattleTalk,
                frameTargets);
            targets = frameTargets.Count == 0 ? [] : frameTargets.ToArray();
        }
        catch
        {
            targets = [];
        }
    }

    /// <summary>Draws active frosted-glass blurs and the voice-finished indicator on the background draw list.</summary>
    public void Draw(bool controllerActive, bool freezeFrameActive)
    {
        blurredAddons.Clear();
        blurredLineIds.Clear();

        if ((!config.BlurVoicedDialogue && !config.ShowVoiceFinishedIndicator) || freezeFrameActive)
            return;

        var snapshot = targets;
        if (snapshot.Length == 0)
        {
            activeDialogueLineId = 0;
            return;
        }

        activeDialogueLineId = 0;

        var vp = ImGui.GetMainViewport();
        if (vp.Size.X <= 1f || vp.Size.Y <= 1f)
            return;

        var draw = ImGui.GetBackgroundDrawList();
        var scale = ImGuiHelpers.GlobalScale;
        var mouse = ImGui.GetMousePos();
        var mouseValid = ImGui.IsMousePosValid() && !ImGui.GetIO().AppFocusLost;
        var nowUtc = DateTime.UtcNow;
        var nowTicks = Stopwatch.GetTimestamp();
        var viewportTex = config.BlurVoicedDialogue ? media.Frames.LiveViewportTexture : null;

        var padX = 6f * scale;
        var padY = 4f * scale;
        var rounding = 8f * scale;
        var radius = Math.Clamp(config.VoicedBlurStrength, 6f, 32f) * scale;
        var scrimOpacity = Math.Clamp(config.VoicedBlurOpacity, 0f, 0.95f);

        foreach (var target in snapshot)
        {
            var span = media.Timeline.CurrentOpenSpan(target.Source);
            if (span is null)
                continue;

            var voice = media.Timeline.VoiceOf(span);
            var min = Vector2.Max(vp.Pos, target.Min + vp.Pos - new Vector2(padX, padY));
            var max = Vector2.Min(vp.Pos + vp.Size, target.Max + vp.Pos + new Vector2(padX, padY));
            if (max.X <= min.X + 4f || max.Y <= min.Y + 4f)
                continue;

            if (VoicedDialogueBlurPolicy.ShouldBlur(
                    config.BlurVoicedDialogue,
                    config.VoicedBlurExceptNonSpoken,
                    config.VoicedBlurRevealAfterVoice,
                    config.VoicedBlurIncludeBattleTalk,
                    isDialogue: target.Source is LineSource.Talk or LineSource.BattleTalk,
                    isBattleTalk: target.Source == LineSource.BattleTalk,
                    span.Line.Speaker,
                    voice,
                    nowTicks,
                    Stopwatch.Frequency,
                    config.VoicedBlurExcludedSpeakers))
            {
                if (activeDialogueLineId == 0 || target.Source == LineSource.Talk)
                    activeDialogueLineId = span.Line.Id;
                if (manualRevealedLineId > 0 && manualRevealedLineId != span.Line.Id && target.Source == LineSource.Talk)
                    manualRevealedLineId = 0;

                var state = GetOrCreateHoverState(target.Addon, span.Line.Id);
                var revealed = controllerActive || manualRevealedLineId == span.Line.Id;

                if (!revealed && config.VoicedBlurRevealOnHover)
                {
                    var mouseInside = mouseValid
                        && mouse.X >= min.X && mouse.X <= max.X
                        && mouse.Y >= min.Y && mouse.Y <= max.Y;

                    if (mouseInside)
                    {
                        revealed = true;
                        state.WasRevealed = true;
                        state.LastHoveredUtc = nowUtc;
                    }
                    else if (state.WasRevealed && popups.AnyOpen)
                    {
                        revealed = true;
                        state.LastHoveredUtc = nowUtc;
                    }
                    else if (state.WasRevealed && (nowUtc - state.LastHoveredUtc).TotalMilliseconds < HoverLeaveGraceMs)
                    {
                        revealed = true;
                    }
                    else
                    {
                        state.WasRevealed = false;
                    }
                }

                if (!revealed)
                {
                    blurredAddons.Add(target.Addon);
                    blurredLineIds.Add(span.Line.Id);
                    DrawFrostedBlur(draw, viewportTex, vp.Pos, vp.Size, min, max, target, radius, scrimOpacity, rounding);
                }
            }

            if (config.ShowVoiceFinishedIndicator
                && target.Source == LineSource.Talk
                && voice is not null
                && VoicedDialogueBlurPolicy.SecondsSinceVoiceFinished(voice, nowTicks, Stopwatch.Frequency) is { } finishedAge)
            {
                DrawVoiceFinishedIndicator(draw, vp.Pos, vp.Size, target, min, max, finishedAge, scale);
            }
        }
    }

    /// <summary>
    /// Draws a small, unobtrusive glowing mint pip with a crisp checkmark near the bottom-right
    /// of the dialogue box once a voiced clip finishes, letting manual-advance players know it's
    /// safe to advance without cutting off the speaker.
    /// </summary>
    private static void DrawVoiceFinishedIndicator(
        ImDrawListPtr draw,
        Vector2 vpPos,
        Vector2 vpSize,
        DialogueBoxTarget target,
        Vector2 paddedMin,
        Vector2 paddedMax,
        double finishedAgeSeconds,
        float scale)
    {
        var fade = (float)Math.Clamp(finishedAgeSeconds / 0.16, 0.0, 1.0);
        // Smooth ease-out fade and brief arrival pulse over the first 0.45s.
        var alpha = fade * (2f - fade);
        var pulse = finishedAgeSeconds < 0.45 ? MathF.Sin((float)(finishedAgeSeconds / 0.45) * MathF.PI) : 0f;

        var dotRadius = 6.5f * scale * (0.85f + 0.15f * alpha);
        var center = target.Addon == "TalkSubtitle"
            ? new Vector2(paddedMax.X + dotRadius + 6f * scale, (paddedMin.Y + paddedMax.Y) * 0.5f)
            : new Vector2(target.Max.X + vpPos.X + 4f * scale, target.Max.Y + vpPos.Y - 6f * scale);

        var margin = dotRadius + 4f * scale;
        center = Vector2.Clamp(center, vpPos + new Vector2(margin), vpPos + vpSize - new Vector2(margin));

        uint WithAlpha(uint rgb, float a) =>
            ((uint)Math.Clamp((int)MathF.Round(a * 255f), 0, 255) << 24) | (rgb & 0x00FFFFFFu);

        // Soft outer arrival halo.
        var haloRadius = dotRadius + (3.2f + 2.5f * pulse) * scale;
        draw.AddCircleFilled(center, haloRadius, WithAlpha(0x008FE8B0u, (0.20f + 0.22f * pulse) * alpha), 20);

        // Subtle dark rim so the indicator reads clearly on both light parchment and dark themes.
        draw.AddCircleFilled(center, dotRadius + 1.1f * scale, WithAlpha(0x0016221Cu, 0.72f * alpha), 20);

        // Crisp mint-emerald dot.
        draw.AddCircleFilled(center, dotRadius, WithAlpha(0x008EE058u, 0.94f * alpha), 20);

        // Sharp vector checkmark inside the dot.
        var p1 = center + new Vector2(-2.9f, 0.1f) * scale;
        var p2 = center + new Vector2(-0.8f, 2.3f) * scale;
        var p3 = center + new Vector2(3.1f, -2.1f) * scale;
        var checkCol = WithAlpha(0x00122216u, 0.95f * alpha);
        var thickness = MathF.Max(1.6f, 1.8f * scale);
        draw.AddLine(p1, p2, checkCol, thickness);
        draw.AddLine(p2, p3, checkCol, thickness);
    }

    private HoverState GetOrCreateHoverState(string addon, long lineId)
    {
        if (!hoverStates.TryGetValue(addon, out var state))
        {
            state = new HoverState { LineId = lineId };
            hoverStates[addon] = state;
            return state;
        }

        if (state.LineId != lineId)
        {
            state.LineId = lineId;
            state.WasRevealed = false;
            state.LastHoveredUtc = DateTime.MinValue;
        }

        return state;
    }

    private static void DrawFrostedBlur(
        ImDrawListPtr draw,
        IDalamudTextureWrap? viewportTex,
        Vector2 vpPos,
        Vector2 vpSize,
        Vector2 min,
        Vector2 max,
        DialogueBoxTarget target,
        float radius,
        float scrimOpacity,
        float rounding)
    {
        if (viewportTex is not null)
        {
            var uvMin = (min - vpPos) / vpSize;
            var uvMax = (max - vpPos) / vpSize;
            var invW = 1f / vpSize.X;
            var invH = 1f / vpSize.Y;

            var scaleX = radius * invW;
            var scaleY = radius * invH;
            for (var i = 0; i < BlurOffsets.Length; i++)
            {
                var offset = BlurOffsets[i];
                var dUv = new Vector2(offset.X * scaleX, offset.Y * scaleY);
                var sampleMin = Vector2.Clamp(uvMin + dUv, Vector2.Zero, Vector2.One);
                var sampleMax = Vector2.Clamp(uvMax + dUv, Vector2.Zero, Vector2.One);
                draw.AddImageRounded(viewportTex.Handle, min, max, sampleMin, sampleMax, BlurTints[i], rounding);
            }

            // Softly blend the dialogue box's own clean interior background color over the blur
            // so the concealed region melts seamlessly into Parchment, Dark, or Classic Blue boxes.
            if (scrimOpacity > 0.005f)
            {
                if (target.HasBgSample)
                {
                    var bgUvMin = Vector2.Clamp(target.BgSampleMin / vpSize, Vector2.Zero, Vector2.One);
                    var bgUvMax = Vector2.Clamp(target.BgSampleMax / vpSize, Vector2.Zero, Vector2.One);
                    var blendAlpha = (uint)Math.Clamp((int)MathF.Round(scrimOpacity * 255f), 0, 255);
                    draw.AddImageRounded(viewportTex.Handle, min, max, bgUvMin, bgUvMax, (blendAlpha << 24) | 0x00FFFFFFu, rounding);
                }
                else
                {
                    var subtleAlpha = (uint)Math.Clamp((int)MathF.Round(scrimOpacity * 0.35f * 255f), 0, 255);
                    if (subtleAlpha > 0)
                        draw.AddRectFilled(min, max, (subtleAlpha << 24) | 0x00262422u, rounding);
                }
            }
        }
        else
        {
            // Fallback when GPU viewport capture is unavailable: warm parchment-neutral cover for Talk,
            // soft neutral frosted pane for floating subtitles / battle talk.
            var fallbackAlpha = (uint)Math.Clamp((int)MathF.Round(Math.Max(0.92f, scrimOpacity) * 255f), 0, 255);
            var rgb = target.Addon == "Talk" ? 0x00BFD0DCu : 0x0024201Cu; // ABGR: warm parchment #DCD0BF vs dark neutral
            draw.AddRectFilled(min, max, (fallbackAlpha << 24) | rgb, rounding);
        }
    }

    private static uint[] BuildBlurTints(int count)
    {
        // Porter-Duff progressive average: sample i blended at alpha 1/(i+1) yields exact equal-weight blur.
        var tints = new uint[count];
        for (var i = 0; i < count; i++)
        {
            var alphaByte = i == 0 ? 255u : (uint)Math.Clamp((int)MathF.Round(255f / (i + 1)), 1, 255);
            tints[i] = (alphaByte << 24) | 0x00FFFFFFu;
        }
        return tints;
    }

    private static Vector2[] BuildBlurKernel()
    {
        var taps = new List<Vector2>(40);
        AddRing(taps, count: 14, radius: 1.15f, phase: 0.13f);
        AddRing(taps, count: 12, radius: 0.82f, phase: 0.47f);
        AddRing(taps, count: 8, radius: 0.52f, phase: 0.89f);
        AddRing(taps, count: 6, radius: 0.26f, phase: 1.31f);
        return taps.ToArray();

        static void AddRing(List<Vector2> list, int count, float radius, float phase)
        {
            var step = MathF.Tau / count;
            for (var i = 0; i < count; i++)
            {
                var angle = phase + i * step;
                list.Add(new Vector2(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius));
            }
        }
    }

    public void Dispose()
    {
        DalamudServices.Framework.Update -= OnFrameworkUpdate;
        targets = [];
        blurredAddons.Clear();
        blurredLineIds.Clear();
        hoverStates.Clear();
    }
}
