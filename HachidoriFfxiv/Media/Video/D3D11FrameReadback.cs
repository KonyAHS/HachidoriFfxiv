using Dalamud.Interface.Textures.TextureWraps;

namespace HachidoriFfxiv.Media;

/// <summary>
/// Non-blocking pipelined D3D11 staging readback ring for <see cref="GameFrames"/>.
/// Issues asynchronous GPU CopyResource on one Draw frame and polls Map(D3D11_MAP_FLAG_DO_NOT_WAIT)
/// two frames later so FFXIV's render thread never stalls waiting for the GPU pipeline to drain.
/// </summary>
internal sealed unsafe class D3D11FrameReadback : IDisposable
{
    private const int SlotCount = 3, MinFrameDelay = 2;
    private const uint D3D11UsageStaging = 3, D3D11CpuAccessRead = 0x20000, D3D11MapRead = 1, D3D11MapFlagDoNotWait = 0x100000;
    private const int DxgiErrorWasStillDrawing = unchecked((int)0x887A000A);
    private static readonly Guid IidID3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    [StructLayout(LayoutKind.Sequential)]
    private struct Texture2DDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public uint SampleCount, SampleQuality;
        public uint Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MappedSubresource { public nint Data; public uint RowPitch, DepthPitch; }

    private struct Slot
    {
        public nint Staging;
        public int Width, Height, Format, SubmittedFrame;
        public long CaptureTicks;
        public bool InFlight;
    }

    public readonly record struct ReadyFrame(byte[] Data, int Width, int Height, int DxgiFormat, long CaptureTicks);

    private readonly object gate = new();
    private readonly Slot[] slots = new Slot[SlotCount];
    private nint device;
    private int inFlightCount, consecutiveErrors;
    private bool disabled, disposed;

    public bool Available => !disabled && !disposed;
    public bool HasInFlight => Volatile.Read(ref inFlightCount) > 0;
    public bool HasFreeSlot => !disabled && !disposed && Volatile.Read(ref inFlightCount) < SlotCount;

    public bool TryEnqueueCopy(IDalamudTextureWrap wrap, long captureTicks, int currentFrame)
    {
        if (disabled || disposed) return false;
        var srv = (nint)wrap.Handle.Handle;
        if (srv == 0) return false;

        nint res = 0, srcTex = 0, dev = 0, ctx = 0;
        try
        {
            // ID3D11View::GetResource (vtable slot 7)
            ((delegate* unmanaged[Stdcall]<nint, nint*, void>)(*(nint**)srv)[7])(srv, &res);
            if (res == 0) return false;

            // IUnknown::QueryInterface (vtable slot 0) for ID3D11Texture2D
            var iid = IidID3D11Texture2D;
            var qiHr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)res)[0])(res, &iid, &srcTex);
            if (qiHr != 0 || srcTex == 0) return false;

            // ID3D11Texture2D::GetDesc (vtable slot 10)
            Texture2DDesc desc;
            ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, void>)(*(nint**)srcTex)[10])(srcTex, &desc);
            if (desc.Width == 0 || desc.Height == 0 || desc.SampleCount > 1 || !IsSupportedFormat(desc.Format)) return false;

            // ID3D11DeviceChild::GetDevice (vtable slot 3) & ID3D11Device::GetImmediateContext (vtable slot 40)
            ((delegate* unmanaged[Stdcall]<nint, nint*, void>)(*(nint**)srcTex)[3])(srcTex, &dev);
            if (dev == 0) return false;
            ((delegate* unmanaged[Stdcall]<nint, nint*, void>)(*(nint**)dev)[40])(dev, &ctx);
            if (ctx == 0) return false;

            lock (gate)
            {
                if (disposed || disabled) return false;
                if (device != dev)
                {
                    ReleaseComResourcesLocked();
                    device = dev;
                    dev = 0; // ownership transferred to cached device field
                }

                var slotIdx = -1;
                for (var i = 0; i < slots.Length; i++) if (!slots[i].InFlight) { slotIdx = i; break; }
                if (slotIdx < 0) return true; // All slots busy; drop frame instead of stalling.

                ref var slot = ref slots[slotIdx];
                if (slot.Staging == 0 || slot.Width != (int)desc.Width || slot.Height != (int)desc.Height || slot.Format != (int)desc.Format)
                {
                    ReleaseCom(ref slot.Staging);
                    var stagingDesc = new Texture2DDesc
                    {
                        Width = desc.Width, Height = desc.Height, MipLevels = 1, ArraySize = 1, Format = desc.Format,
                        SampleCount = 1, SampleQuality = 0, Usage = D3D11UsageStaging, BindFlags = 0,
                        CpuAccessFlags = D3D11CpuAccessRead, MiscFlags = 0,
                    };
                    // ID3D11Device::CreateTexture2D (vtable slot 5)
                    nint created = 0;
                    var hr = ((delegate* unmanaged[Stdcall]<nint, Texture2DDesc*, nint, nint*, int>)(*(nint**)device)[5])(device, &stagingDesc, 0, &created);
                    if (hr != 0 || created == 0) { RecordErrorLocked($"CreateTexture2D failed (0x{hr:X8})"); return false; }
                    (slot.Staging, slot.Width, slot.Height, slot.Format) = (created, (int)desc.Width, (int)desc.Height, (int)desc.Format);
                }

                // ID3D11DeviceContext::CopyResource (vtable slot 47) — async GPU copy, no CPU-GPU sync.
                ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)(*(nint**)ctx)[47])(ctx, slot.Staging, srcTex);
                slot.CaptureTicks = captureTicks;
                slot.SubmittedFrame = currentFrame;
                slot.InFlight = true;
                Interlocked.Increment(ref inFlightCount);
                consecutiveErrors = 0;
                return true;
            }
        }
        catch (Exception ex)
        {
            lock (gate) RecordErrorLocked($"TryEnqueueCopy threw {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        finally
        {
            ReleaseCom(ref ctx);
            ReleaseCom(ref dev);
            ReleaseCom(ref srcTex);
            ReleaseCom(ref res);
        }
    }

    public bool TryPollReady(int currentFrame, FrameBufferPool pool, out ReadyFrame frame)
    {
        frame = default;
        if (disabled || disposed || Volatile.Read(ref inFlightCount) <= 0) return false;

        nint ctx = 0;
        lock (gate)
        {
            if (disposed || disabled || device == 0 || inFlightCount <= 0) return false;
            var bestIdx = -1;
            var oldestTicks = long.MaxValue;
            for (var i = 0; i < slots.Length; i++)
            {
                if (!slots[i].InFlight || currentFrame - slots[i].SubmittedFrame < MinFrameDelay) continue;
                if (slots[i].CaptureTicks < oldestTicks) { oldestTicks = slots[i].CaptureTicks; bestIdx = i; }
            }
            if (bestIdx < 0) return false;

            ref var slot = ref slots[bestIdx];
            try
            {
                ((delegate* unmanaged[Stdcall]<nint, nint*, void>)(*(nint**)device)[40])(device, &ctx);
                if (ctx == 0) return false;

                // ID3D11DeviceContext::Map (vtable slot 14) with D3D11_MAP_FLAG_DO_NOT_WAIT.
                MappedSubresource mapped;
                var hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedSubresource*, int>)(*(nint**)ctx)[14])(
                    ctx, slot.Staging, 0, D3D11MapRead, D3D11MapFlagDoNotWait, &mapped);
                if (hr == DxgiErrorWasStillDrawing) return false;
                if (hr != 0 || mapped.Data == 0)
                {
                    slot.InFlight = false;
                    Interlocked.Decrement(ref inFlightCount);
                    RecordErrorLocked($"Map(DO_NOT_WAIT) failed (0x{hr:X8})");
                    return false;
                }

                try
                {
                    var rowBytes = checked(slot.Width * 4);
                    var totalBytes = checked(rowBytes * slot.Height);
                    var dest = pool.Rent(totalBytes);
                    fixed (byte* dstPtr = dest)
                    {
                        var srcPtr = (byte*)mapped.Data;
                        if (mapped.RowPitch == (uint)rowBytes) Buffer.MemoryCopy(srcPtr, dstPtr, totalBytes, totalBytes);
                        else
                            for (var y = 0; y < slot.Height; y++)
                                Buffer.MemoryCopy(srcPtr + (nuint)y * mapped.RowPitch, dstPtr + (nuint)(y * rowBytes), rowBytes, rowBytes);
                    }
                    frame = new ReadyFrame(dest, slot.Width, slot.Height, slot.Format, slot.CaptureTicks);
                    consecutiveErrors = 0;
                    return true;
                }
                finally
                {
                    // ID3D11DeviceContext::Unmap (vtable slot 15)
                    ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)(*(nint**)ctx)[15])(ctx, slot.Staging, 0);
                    slot.InFlight = false;
                    Interlocked.Decrement(ref inFlightCount);
                }
            }
            catch (Exception ex)
            {
                slot.InFlight = false;
                Interlocked.Decrement(ref inFlightCount);
                RecordErrorLocked($"TryPollReady threw {ex.GetType().Name}: {ex.Message}");
                return false;
            }
            finally { ReleaseCom(ref ctx); }
        }
    }

    public void Reset()
    {
        lock (gate) ReleaseComResourcesLocked();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            ReleaseComResourcesLocked();
        }
    }

    private void RecordErrorLocked(string detail)
    {
        if (++consecutiveErrors >= 3)
        {
            disabled = true;
            ReleaseComResourcesLocked();
            DiagnosticLog.Write("media", $"Disabled pipelined D3D11 readback ({detail}); falling back to Dalamud TextureReadback.", DiagLevel.Warn);
        }
    }

    private void ReleaseComResourcesLocked()
    {
        for (var i = 0; i < slots.Length; i++)
        {
            ReleaseCom(ref slots[i].Staging);
            slots[i] = default;
        }
        Interlocked.Exchange(ref inFlightCount, 0);
        ReleaseCom(ref device);
    }

    private static bool IsSupportedFormat(uint fmt) => fmt is 28 or 29 or 87 or 88 or 91 or 93;

    private static void ReleaseCom(ref nint ptr)
    {
        if (ptr == 0) return;
        var p = ptr; ptr = 0;
        try { ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)p)[2])(p); } catch { }
    }
}
