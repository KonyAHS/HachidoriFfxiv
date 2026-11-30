using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud;
using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;
using HachidoriFfxiv.Rendering;

namespace HachidoriFfxiv.Ui;

/// <summary>
/// Japanese fonts (Dalamud's Noto Sans CJK, Japanese face) rasterised at each size the popup and reader draw.
/// The default font is usually AXIS, whose fixed game textures are resampled and blur at most sizes.
/// </summary>
public sealed class Fonts : IDisposable
{
    // Body, furigana and chips; the popup adds its headword size.
    private static readonly float[] PopupScales = [1f, 0.5f, 0.75f, 1.7f];
    private static readonly float[] ReaderScales = [1f, 0.5f, 0.75f];

    private readonly Configuration config;
    private float popupSize;
    private float readerSize;
    private volatile bool refreshPending;
    private (float Scale, IFontHandle Handle)[] popupFonts;
    private (float Scale, IFontHandle Handle)[] readerFonts;
    private readonly List<ILockedImFont> frameLocks = new(8);
    private readonly Dictionary<nint, SizedFontRung[]> frameLadders = new(2);
    private static readonly Dictionary<nint, SizedFontRung[]> EmptyLadders = new();
    private readonly SizedFontRung[] popupRungs = new SizedFontRung[PopupScales.Length];
    private readonly SizedFontRung[] readerRungs = new SizedFontRung[ReaderScales.Length];

    public Fonts(Configuration config)
    {
        this.config = config;
        popupFonts = CreateAll(popupSize = config.PopupFontSize, PopupScales);
        readerFonts = CreateAll(readerSize = config.ReaderFontSize, ReaderScales);
    }

    public IFontHandle Popup => popupFonts[0].Handle;
    public IFontHandle Reader => readerFonts[0].Handle;

    /// <summary>Schedules rebuilding font handles on the next frame before handles are locked.</summary>
    public void Refresh() => refreshPending = true;

    private void ApplyPendingRefresh()
    {
        if (!refreshPending)
            return;
        refreshPending = false;
        if (Math.Abs(popupSize - config.PopupFontSize) > 0.01f)
        {
            DisposeAll(popupFonts);
            popupFonts = CreateAll(popupSize = config.PopupFontSize, PopupScales);
        }

        if (Math.Abs(readerSize - config.ReaderFontSize) > 0.01f)
        {
            DisposeAll(readerFonts);
            readerFonts = CreateAll(readerSize = config.ReaderFontSize, ReaderScales);
        }
    }

    /// <summary>Publishes this frame's sized fonts to <see cref="RichText"/> and keeps them alive until disposed (zero allocations per frame).</summary>
    public FrameLocks LockFrame()
    {
        ApplyPendingRefresh();
        frameLocks.Clear();
        frameLadders.Clear();
        AddLadder(popupFonts, popupRungs, frameLadders, frameLocks);
        AddLadder(readerFonts, readerRungs, frameLadders, frameLocks);
        RichText.SetFontLadders(frameLadders);
        return new FrameLocks(frameLocks);
    }

    // A size that is still building leaves its whole ladder out, so text scales the current font until it is ready.
    private static void AddLadder((float Scale, IFontHandle Handle)[] fonts, SizedFontRung[] rungs, Dictionary<nint, SizedFontRung[]> ladders, List<ILockedImFont> locks)
    {
        var start = locks.Count;
        for (var i = 0; i < fonts.Length; i++)
        {
            if (fonts[i].Handle.TryLock(out _) is not { } locked)
            {
                for (var j = locks.Count - 1; j >= start; j--)
                {
                    locks[j].Dispose();
                    locks.RemoveAt(j);
                }

                return;
            }

            locks.Add(locked);
            rungs[i] = new SizedFontRung(locked.ImFont, fonts[i].Scale);
        }

        unsafe { ladders[(nint)rungs[0].Font.Handle] = rungs; }
    }

    private static (float Scale, IFontHandle Handle)[] CreateAll(float sizePx, float[] scales) =>
        scales.Select(scale => (scale, Create(sizePx * scale))).ToArray();

    private static IFontHandle Create(float sizePx) =>
        DalamudServices.PluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
        {
            var font = tk.AddDalamudAssetFont(DalamudAsset.NotoSansCjkMedium, new SafeFontConfig
            {
                SizePx = sizePx,
                FontNo = 0, // The collection's Japanese face.
                GlyphRanges = GlyphRangesJapanese.GlyphRanges,
            });
            tk.AddGameSymbol(new SafeFontConfig { SizePx = sizePx, MergeFont = font });
            tk.AttachExtraGlyphsForDalamudLanguage(new SafeFontConfig { SizePx = sizePx, MergeFont = font });
            tk.Font = font;
        }));

    private static void DisposeAll((float Scale, IFontHandle Handle)[] fonts)
    {
        foreach (var (_, handle) in fonts)
            handle.Dispose();
    }

    public void Dispose()
    {
        RichText.SetFontLadders(EmptyLadders);
        DisposeAll(popupFonts);
        DisposeAll(readerFonts);
    }

    public readonly struct FrameLocks(List<ILockedImFont> locks) : IDisposable
    {
        public void Dispose()
        {
            RichText.SetFontLadders(EmptyLadders);
            for (var i = 0; i < locks.Count; i++)
                locks[i].Dispose();
            locks.Clear();
        }
    }
}
