namespace HachidoriFfxiv.Media;

/// <summary>One frame, as RGBA rows of Width × 4 bytes from the start of the array or as a JPEG (<see cref="JpegFrames"/>).</summary>
public sealed record GifFrame(byte[] Data, int Width, int Height, bool IsJpeg = false)
{
    /// <summary>The pixels. A JPEG is decoded on every read, so keep the result while working on a frame.</summary>
    public byte[] Rgba => IsJpeg ? JpegFrames.Decode(Data, Width, Height) : Data;

    private Action<byte[]>? returnToPool;
    private int refCount;

    internal static GifFrame CreatePooled(byte[] rgba, int width, int height, Action<byte[]> returnBuffer) =>
        new(rgba, width, height) { returnToPool = returnBuffer, refCount = 1 };

    internal void Retain()
    {
        if (returnToPool is null) return;
        while (true)
        {
            var cur = Volatile.Read(ref refCount);
            if (cur <= 0) return;
            if (Interlocked.CompareExchange(ref refCount, cur + 1, cur) == cur) return;
        }
    }

    internal void Release()
    {
        if (returnToPool is null) return;
        if (Interlocked.Decrement(ref refCount) == 0)
            Interlocked.Exchange(ref returnToPool, null)?.Invoke(Data);
    }
}

/// <summary>Animated GIF89a encoder: per-frame 256-colour median-cut palette, Bayer dither, and LZW compression.</summary>
public static class GifEncoder
{
    private static readonly int[] Bayer4 = [0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5];

    public static byte[] Encode(IReadOnlyList<GifFrame> frames, int delayMs)
    {
        if (frames.Count == 0) throw new ArgumentException("No frames to encode.", nameof(frames));
        int width = frames[0].Width, height = frames[0].Height, pixelCount = width * height;
        using var output = new MemoryStream();
        var w = new BinaryWriter(output);
        w.Write("GIF89a"u8);
        w.Write((ushort)width);
        w.Write((ushort)height);
        w.Write([0x00, 0x00, 0x00, 0x21, 0xFF, 0x0B]);
        w.Write("NETSCAPE2.0"u8);
        w.Write([0x03, 0x01, 0x00, 0x00, 0x00]);

        var delay = (ushort)Math.Clamp((delayMs + 5) / 10, 2, 65535);
        int[] histogram = new int[32768], colors = new int[32768], palR = new int[256], palG = new int[256], palB = new int[256];
        var boxes = new ColorBox[256];
        var lookup = new short[32768];
        var indices = new byte[pixelCount];
        var lzw = new LzwState(pixelCount);

        foreach (var frame in frames)
        {
            if (frame.Width != width || frame.Height != height) throw new ArgumentException("All frames must be the same size.", nameof(frames));
            var rgba = frame.Rgba;
            var palCount = BuildPalette(rgba, pixelCount * 4, histogram, colors, boxes, palR, palG, palB);
            Index(rgba, width, height, palCount, palR, palG, palB, lookup, indices);

            w.Write([0x21, 0xF9, 0x04, 0x04]);
            w.Write(delay);
            w.Write([0x00, 0x00, 0x2C, 0x00, 0x00, 0x00, 0x00]);
            w.Write((ushort)width);
            w.Write((ushort)height);
            w.Write((byte)0x87);
            for (var i = 0; i < 256; i++)
            {
                w.Write((byte)(i < palCount ? palR[i] : 0));
                w.Write((byte)(i < palCount ? palG[i] : 0));
                w.Write((byte)(i < palCount ? palB[i] : 0));
            }
            w.Write((byte)8);
            var lzwLen = lzw.Compress(indices);
            for (var i = 0; i < lzwLen; i += 255) { var n = Math.Min(255, lzwLen - i); w.Write((byte)n); w.Write(lzw.Output, i, n); }
            w.Write((byte)0);
        }
        w.Write((byte)0x3B);
        w.Flush();
        return output.ToArray();
    }

    private struct ColorBox { public int Start, Length, BestChannel; public long BestScore, TotalCount; }

    private static ColorBox MakeBox(int[] colors, int[] histogram, int start, int length)
    {
        var box = new ColorBox { Start = start, Length = length };
        if (length == 0) return box;
        int minR = 31, maxR = 0, minG = 31, maxG = 0, minB = 31, maxB = 0;
        long total = 0;
        for (var i = start; i < start + length; i++)
        {
            var c = colors[i];
            int r = (c >> 10) & 31, g = (c >> 5) & 31, b = c & 31;
            if (r < minR) minR = r; if (r > maxR) maxR = r;
            if (g < minG) minG = g; if (g > maxG) maxG = g;
            if (b < minB) minB = b; if (b > maxB) maxB = b;
            total += histogram[c];
        }
        box.TotalCount = total;
        if (length >= 2)
        {
            var weight = (long)Math.Sqrt(total);
            long sR = (maxR - minR) * weight, sG = (maxG - minG) * weight, sB = (maxB - minB) * weight;
            (box.BestScore, box.BestChannel) = sR >= sG && sR >= sB ? (sR, 10) : sG >= sB ? (sG, 5) : (sB, 0);
        }
        return box;
    }

    private static int BuildPalette(byte[] rgba, int length, int[] histogram, int[] colors, ColorBox[] boxes, int[] palR, int[] palG, int[] palB)
    {
        Array.Clear(histogram, 0, 32768);
        for (var i = 0; i + 3 < length; i += 4)
            histogram[((rgba[i] >> 3) << 10) | ((rgba[i + 1] >> 3) << 5) | (rgba[i + 2] >> 3)]++;

        var unique = 0;
        for (var c = 0; c < 32768; c++) if (histogram[c] > 0) colors[unique++] = c;
        if (unique == 0) { palR[0] = palG[0] = palB[0] = 0; return 1; }

        var boxCount = 1;
        boxes[0] = MakeBox(colors, histogram, 0, unique);
        Span<int> counts = stackalloc int[32], offsets = stackalloc int[32];
        var scratch = new int[unique <= 4096 ? unique : 32768];

        while (boxCount < 256)
        {
            int best = -1;
            long bestScore = 0;
            for (var b = 0; b < boxCount; b++) if (boxes[b].BestScore > bestScore) { bestScore = boxes[b].BestScore; best = b; }
            if (best < 0) break;

            var box = boxes[best];
            int ch = box.BestChannel, start = box.Start, len = box.Length;
            counts.Clear();
            for (var i = 0; i < len; i++) counts[(colors[start + i] >> ch) & 31]++;
            for (int v = 0, acc = 0; v < 32; v++) { offsets[v] = acc; acc += counts[v]; }
            for (var i = 0; i < len; i++) { var c = colors[start + i]; scratch[offsets[(c >> ch) & 31]++] = c; }
            scratch.AsSpan(0, len).CopyTo(colors.AsSpan(start, len));

            long running = 0;
            var split = 1;
            for (var i = 0; i < len - 1; i++) if ((running += histogram[colors[start + i]]) * 2 >= box.TotalCount) { split = i + 1; break; }
            boxes[best] = MakeBox(colors, histogram, start, split);
            boxes[boxCount++] = MakeBox(colors, histogram, start + split, len - split);
        }

        var palCount = 0;
        for (var b = 0; b < boxCount; b++)
        {
            var box = boxes[b];
            if (box.Length == 0) continue;
            long r = 0, g = 0, bl = 0, n = 0;
            for (var i = box.Start; i < box.Start + box.Length; i++)
            {
                int c = colors[i], h = histogram[c];
                r += ((c >> 10) & 31) * h; g += ((c >> 5) & 31) * h; bl += (c & 31) * h; n += h;
            }
            var denom = 31 * Math.Max(1, n);
            palR[palCount] = (int)(r * 255 / denom);
            palG[palCount] = (int)(g * 255 / denom);
            palB[palCount] = (int)(bl * 255 / denom);
            palCount++;
        }
        if (palCount == 0) { palR[0] = palG[0] = palB[0] = 0; palCount = 1; }
        return palCount;
    }

    private static void Index(byte[] rgba, int width, int height, int palCount, int[] palR, int[] palG, int[] palB, short[] lookup, byte[] indices)
    {
        Array.Fill(lookup, (short)-1);
        for (var y = 0; y < height; y++)
        {
            int rowPix = y * width, bayerRow = (y & 3) * 4;
            for (var x = 0; x < width; x++)
            {
                int p = rowPix + x, i = p * 4, dither = (Bayer4[bayerRow + (x & 3)] >> 1) - 4;
                int r = Math.Clamp(rgba[i] + dither, 0, 255), g = Math.Clamp(rgba[i + 1] + dither, 0, 255), b = Math.Clamp(rgba[i + 2] + dither, 0, 255);
                var key = ((r >> 3) << 10) | ((g >> 3) << 5) | (b >> 3);
                var mapped = lookup[key];
                if (mapped < 0)
                {
                    int qr = ((key >> 10) & 31) * 255 / 31, qg = ((key >> 5) & 31) * 255 / 31, qb = (key & 31) * 255 / 31;
                    int bestIdx = 0, bestDist = int.MaxValue;
                    for (var pi = 0; pi < palCount; pi++)
                    {
                        int dr = palR[pi] - qr, dg = palG[pi] - qg, db = palB[pi] - qb;
                        var d = dr * dr * 3 + dg * dg * 4 + db * db * 2;
                        if (d < bestDist) { bestDist = d; bestIdx = pi; }
                    }
                    lookup[key] = mapped = (short)bestIdx;
                }
                indices[p] = (byte)mapped;
            }
        }
    }

    private sealed class LzwState(int pixelCount)
    {
        private const int TableSize = 8192, TableMask = TableSize - 1;
        private readonly int[] keys = new int[TableSize];
        private readonly ushort[] vals = new ushort[TableSize];
        private readonly uint[] gens = new uint[TableSize];
        private uint gen;
        public byte[] Output = new byte[Math.Max(1024, pixelCount / 2)];

        public int Compress(byte[] indices)
        {
            const int clear = 256, end = 257;
            var outBuf = Output;
            int outLen = 0, codeSize = 9, next = 258, bitBuf = 0, bitCount = 0;

            void Ensure(int extra) { if (outLen + extra > outBuf.Length) { Array.Resize(ref outBuf, Math.Max(outBuf.Length * 2, outLen + extra)); Output = outBuf; } }
            void Emit(int code)
            {
                bitBuf |= code << bitCount;
                bitCount += codeSize;
                if (bitCount < 8) return;
                Ensure(4);
                while (bitCount >= 8) { outBuf[outLen++] = (byte)bitBuf; bitBuf >>= 8; bitCount -= 8; }
            }
            void Reset() { if (++gen == 0) { Array.Clear(gens); gen = 1; } }

            Reset();
            Emit(clear);
            if (indices.Length == 0) { Emit(end); if (bitCount > 0) { Ensure(1); outBuf[outLen++] = (byte)bitBuf; } return outLen; }

            var curGen = gen;
            var prefix = (int)indices[0];
            for (var i = 1; i < indices.Length; i++)
            {
                var k = indices[i];
                var key = (prefix << 8) | k;
                var slot = (key * 2654435761u >> 19) & TableMask;
                var found = false;
                while (gens[slot] == curGen)
                {
                    if (keys[slot] == key) { prefix = vals[slot]; found = true; break; }
                    slot = (slot + 1) & TableMask;
                }
                if (found) continue;

                Emit(prefix);
                if (next < 4096)
                {
                    (keys[slot], vals[slot], gens[slot]) = (key, (ushort)next++, curGen);
                    if (next > (1 << codeSize) && codeSize < 12) codeSize++;
                }
                else { Emit(clear); Reset(); curGen = gen; next = 258; codeSize = 9; }
                prefix = k;
            }
            Emit(prefix);
            Emit(end);
            if (bitCount > 0) { Ensure(1); outBuf[outLen++] = (byte)bitBuf; }
            return outLen;
        }
    }
}
