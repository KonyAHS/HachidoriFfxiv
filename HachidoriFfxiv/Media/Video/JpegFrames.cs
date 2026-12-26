namespace HachidoriFfxiv.Media;

/// <summary>
/// Compresses animation frames with the JPEG codec Windows and Wine already ship (WIC), so frames waiting
/// for a clip take about a sixteenth of their raw size. FFmpeg reads the same JPEGs without decoding them here.
/// </summary>
internal static unsafe class JpegFrames
{
    /// <summary>Share of a raw frame's four bytes per pixel that a quality 90 frame of FFXIV typically needs.</summary>
    public const double TypicalBytesPerPixel = 0.3;

    private const int DefaultQuality = 90;
    private const uint ClsctxInprocServer = 1, EncoderNoCache = 2, DecodeOnDemand = 0, StreamSeekSet = 0, StreamSeekEnd = 2;
    private const ushort VtR4 = 4;
    private static readonly Guid ClsidFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a"), IidFactory = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70"),
        JpegContainer = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057"), Bgr24 = new("6fddc324-4e03-4bfe-b185-3d77768dc90c"),
        Bgr32 = new("6fddc324-4e03-4bfe-b185-3d77768dc90e"), Rgb32 = new("d98c6b95-3efe-47d6-bb25-eb1748ab0cf1"), Rgba32 = new("f5c7ad2d-6a8d-43dd-a7a8-a29935261ae9");

    private static volatile bool unavailable;

    [StructLayout(LayoutKind.Sequential)]
    private struct PropBag2 { public uint Type; public ushort Vt, CfType; public uint Hint; public char* Name; public Guid Clsid; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct Variant { [FieldOffset(0)] public ushort Vt; [FieldOffset(8)] public float R4; }

    /// <summary>Encodes 32-bit pixels, or returns null when this system has no working codec; the caller then keeps raw pixels.</summary>
    public static byte[]? TryEncode(byte[] pixels, int width, int height, int stride, bool bgra, int quality = DefaultQuality)
    {
        if (unavailable) return null;
        try { return Encode(pixels, width, height, stride, bgra, quality); }
        catch (Exception ex)
        {
            unavailable = true;
            DiagnosticLog.Write("media", $"JPEG frame compression is unavailable ({ex.Message}); clips keep raw frames in memory.", DiagLevel.Warn);
            return null;
        }
    }

    private static byte[] Encode(byte[] pixels, int width, int height, int stride, bool bgra, int quality)
    {
        if (width <= 0 || height <= 0 || stride < width * 4 || pixels.Length < checked((long)(height - 1) * stride + width * 4)) throw new ArgumentException("Frame buffer is smaller than its dimensions.", nameof(pixels));
        nint factory = 0, bitmap = 0, converter = 0, stream = 0, encoder = 0, frame = 0, options = 0;
        try
        {
            factory = CreateFactory();
            Guid source = bgra ? Bgr32 : Rgb32, target = Bgr24, container = JpegContainer;
            fixed (byte* data = pixels)
            {
                Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, Guid*, uint, uint, byte*, nint*, int>)Slot(factory, 20))(factory, (uint)width, (uint)height, &source, (uint)stride, (uint)pixels.Length, data, &bitmap), "CreateBitmapFromMemory");
            }
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(factory, 10))(factory, &converter), "CreateFormatConverter");
            Check(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, uint, nint, double, uint, int>)Slot(converter, 8))(converter, bitmap, &target, 0, 0, 0, 0), "ConvertFormat");
            stream = SHCreateMemStream(null, 0);
            if (stream == 0) throw new OutOfMemoryException("SHCreateMemStream");
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, nint*, int>)Slot(factory, 8))(factory, &container, null, &encoder), "CreateEncoder");
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)Slot(encoder, 3))(encoder, stream, EncoderNoCache), "Encoder.Initialize");
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, nint*, int>)Slot(encoder, 10))(encoder, &frame, &options), "CreateNewFrame");
            if (options != 0)
                fixed (char* name = "ImageQuality")
                {
                    var (option, value) = (new PropBag2 { Name = name }, new Variant { Vt = VtR4, R4 = Math.Clamp(quality, 30, 100) / 100f });
                    Check(((delegate* unmanaged[Stdcall]<nint, uint, PropBag2*, Variant*, int>)Slot(options, 4))(options, 1, &option, &value), "ImageQuality");
                }
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(frame, 3))(frame, options), "Frame.Initialize");
            Check(((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Slot(frame, 4))(frame, (uint)width, (uint)height), "SetSize");
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, int>)Slot(frame, 6))(frame, &target), "SetPixelFormat");
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)Slot(frame, 11))(frame, converter, 0), "WriteSource");
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(frame, 12))(frame), "Frame.Commit");
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(encoder, 11))(encoder), "Encoder.Commit");
            return ReadAll(stream);
        }
        finally { Release(options); Release(frame); Release(encoder); Release(stream); Release(converter); Release(bitmap); Release(factory); }
    }

    /// <summary>Decodes one frame to tightly packed RGBA, for the built-in GIF encoder.</summary>
    public static byte[] Decode(byte[] jpeg, int width, int height)
    {
        nint factory = 0, stream = 0, decoder = 0, frame = 0, converter = 0;
        try
        {
            factory = CreateFactory();
            fixed (byte* data = jpeg) stream = SHCreateMemStream(data, (uint)jpeg.Length);
            if (stream == 0) throw new OutOfMemoryException("SHCreateMemStream");
            Check(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, uint, nint*, int>)Slot(factory, 4))(factory, stream, null, DecodeOnDemand, &decoder), "CreateDecoderFromStream");
            Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(decoder, 13))(decoder, 0, &frame), "GetFrame");
            uint w, h;
            Check(((delegate* unmanaged[Stdcall]<nint, uint*, uint*, int>)Slot(frame, 3))(frame, &w, &h), "GetSize");
            if (w != width || h != height) throw new InvalidDataException($"The frame is {w}x{h}, not {width}x{height}.");
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(factory, 10))(factory, &converter), "CreateFormatConverter");
            var target = Rgba32;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, uint, nint, double, uint, int>)Slot(converter, 8))(converter, frame, &target, 0, 0, 0, 0), "ConvertFormat");
            var rgba = new byte[checked(width * height * 4)];
            fixed (byte* data = rgba) Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, byte*, int>)Slot(converter, 7))(converter, 0, (uint)width * 4, (uint)rgba.Length, data), "CopyPixels");
            return rgba;
        }
        finally { Release(converter); Release(frame); Release(decoder); Release(stream); Release(factory); }
    }

    private static nint CreateFactory()
    {
        Guid clsid = ClsidFactory, iid = IidFactory;
        nint factory;
        Check(CoCreateInstance(&clsid, 0, ClsctxInprocServer, &iid, &factory), "CoCreateInstance");
        return factory;
    }

    private static byte[] ReadAll(nint stream)
    {
        ulong length;
        Check(((delegate* unmanaged[Stdcall]<nint, long, uint, ulong*, int>)Slot(stream, 5))(stream, 0, StreamSeekEnd, &length), "Seek");
        Check(((delegate* unmanaged[Stdcall]<nint, long, uint, ulong*, int>)Slot(stream, 5))(stream, 0, StreamSeekSet, null), "Seek");
        var bytes = new byte[checked((int)length)];
        uint read;
        fixed (byte* data = bytes) Check(((delegate* unmanaged[Stdcall]<nint, byte*, uint, uint*, int>)Slot(stream, 3))(stream, data, (uint)bytes.Length, &read), "Read");
        return read == bytes.Length && read > 0 ? bytes : throw new InvalidDataException("The encoded frame is incomplete.");
    }

    private static nint Slot(nint com, int index) => (*(nint**)com)[index];
    private static void Check(int hr, string step) { if (hr < 0) throw new InvalidOperationException($"{step} failed (0x{hr:X8})"); }
    private static void Release(nint com) { if (com != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(com, 2))(com); }

    [DllImport("ole32.dll")] private static extern int CoCreateInstance(Guid* clsid, nint outer, uint context, Guid* iid, nint* result);
    [DllImport("shlwapi.dll")] private static extern nint SHCreateMemStream(byte* initial, uint length);
}
