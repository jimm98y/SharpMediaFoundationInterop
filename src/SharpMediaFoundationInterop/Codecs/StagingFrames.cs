// of the other platforms' decoders alone, of .NET's of 8 and later (function pointers of the platform's convention)
#if NET
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace SharpMediaFoundationInterop.Codecs
{
    /// <summary>
    /// Frames a decoder has in the CPU's memory, written straight into textures of a device of the caller's - see
    /// <see cref="IGpuVideoTransform.GpuDevice"/> - rather than into a buffer of the caller's: NV12 staging textures, each
    /// mapped for writing while the decoder copies its frame into it, and handed out as a frame on the GPU, which the
    /// caller copies into a texture of its own there. Of a decoder whose frames are of the CPU's memory: what it would have
    /// copied into the caller's buffer it copies into the texture, and the caller copies nothing more on the CPU.
    /// <para>
    /// Through <c>ID3D11Device</c>'s and <c>ID3D11DeviceContext</c>'s vtables, of no type of Direct3D's. A slot is the
    /// decoder's again when its frame is disposed of; where none is free, or the device makes or maps none, the decoder
    /// keeps its frame in the CPU's memory.
    /// </para>
    /// </summary>
    internal sealed unsafe class StagingFrames : IDisposable
    {
        /// <summary>The most textures made: frames decoded ahead, held back to be reordered, and one being copied.</summary>
        private const int MaxSlots = 8;

        // ID3D11Device's and ID3D11DeviceContext's vtable slots
        private const int CreateTexture2DSlot = 5;
        private const int GetImmediateContextSlot = 40;
        private const int MapSlot = 14;
        private const int UnmapSlot = 15;

        private const uint DXGI_FORMAT_NV12 = 103;
        private const uint D3D11_USAGE_STAGING = 3;
        private const uint D3D11_CPU_ACCESS_WRITE = 0x10000;
        private const uint D3D11_MAP_WRITE = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_TEXTURE2D_DESC
        {
            public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CPUAccessFlags, MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11_MAPPED_SUBRESOURCE
        {
            public byte* Data;
            public uint RowPitch;
            public uint DepthPitch;
        }

        private readonly object _lock = new object();
        private readonly IntPtr _device;
        private readonly List<IntPtr> _textures = new List<IntPtr>();
        private readonly List<bool> _busy = new List<bool>();
        private IntPtr _context;
        private bool _refused;
        private bool _disposed;

        /// <summary>Textures of <paramref name="device"/>, an <c>ID3D11Device</c> pointer, of <paramref name="width"/> by <paramref name="height"/>, both even.</summary>
        public StagingFrames(IntPtr device, uint width, uint height)
        {
            _device = device;
            Marshal.AddRef(device);
            Width = width;
            Height = height;
        }

        public uint Width { get; }
        public uint Height { get; }

        private static IntPtr Fn(IntPtr self, int slot) => (*(IntPtr**)self)[slot];

        /// <summary>
        /// A free texture mapped for writing: the luma rows at <paramref name="data"/>, <paramref name="pitch"/> bytes apart,
        /// then the chroma rows, interleaved, at <c>data + pitch * Height</c>. -1 where there is none - to be written into
        /// the CPU's memory after all. <see cref="End"/> unmaps it.
        /// </summary>
        public int Begin(out byte* data, out int pitch)
        {
            data = null;
            pitch = 0;
            lock (_lock)
            {
                if (_disposed || _refused)
                    return -1;
                int slot = _busy.IndexOf(false);
                if (slot < 0)
                {
                    if (_textures.Count >= MaxSlots || !Create(out IntPtr texture))
                        return -1;
                    _textures.Add(texture);
                    _busy.Add(false);
                    slot = _textures.Count - 1;
                }
                if (_context == IntPtr.Zero)
                {
                    IntPtr context;
                    ((delegate* unmanaged<IntPtr, IntPtr*, void>)Fn(_device, GetImmediateContextSlot))(_device, &context);
                    _context = context;
                }
                D3D11_MAPPED_SUBRESOURCE mapped;
                int hr = ((delegate* unmanaged<IntPtr, IntPtr, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)Fn(_context, MapSlot))(
                    _context, _textures[slot], 0, D3D11_MAP_WRITE, 0, &mapped);
                if (hr < 0 || mapped.Data == null)
                {
                    Refuse($"maps none of them (0x{hr:x8})");
                    return -1;
                }
                _busy[slot] = true;
                data = mapped.Data;
                pitch = (int)mapped.RowPitch;
                return slot;
            }
        }

        /// <summary>The texture written: unmapped, and handed out as a frame that gives it back when it is disposed of.</summary>
        public DecodedFrame End(int slot)
        {
            Unmap(slot);
            return new StagingFrame(this, slot);
        }

        /// <summary>The texture not written after all: unmapped and free again.</summary>
        public void Cancel(int slot)
        {
            Unmap(slot);
            Free(slot);
        }

        private void Unmap(int slot)
        {
            lock (_lock)
                ((delegate* unmanaged<IntPtr, IntPtr, uint, void>)Fn(_context, UnmapSlot))(_context, _textures[slot], 0);
        }

        private void Free(int slot)
        {
            lock (_lock)
            {
                if (slot < _busy.Count)
                    _busy[slot] = false;
            }
        }

        private IntPtr TextureOf(int slot)
        {
            lock (_lock)
                return _disposed ? IntPtr.Zero : _textures[slot];
        }

        private bool Create(out IntPtr texture)
        {
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = Width,
                Height = Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT_NV12,
                SampleCount = 1,
                Usage = D3D11_USAGE_STAGING,
                CPUAccessFlags = D3D11_CPU_ACCESS_WRITE,
            };
            IntPtr made = IntPtr.Zero;
            int hr = ((delegate* unmanaged<IntPtr, D3D11_TEXTURE2D_DESC*, void*, IntPtr*, int>)Fn(_device, CreateTexture2DSlot))(_device, &desc, null, &made);
            texture = made;
            if (hr >= 0 && made != IntPtr.Zero)
                return true;
            Refuse($"makes no NV12 staging texture of {Width}x{Height} (0x{hr:x8})");
            return false;
        }

        private void Refuse(string why)
        {
            _refused = true;
            if (Log.InfoEnabled)
                Log.Info($"The device {why}: the frames are copied into the CPU's memory");
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                // (a frame still held lets go of its texture's reference of its own)
                foreach (IntPtr texture in _textures)
                    Marshal.Release(texture);
                _textures.Clear();
                if (_context != IntPtr.Zero)
                    Marshal.Release(_context);
                _context = IntPtr.Zero;
                Marshal.Release(_device);
            }
        }

        /// <summary>A frame in a staging texture of the ring's, which is free again when the frame is disposed of.</summary>
        private sealed class StagingFrame : DecodedFrame
        {
            private readonly StagingFrames _frames;
            private readonly int _slot;
            private IntPtr _texture;

            public StagingFrame(StagingFrames frames, int slot)
            {
                _frames = frames;
                _slot = slot;
                _texture = frames.TextureOf(slot);
                if (_texture != IntPtr.Zero)
                    Marshal.AddRef(_texture);
            }

            public override bool IsOnGpu => _texture != IntPtr.Zero;

            public override IntPtr Texture => _texture;

            public override int TextureIndex => 0;

            // (handed out on the GPU alone: a caller that wants it in its buffer has it from a decoder without a device)
            private protected override bool CopyToCore(byte[] buffer, out uint length)
            {
                length = 0;
                return false;
            }

            private protected override void Release(bool disposing)
            {
                IntPtr texture = Interlocked.Exchange(ref _texture, IntPtr.Zero);
                if (texture == IntPtr.Zero)
                    return;
                Marshal.Release(texture);
                _frames.Free(_slot);
            }
        }
    }
}
#endif
