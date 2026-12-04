using Dalamud;
using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;
using HachidoriFfxiv.Rendering;

namespace HachidoriFfxiv.Ui;

/// <summary>Japanese Noto Sans CJK fonts rasterised at each size the popup and reader draw.</summary>
public sealed class Fonts : IDisposable
{
    private static readonly float[] PopupScales = [1f, 0.5f, 0.75f, 1.7f];
    private static readonly float[] ReaderScales = [1f, 0.5f, 0.75f];
    private static readonly Dictionary<nint, SizedFontRung[]> EmptyLadders = new();

    private readonly Configuration config;
    private readonly List<ILockedImFont> frameLocks = new(8);
    private readonly Dictionary<nint, SizedFontRung[]> frameLadders = new(2);
    private readonly SizedFontRung[] popupRungs = new SizedFontRung[PopupScales.Length];
    private readonly SizedFontRung[] readerRungs = new SizedFontRung[ReaderScales.Length];
    private (float Scale, IFontHandle Handle)[] popupFonts, readerFonts;
    private float popupSize, readerSize;
    private volatile bool refreshPending;

    public Fonts(Configuration config)
    {
        this.config = config;
        popupFonts = CreateAll(popupSize = config.PopupFontSize, PopupScales);
        readerFonts = CreateAll(readerSize = config.ReaderFontSize, ReaderScales);
    }

    public IFontHandle Popup => popupFonts[0].Handle;
    public IFontHandle Reader => readerFonts[0].Handle;
    public void Refresh() => refreshPending = true;

    public FrameLocks LockFrame()
    {
        if (refreshPending)
        {
            refreshPending = false;
            if (Math.Abs(popupSize - config.PopupFontSize) > 0.01f) { DisposeAll(popupFonts); popupFonts = CreateAll(popupSize = config.PopupFontSize, PopupScales); }
            if (Math.Abs(readerSize - config.ReaderFontSize) > 0.01f) { DisposeAll(readerFonts); readerFonts = CreateAll(readerSize = config.ReaderFontSize, ReaderScales); }
        }
        frameLocks.Clear();
        frameLadders.Clear();
        AddLadder(popupFonts, popupRungs, frameLadders, frameLocks);
        AddLadder(readerFonts, readerRungs, frameLadders, frameLocks);
        RichText.SetFontLadders(frameLadders);
        return new FrameLocks(frameLocks);
    }

    private static void AddLadder((float Scale, IFontHandle Handle)[] fonts, SizedFontRung[] rungs, Dictionary<nint, SizedFontRung[]> ladders, List<ILockedImFont> locks)
    {
        var start = locks.Count;
        for (var i = 0; i < fonts.Length; i++)
        {
            if (fonts[i].Handle.TryLock(out _) is not { } locked)
            {
                for (var j = locks.Count - 1; j >= start; j--) { locks[j].Dispose(); locks.RemoveAt(j); }
                return;
            }
            locks.Add(locked);
            rungs[i] = new SizedFontRung(locked.ImFont, fonts[i].Scale);
        }
        unsafe { ladders[(nint)rungs[0].Font.Handle] = rungs; }
    }

    private static (float Scale, IFontHandle Handle)[] CreateAll(float sizePx, float[] scales) =>
        scales.Select(s => (s, DalamudServices.PluginInterface.UiBuilder.FontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(tk =>
        {
            var sz = sizePx * s;
            var font = tk.AddDalamudAssetFont(DalamudAsset.NotoSansCjkMedium, new SafeFontConfig { SizePx = sz, FontNo = 0, GlyphRanges = GlyphRangesJapanese.GlyphRanges });
            tk.AddGameSymbol(new SafeFontConfig { SizePx = sz, MergeFont = font });
            tk.AttachExtraGlyphsForDalamudLanguage(new SafeFontConfig { SizePx = sz, MergeFont = font });
            tk.Font = font;
        })))).ToArray();

    private static void DisposeAll((float Scale, IFontHandle Handle)[] fonts) { foreach (var (_, h) in fonts) h.Dispose(); }

    public void Dispose() { RichText.SetFontLadders(EmptyLadders); DisposeAll(popupFonts); DisposeAll(readerFonts); }

    public readonly struct FrameLocks(List<ILockedImFont> locks) : IDisposable
    {
        public void Dispose() { RichText.SetFontLadders(EmptyLadders); for (var i = 0; i < locks.Count; i++) locks[i].Dispose(); locks.Clear(); }
    }
}
