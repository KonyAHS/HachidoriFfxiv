using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using HachidoriFfxiv.Hachidori;
using HachidoriFfxiv.Rendering;

namespace HachidoriFfxiv.Ui;

public sealed class DictionaryImages : IDisposable
{
    private sealed class Slot : IDisposable
    {
        public readonly CancellationTokenSource Cancel = new();
        public readonly object Gate = new();
        public IDalamudTextureWrap? Texture;
        public SvgImage? Vector;
        public string? Error;
        public bool Disposed;

        public void CancelOnly() { lock (Gate) if (!Disposed) try { Cancel.Cancel(); } catch (ObjectDisposedException) { } }

        public void Dispose()
        {
            lock (Gate)
            {
                if (Disposed) return;
                Disposed = true;
                try { Cancel.Cancel(); } catch (ObjectDisposedException) { }
                Cancel.Dispose(); Texture?.Dispose(); Texture = null;
            }
        }
    }

    private readonly HachidoriService service;
    private readonly Dictionary<string, Slot> cache = [];
    private readonly Queue<string> order = new();
    private readonly List<Slot> pendingDispose = [];
    private readonly object cacheGate = new();

    public DictionaryImages(HachidoriService service) { this.service = service; service.CacheCleared += Clear; }

    public void Clear()
    {
        lock (cacheGate) { foreach (var s in cache.Values) { s.CancelOnly(); pendingDispose.Add(s); } cache.Clear(); order.Clear(); }
    }

    public void FlushPendingDisposals()
    {
        List<Slot> toDispose;
        lock (cacheGate) { if (pendingDispose.Count == 0) return; toDispose = [.. pendingDispose]; pendingDispose.Clear(); }
        foreach (var s in toDispose) s.Dispose();
    }

    public (int Total, int Textures, int Vectors, int Errors) CacheStats()
    {
        lock (cacheGate)
        {
            int tex = 0, vec = 0, err = 0;
            foreach (var s in cache.Values)
                lock (s.Gate) { if (s.Texture is not null) tex++; else if (s.Vector is not null) vec++; else if (s.Error is not null) err++; }
            return (cache.Count, tex, vec, err);
        }
    }

    public void Draw(DictionaryImage image, long generation, float width)
    {
        var key = $"{(service.UsingOffline ? "off" : "live")}\u0001{generation}\u0001{image.Dictionary}\u0001{image.Path}";
        Slot slot;
        lock (cacheGate)
            if (!cache.TryGetValue(key, out slot!))
            {
                cache.Add(key, slot = new());
                order.Enqueue(key);
                _ = LoadAsync(slot, image, generation);
                while (cache.Count > 64 && order.TryDequeue(out var old))
                    if (cache.Remove(old, out var rem)) { rem.CancelOnly(); pendingDispose.Add(rem); }
            }
        lock (slot.Gate)
        {
            if (slot.Texture is { } tex)
            {
                ImGui.Image(tex.Handle, image.Size(width, ImGui.GetFontSize(), tex.Width, tex.Height));
                if (image.Label.Length > 0 && ImGui.IsItemHovered()) ImGui.SetTooltip(image.Label);
            }
            else if (slot.Vector is { } vec)
            {
                var size = image.Size(width, ImGui.GetFontSize(), (int)MathF.Ceiling(vec.Width), (int)MathF.Ceiling(vec.Height));
                var origin = ImGui.GetCursorScreenPos();
                ImGui.Dummy(size);
                DrawVector(vec, origin, size);
                if (image.Label.Length > 0 && ImGui.IsItemHovered()) ImGui.SetTooltip(image.Label);
            }
            else
            {
                ImGui.TextDisabled(slot.Error is null ? "Loading image…" : $"Image unavailable: {image.Label}");
                if (slot.Error is not null && ImGui.IsItemHovered()) ImGui.SetTooltip(slot.Error);
            }
        }
    }

    private async Task LoadAsync(Slot slot, DictionaryImage image, long generation)
    {
        try
        {
            var bytes = await service.GetImageAsync(image.Dictionary, image.Path, generation, slot.Cancel.Token).ConfigureAwait(false)
                ?? throw new HachidoriException("Image was not found in the dictionary.");
            if (SvgImage.LooksLikeSvg(bytes)) { var vec = SvgImage.Parse(bytes); lock (slot.Gate) if (!slot.Disposed) slot.Vector = vec; return; }
            var tex = await DalamudServices.TextureProvider.CreateFromImageAsync(bytes, "Hachidori for FFXIV dictionary image", slot.Cancel.Token).ConfigureAwait(false);
            lock (slot.Gate) { if (slot.Disposed) tex.Dispose(); else slot.Texture = tex; }
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ObjectDisposedException)) { lock (slot.Gate) slot.Error = ex.Message; DiagnosticLog.Write("image", ex.ToString()); }
    }

    private static void DrawVector(SvgImage vector, Vector2 origin, Vector2 size)
    {
        var (draw, text) = (ImGui.GetWindowDrawList(), ImGui.GetColorU32(ImGuiCol.Text));
        uint Resolve(uint color) => color == SvgImage.CurrentColor ? text : color;
        foreach (var prim in vector.Layout(origin, size))
        {
            if (prim is SvgShape shape)
            {
                if (shape.Fill is { } fill)
                    for (var (i, c) = (0, Resolve(fill)); i + 2 < shape.Triangles.Count; i += 3)
                        draw.AddTriangleFilled(shape.Points[shape.Triangles[i]], shape.Points[shape.Triangles[i + 1]], shape.Points[shape.Triangles[i + 2]], c);
                if (shape.Stroke is { } stroke)
                {
                    var (c, count) = (Resolve(stroke), shape.Closed ? shape.Points.Count : shape.Points.Count - 1);
                    for (var i = 0; i < count; i++) draw.AddLine(shape.Points[i], shape.Points[(i + 1) % shape.Points.Count], c, shape.StrokeWidth);
                    if (shape.StrokeWidth >= 2.5f) foreach (var p in shape.Points) draw.AddCircleFilled(p, shape.StrokeWidth / 2, c);
                }
            }
            else if (prim is SvgText lbl && lbl.Fill is { } textFill)
            {
                var measured = ImGui.CalcTextSize(lbl.Text) * (lbl.Size / Math.Max(1, ImGui.GetFontSize()));
                var x = lbl.Anchor switch { "middle" => lbl.Baseline.X - measured.X / 2, "end" => lbl.Baseline.X - measured.X, _ => lbl.Baseline.X };
                draw.AddText(ImGui.GetFont(), lbl.Size, new Vector2(x, lbl.Baseline.Y - lbl.Size * 0.8f), Resolve(textFill), lbl.Text);
            }
        }
    }

    public void Dispose()
    {
        service.CacheCleared -= Clear;
        List<Slot> all;
        lock (cacheGate) { all = [.. cache.Values, .. pendingDispose]; cache.Clear(); order.Clear(); pendingDispose.Clear(); }
        foreach (var s in all) s.Dispose();
    }
}
