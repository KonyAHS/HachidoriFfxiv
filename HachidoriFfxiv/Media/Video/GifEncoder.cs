using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HachidoriFfxiv.Media;

/// <summary>One RGBA frame: rows of Width × 4 bytes from the start of the array, which may be longer.</summary>
public sealed record GifFrame(byte[] Rgba, int Width, int Height);

/// <summary>
/// An animated GIF89a encoder: a 256-colour palette per frame by median cut, a light ordered
/// dither against banding, and LZW compression. Loops forever.
/// </summary>
public static class GifEncoder
{
    private static readonly int[] Bayer4 = [0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5];

    public static byte[] Encode(IReadOnlyList<GifFrame> frames, int delayMs)
    {
        if (frames.Count == 0)
            throw new ArgumentException("No frames to encode.", nameof(frames));
        var width = frames[0].Width;
        var height = frames[0].Height;
        using var output = new MemoryStream();
        var w = new BinaryWriter(output);
        w.Write("GIF89a"u8);
        w.Write((ushort)width);
        w.Write((ushort)height);
        w.Write((byte)0x00); // no global colour table
        w.Write((byte)0);
        w.Write((byte)0);
        // NETSCAPE2.0: loop forever.
        w.Write([0x21, 0xFF, 0x0B]);
        w.Write("NETSCAPE2.0"u8);
        w.Write([0x03, 0x01, 0x00, 0x00, 0x00]);

        var delay = (ushort)Math.Clamp((delayMs + 5) / 10, 2, 65535);
        var pixelCount = width * height;
        var histogram = new int[32768];
        var colors = new int[32768];
        var boxes = new ColorBox[256];
        var paletteR = new int[256];
        var paletteG = new int[256];
        var paletteB = new int[256];
        var lookup = new short[32768];
        var indices = new byte[pixelCount];
        var lzwState = new LzwState(pixelCount);

        foreach (var frame in frames)
        {
            if (frame.Width != width || frame.Height != height)
                throw new ArgumentException("All frames must be the same size.", nameof(frames));
            var paletteCount = BuildPalette(frame.Rgba, pixelCount * 4, histogram, colors, boxes, paletteR, paletteG, paletteB);
            Index(frame, paletteCount, paletteR, paletteG, paletteB, lookup, indices);

            w.Write([0x21, 0xF9, 0x04, 0x04]); // graphic control: dispose "do not dispose", no transparency
            w.Write(delay);
            w.Write((byte)0);
            w.Write((byte)0);

            w.Write((byte)0x2C);
            w.Write((ushort)0);
            w.Write((ushort)0);
            w.Write((ushort)width);
            w.Write((ushort)height);
            w.Write((byte)0x87); // local colour table, 256 entries
            for (var i = 0; i < 256; i++)
            {
                if (i < paletteCount)
                {
                    w.Write((byte)paletteR[i]);
                    w.Write((byte)paletteG[i]);
                    w.Write((byte)paletteB[i]);
                }
                else
                {
                    w.Write((byte)0);
                    w.Write((byte)0);
                    w.Write((byte)0);
                }
            }

            w.Write((byte)8); // LZW minimum code size
            var lzwLen = lzwState.Compress(indices);
            WriteSubBlocks(w, lzwState.Output, lzwLen);
        }

        w.Write((byte)0x3B);
        w.Flush();
        return output.ToArray();
    }

    private struct ColorBox
    {
        public int Start;
        public int Length;
        public int BestChannel;
        public long BestScore;
        public long TotalCount;
    }

    private static ColorBox MakeBox(int[] colors, int[] histogram, int start, int length)
    {
        var box = new ColorBox { Start = start, Length = length };
        if (length == 0)
            return box;

        int minR = 31, maxR = 0, minG = 31, maxG = 0, minB = 31, maxB = 0;
        long total = 0;
        var end = start + length;
        for (var i = start; i < end; i++)
        {
            var c = colors[i];
            var r = (c >> 10) & 31;
            var g = (c >> 5) & 31;
            var b = c & 31;
            if (r < minR) minR = r;
            if (r > maxR) maxR = r;
            if (g < minG) minG = g;
            if (g > maxG) maxG = g;
            if (b < minB) minB = b;
            if (b > maxB) maxB = b;
            total += histogram[c];
        }

        box.TotalCount = total;
        if (length >= 2)
        {
            var weight = (long)Math.Sqrt(total);
            long sR = (maxR - minR) * weight;
            long sG = (maxG - minG) * weight;
            long sB = (maxB - minB) * weight;
            if (sR >= sG && sR >= sB)
            {
                box.BestScore = sR;
                box.BestChannel = 10;
            }
            else if (sG >= sB)
            {
                box.BestScore = sG;
                box.BestChannel = 5;
            }
            else
            {
                box.BestScore = sB;
                box.BestChannel = 0;
            }
        }
        return box;
    }

    /// <summary>A median-cut palette over a 5-bit-per-channel histogram, writing RGB channels into flat arrays.</summary>
    private static int BuildPalette(
        byte[] rgba,
        int length,
        int[] histogram,
        int[] colors,
        ColorBox[] boxes,
        int[] paletteR,
        int[] paletteG,
        int[] paletteB)
    {
        Array.Clear(histogram, 0, 32768);
        for (var i = 0; i + 3 < length; i += 4)
            histogram[((rgba[i] >> 3) << 10) | ((rgba[i + 1] >> 3) << 5) | (rgba[i + 2] >> 3)]++;

        var unique = 0;
        for (var c = 0; c < 32768; c++)
        {
            if (histogram[c] > 0)
                colors[unique++] = c;
        }

        if (unique == 0)
        {
            paletteR[0] = 0;
            paletteG[0] = 0;
            paletteB[0] = 0;
            return 1;
        }

        var boxCount = 1;
        boxes[0] = MakeBox(colors, histogram, 0, unique);
        // Counting-sort scratch for 5-bit channel buckets (0..31): O(n) instead of O(n log n) Array.Sort!
        Span<int> bucketCounts = stackalloc int[32];
        Span<int> bucketOffsets = stackalloc int[32];
        var sortScratch = unique <= 4096 ? new int[unique] : new int[32768];

        while (boxCount < 256)
        {
            var best = -1;
            var bestScore = 0L;
            for (var b = 0; b < boxCount; b++)
            {
                if (boxes[b].BestScore > bestScore)
                {
                    bestScore = boxes[b].BestScore;
                    best = b;
                }
            }

            if (best < 0)
                break;

            var box = boxes[best];
            var channel = box.BestChannel;
            var start = box.Start;
            var len = box.Length;

            // Stable O(n) counting sort on the 5-bit channel value [0..31].
            bucketCounts.Clear();
            for (var i = 0; i < len; i++)
                bucketCounts[(colors[start + i] >> channel) & 31]++;
            var acc = 0;
            for (var v = 0; v < 32; v++)
            {
                bucketOffsets[v] = acc;
                acc += bucketCounts[v];
            }
            for (var i = 0; i < len; i++)
            {
                var c = colors[start + i];
                var v = (c >> channel) & 31;
                sortScratch[bucketOffsets[v]++] = c;
            }
            sortScratch.AsSpan(0, len).CopyTo(colors.AsSpan(start, len));

            var total = box.TotalCount;
            long running = 0;
            var split = 1;
            for (var i = 0; i < len - 1; i++)
            {
                running += histogram[colors[start + i]];
                if (running * 2 >= total) { split = i + 1; break; }
            }

            boxes[best] = MakeBox(colors, histogram, start, split);
            boxes[boxCount++] = MakeBox(colors, histogram, start + split, len - split);
        }

        var paletteCount = 0;
        for (var b = 0; b < boxCount; b++)
        {
            var box = boxes[b];
            if (box.Length == 0) continue;
            long r = 0, g = 0, bl = 0, n = 0;
            var end = box.Start + box.Length;
            for (var i = box.Start; i < end; i++)
            {
                var c = colors[i];
                var h = histogram[c];
                r += ((c >> 10) & 31) * h;
                g += ((c >> 5) & 31) * h;
                bl += (c & 31) * h;
                n += h;
            }

            n = Math.Max(1, n);
            var denom = 31 * n;
            paletteR[paletteCount] = (int)(r * 255 / denom);
            paletteG[paletteCount] = (int)(g * 255 / denom);
            paletteB[paletteCount] = (int)(bl * 255 / denom);
            paletteCount++;
        }

        if (paletteCount == 0)
        {
            paletteR[0] = 0;
            paletteG[0] = 0;
            paletteB[0] = 0;
            paletteCount = 1;
        }

        return paletteCount;
    }

    private static void Index(
        GifFrame frame,
        int paletteCount,
        int[] paletteR,
        int[] paletteG,
        int[] paletteB,
        short[] lookup,
        byte[] indices)
    {
        Array.Fill(lookup, (short)-1);
        var rgba = frame.Rgba;
        var width = frame.Width;
        var height = frame.Height;
        for (var y = 0; y < height; y++)
        {
            var rowPix = y * width;
            var bayerRow = (y & 3) * 4;
            for (var x = 0; x < width; x++)
            {
                var p = rowPix + x;
                var i = p * 4;
                var dither = (Bayer4[bayerRow + (x & 3)] >> 1) - 4; // about ±4 levels
                int r = rgba[i] + dither;
                if (r < 0) r = 0; else if (r > 255) r = 255;
                int g = rgba[i + 1] + dither;
                if (g < 0) g = 0; else if (g > 255) g = 255;
                int b = rgba[i + 2] + dither;
                if (b < 0) b = 0; else if (b > 255) b = 255;

                var key = ((r >> 3) << 10) | ((g >> 3) << 5) | (b >> 3);
                var mapped = lookup[key];
                if (mapped < 0)
                {
                    var qr = ((key >> 10) & 31) * 255 / 31;
                    var qg = ((key >> 5) & 31) * 255 / 31;
                    var qb = (key & 31) * 255 / 31;
                    var bestIndex = 0;
                    var bestDistance = int.MaxValue;
                    for (var pi = 0; pi < paletteCount; pi++)
                    {
                        int dr = paletteR[pi] - qr, dg = paletteG[pi] - qg, db = paletteB[pi] - qb;
                        var d = dr * dr * 3 + dg * dg * 4 + db * db * 2;
                        if (d < bestDistance) { bestDistance = d; bestIndex = pi; }
                    }
                    mapped = (short)bestIndex;
                    lookup[key] = mapped;
                }
                indices[p] = (byte)mapped;
            }
        }
    }

    /// <summary>GIF's variable-width LZW with 8-bit symbols, using a reusable open-addressed hash table.</summary>
    private sealed class LzwState
    {
        private const int TableSize = 8192;
        private const int TableMask = TableSize - 1;
        private readonly int[] keys = new int[TableSize];
        private readonly ushort[] vals = new ushort[TableSize];
        private readonly uint[] gens = new uint[TableSize];
        private uint gen;
        public byte[] Output;

        public LzwState(int pixelCount)
        {
            Output = new byte[Math.Max(1024, pixelCount / 2)];
        }

        public int Compress(byte[] indices)
        {
            const int clear = 256, end = 257;
            var outBuf = Output;
            var outLen = 0;
            var codeSize = 9;
            var next = 258;
            var bitBuffer = 0;
            var bitCount = 0;

            void EnsureCapacity(int extra)
            {
                if (outLen + extra <= outBuf.Length) return;
                Array.Resize(ref outBuf, Math.Max(outBuf.Length * 2, outLen + extra));
                Output = outBuf;
            }

            void Emit(int code)
            {
                bitBuffer |= code << bitCount;
                bitCount += codeSize;
                if (bitCount >= 8)
                {
                    EnsureCapacity(4);
                    while (bitCount >= 8)
                    {
                        outBuf[outLen++] = (byte)bitBuffer;
                        bitBuffer >>= 8;
                        bitCount -= 8;
                    }
                }
            }

            void ResetTable()
            {
                gen++;
                if (gen == 0)
                {
                    Array.Clear(gens);
                    gen = 1;
                }
            }

            ResetTable();
            Emit(clear);
            if (indices.Length == 0)
            {
                Emit(end);
                if (bitCount > 0) { EnsureCapacity(1); outBuf[outLen++] = (byte)bitBuffer; }
                return outLen;
            }

            var currentGen = gen;
            var prefix = (int)indices[0];
            for (var i = 1; i < indices.Length; i++)
            {
                var k = indices[i];
                var key = (prefix << 8) | k;
                var slot = (key * 2654435761u >> 19) & TableMask;
                var found = false;
                while (gens[slot] == currentGen)
                {
                    if (keys[slot] == key)
                    {
                        prefix = vals[slot];
                        found = true;
                        break;
                    }
                    slot = (slot + 1) & TableMask;
                }
                if (found)
                    continue;

                Emit(prefix);
                if (next < 4096)
                {
                    keys[slot] = key;
                    vals[slot] = (ushort)next++;
                    gens[slot] = currentGen;
                    if (next > (1 << codeSize) && codeSize < 12)
                        codeSize++;
                }
                else
                {
                    Emit(clear);
                    ResetTable();
                    currentGen = gen;
                    next = 258;
                    codeSize = 9;
                }

                prefix = k;
            }

            Emit(prefix);
            Emit(end);
            if (bitCount > 0)
            {
                EnsureCapacity(1);
                outBuf[outLen++] = (byte)bitBuffer;
            }
            return outLen;
        }
    }

    private static void WriteSubBlocks(BinaryWriter w, byte[] data, int length)
    {
        for (var i = 0; i < length; i += 255)
        {
            var n = Math.Min(255, length - i);
            w.Write((byte)n);
            w.Write(data, i, n);
        }

        w.Write((byte)0);
    }
}
