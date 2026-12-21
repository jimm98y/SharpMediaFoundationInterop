using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using static SharpMediaFoundationInterop.Utils.AppleNative;

namespace SharpMediaFoundationInterop.Codecs
{
    /// <summary>
    /// A frame of VideoToolbox's, as it decoded it: the pixel buffer, which the decoder's pool waits for while it is held,
    /// and where the device opened it, the texture of its IOSurface - see <see cref="VideoToolboxDecoder.GpuDevice"/>.
    /// </summary>
    [SupportedOSPlatform("macos11.0")]
    [SupportedOSPlatform("ios14.0")]
    internal sealed class VideoToolboxFrame : DecodedFrame
    {
        private readonly VideoToolboxDecoder _decoder;
        private IntPtr _pixelBuffer;
        private IntPtr _texture;

        /// <summary>The frame of <paramref name="pixelBuffer"/> and its <paramref name="texture"/>, both of whose references it takes.</summary>
        public VideoToolboxFrame(VideoToolboxDecoder decoder, IntPtr pixelBuffer, IntPtr texture)
        {
            _decoder = decoder;
            _pixelBuffer = pixelBuffer;
            _texture = texture;
        }

        public override bool IsOnGpu => _texture != IntPtr.Zero;

        public override IntPtr Texture => _texture;

        public override int TextureIndex => 0;

        private protected override bool CopyToCore(byte[] buffer, out uint length) => _decoder.CopyFrame(_pixelBuffer, buffer, out length);

        private protected override void Release(bool disposing)
        {
            IntPtr texture = Interlocked.Exchange(ref _texture, IntPtr.Zero);
            if (texture != IntPtr.Zero)
                Marshal.Release(texture);
            IntPtr pixelBuffer = Interlocked.Exchange(ref _pixelBuffer, IntPtr.Zero);
            if (pixelBuffer != IntPtr.Zero)
                CFRelease(pixelBuffer);
        }
    }
}
