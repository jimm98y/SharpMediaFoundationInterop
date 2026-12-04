using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SharpMediaFoundationInterop.WPF
{
    /// <summary>
    /// A video control that draws each frame into a bitmap: copied in on the UI thread, then uploaded and converted for the
    /// GPU by WPF's render thread. It takes frames of any source as they are; see <see cref="GpuMediaControl"/> for the
    /// way through Direct3D. Of a stereo video it shows both eyes as the frame has them, or one eye's picture alone - see
    /// <see cref="MediaControlBase.EyeView"/>; a spherical video it shows flat, as <see cref="GpuMediaControl"/> does not.
    /// </summary>
    public class MediaControl : MediaControlBase
    {
        private volatile WriteableBitmap _canvas;
        private Image _image;

        // what of the frame the bitmap is of: the whole picture, or one eye's
        private Int32Rect _sourceRect;

        protected override bool HasSurface => _canvas != null;

        protected override bool CreateSurface(Image image, VideoInfo videoInfo)
        {
            _image = image;
            CreateCanvas(videoInfo, new Int32Rect(0, 0, (int)videoInfo.ShownWidth, (int)videoInfo.ShownHeight));
            return true;
        }

        private void CreateCanvas(VideoInfo videoInfo, Int32Rect sourceRect)
        {
            var canvas = new WriteableBitmap(
                sourceRect.Width,
                sourceRect.Height,
                96,
                96,
                videoInfo.PixelFormat == PixelFormat.BGRA32 ? PixelFormats.Bgra32 : PixelFormats.Bgr24,
                null);
            _image.Source = canvas;
            _sourceRect = sourceRect;
            _canvas = canvas;
        }

        protected override void ReleaseSurface()
        {
            _locked = false;
            _canvas = null;
        }

        // whether BeginPresent holds the bitmap's lock, for Present
        private bool _locked;

        /// <summary>
        /// A live frame is not waited with for WPF's render thread to have taken the one before it: of a wall of players
        /// that thread is behind, and waiting for it at each of them is most of what the UI's thread would do. The frame
        /// stays queued, and it - or a newer one due by then - is shown at the next pass.
        /// </summary>
        private protected override bool BeginPresent()
        {
            var canvas = _canvas;
            if (canvas == null || !IsLivePlaying)
                return true;
            if (!canvas.TryLock(new Duration(System.TimeSpan.Zero)))
                return false;
            _locked = true;
            return true;
        }

        private protected override void CancelPresent()
        {
            if (_locked)
            {
                _locked = false;
                _canvas.Unlock();
            }
        }

        protected override void Present(object frame, VideoInfo videoInfo)
        {
            if (_canvas == null || frame is not byte[] bytes)
                return;

            // the whole picture, or one eye's: the bitmap made again of that size, where it was of the other
            var view = GetView(videoInfo);
            var rect = new Int32Rect(0, 0, (int)videoInfo.ShownWidth, (int)videoInfo.ShownHeight);
            if (view.IsOneEye)
            {
                var (x, y, width, height) = view.EyeRect(videoInfo, view.Eye == EyeView.Right);
                rect = new Int32Rect((int)x, (int)y, (int)width, (int)height);
            }
            if (!rect.Equals(_sourceRect))
            {
                CancelPresent(); // the lock is of the bitmap that goes
                CreateCanvas(videoInfo, rect);
            }

            var canvas = _canvas;
            int bytesPerPixel = videoInfo.PixelFormat == PixelFormat.BGRA32 ? 4 : 3;
            int frameStride = (int)videoInfo.ShownWidth * bytesPerPixel;
            int rowBytes = rect.Width * bytesPerPixel;

            // locked by BeginPresent, of a live frame; any other is waited with: it is what was sought to
            if (_locked)
                _locked = false; // BeginPresent's
            else
                canvas.Lock();
            if (rowBytes == frameStride && canvas.BackBufferStride == frameStride)
            {
                // the whole width: the rows at once
                Marshal.Copy(bytes, rect.Y * frameStride, canvas.BackBuffer, frameStride * rect.Height);
            }
            else
            {
                for (int row = 0; row < rect.Height; row++)
                {
                    Marshal.Copy(bytes, (rect.Y + row) * frameStride + rect.X * bytesPerPixel,
                        canvas.BackBuffer + row * canvas.BackBufferStride, rowBytes);
                }
            }
            canvas.AddDirtyRect(new Int32Rect(0, 0, rect.Width, rect.Height));
            canvas.Unlock();
        }
    }
}
