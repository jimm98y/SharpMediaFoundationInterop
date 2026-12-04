using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.Graphics.Dxgi.Common;

namespace SharpMediaFoundationInterop.WPF
{
    /// <summary>
    /// One D3DImage of many controls' pictures, each in a place of its own of one texture. A D3DImage of each control costs
    /// WPF a copy and a wait for the GPU of each, every frame, and the UI's thread a wait for each of those: a wall of
    /// small pictures spends its time waiting. Here every control draws its frame into its own texture as ever, and once
    /// all of a tick have, those drawn are copied into the one texture and shown by WPF at once: one lock, one wait.
    /// </summary>
    /// <remarks>
    /// Of the UI's thread alone, and of one screen: WPF shows a surface on a screen of that screen's adapter - see
    /// <see cref="D3D9SharedSurface"/>. The texture is as wide as it is made, and grows taller as places are taken, up to
    /// <see cref="MaxHeight"/>: a control that finds no place shows a D3DImage of its own.
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Direct3D 11 wherever this runs")]
    internal sealed unsafe class SharedD3DImage
    {
        private const uint Width = 4096;
        private const uint FirstHeight = 1024;
        private const uint MaxHeight = 8192;

        /// <summary>The pixels left between places: what a picture scaled is not to take of its neighbors.</summary>
        private const uint Gap = 2;

        [ThreadStatic]
        private static Dictionary<IntPtr, SharedD3DImage> t_ofMonitor;

        /// <summary>A control's place: what it shows, and where its frames are copied to.</summary>
        internal sealed class Place
        {
            internal SharedD3DImage Owner;
            internal uint X, Y, Width, Height;
            internal ID3D11Texture2D Source;
            internal bool Drawn;

            /// <summary>The place's part of the picture, as an image of its size.</summary>
            public ImageSource Image { get; internal set; }

            /// <summary>The control's texture has a new frame: shown once every control of this tick has drawn.</summary>
            public void Draw()
            {
                Drawn = true;
                Owner._drawn = true;
            }

            public void Release() => Owner?.Release(this);
        }

        // a row of places of one height, filled from the left
        private sealed class Shelf
        {
            public uint Y, Height, Used;
        }

        private readonly IntPtr _monitor;
        private readonly Direct3DDevice _device = new Direct3DDevice();
        private readonly D3DImage _d3dImage = new D3DImage();
        private readonly List<Place> _places = new List<Place>();
        private readonly List<Place> _free = new List<Place>();
        private readonly List<Shelf> _shelves = new List<Shelf>();
        private ID3D11Texture2D _texture;
        private ID3D11Query _done;
        private D3D9SharedSurface _surface;
        private uint _height;
        private bool _drawn;

        /// <summary>
        /// A place of the size of <paramref name="sharedHandle"/>'s texture - another device's, shared - on the screen of
        /// <paramref name="monitor"/>; null where there is no room for it.
        /// </summary>
        public static Place TryTake(IntPtr monitor, IntPtr sharedHandle, uint width, uint height)
        {
            if (width + 2 * Gap > Width || height + 2 * Gap > MaxHeight)
                return null;
            var all = t_ofMonitor ??= new Dictionary<IntPtr, SharedD3DImage>();
            if (!all.TryGetValue(monitor, out var shared))
            {
                shared = new SharedD3DImage(monitor);
                all[monitor] = shared;
                MediaControlBase.t_allDrawn += shared.Show;
            }
            var place = shared.Take(sharedHandle, width, height);
            if (place == null && shared._places.Count == 0)
                shared.Close();
            return place;
        }

        private SharedD3DImage(IntPtr monitor)
        {
            _monitor = monitor;
            _device.Device.CreateQuery(new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_EVENT }, out _done);
            _d3dImage.IsFrontBufferAvailableChanged += D3DImage_IsFrontBufferAvailableChanged;
        }

        private Place Take(IntPtr sharedHandle, uint width, uint height)
        {
            var place = Find(width, height);
            if (place == null)
                return null;
            try
            {
                Guid texture2D = typeof(ID3D11Texture2D).GUID;
                void* opened;
                _device.Device.OpenSharedResource((HANDLE)sharedHandle, &texture2D, &opened);
                place.Source = (ID3D11Texture2D)Marshal.GetObjectForIUnknown((IntPtr)opened);
                Marshal.Release((IntPtr)opened);
                if (place.Y + place.Height + Gap > _height)
                    Grow(place.Y + place.Height + Gap);
            }
            catch
            {
                Free(place);
                throw;
            }

            // within the place by half a pixel, so that scaled it takes nothing of what is around it
            var brush = new ImageBrush(_d3dImage)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(place.X + 0.5, place.Y + 0.5, width - 1, height - 1),
                Stretch = Stretch.Fill,
            };
            place.Image = new DrawingImage(new GeometryDrawing(brush, null, new RectangleGeometry(new Rect(0, 0, width, height))));
            place.Owner = this;
            _places.Add(place);
            return place;
        }

        /// <summary>A place let go of earlier of this size, else the next of a shelf of its height, else of a new shelf.</summary>
        private Place Find(uint width, uint height)
        {
            for (int i = 0; i < _free.Count; i++)
            {
                var free = _free[i];
                if (free.Width == width && free.Height == height)
                {
                    _free.RemoveAt(i);
                    return free;
                }
            }
            uint w = width + 2 * Gap, h = height + 2 * Gap, bottom = 0;
            Shelf shelf = null;
            foreach (var s in _shelves)
            {
                bottom = Math.Max(bottom, s.Y + s.Height);
                if (shelf == null && s.Height == h && s.Used + w <= Width)
                    shelf = s;
            }
            if (shelf == null)
            {
                if (bottom + h > MaxHeight)
                    return null;
                shelf = new Shelf { Y = bottom, Height = h };
                _shelves.Add(shelf);
            }
            var place = new Place { X = shelf.Used + Gap, Y = shelf.Y + Gap, Width = width, Height = height };
            shelf.Used += w;
            return place;
        }

        /// <summary>The texture made taller - what it shows kept - and given to the D3DImage.</summary>
        private void Grow(uint least)
        {
            uint height = Math.Max(_height, FirstHeight);
            while (height < least)
                height *= 2;
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = Width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
                MiscFlags = D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_SHARED,
            };
            _device.Device.CreateTexture2D(desc, null, out ID3D11Texture2D texture);
            if (_texture != null)
            {
                var box = new D3D11_BOX { left = 0, top = 0, right = Width, bottom = _height, front = 0, back = 1 };
                _device.Context.CopySubresourceRegion(texture, 0, 0, 0, 0, _texture, 0, &box);
                WaitForGpu();
                Marshal.ReleaseComObject(_texture);
            }
            _texture = texture;
            _height = height;
            SetBackBuffer();
        }

        private void SetBackBuffer()
        {
            HANDLE shared;
            ((IDXGIResource)_texture).GetSharedHandle(&shared);
            var surface = new D3D9SharedSurface((IntPtr)shared.Value, Width, _height, _monitor);
            _d3dImage.Lock();
            try
            {
                _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, surface.Surface, true);
                _d3dImage.AddDirtyRect(new Int32Rect(0, 0, (int)Width, (int)_height));
            }
            finally
            {
                _d3dImage.Unlock();
            }
            _surface?.Dispose();
            _surface = surface;
        }

        /// <summary>WPF's device lost and there again: the surface is given it again, as a control's own is.</summary>
        private void D3DImage_IsFrontBufferAvailableChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_d3dImage.IsFrontBufferAvailable && _texture != null)
                SetBackBuffer();
        }

        /// <summary>
        /// Once every control of a tick has drawn: the frames drawn copied to their places, and shown. The controls' own
        /// devices have drawn them by now - each waits for its GPU as it draws.
        /// </summary>
        private void Show()
        {
            if (!_drawn)
                return;
            _drawn = false;
            _d3dImage.Lock();
            try
            {
                foreach (var place in _places)
                {
                    if (!place.Drawn)
                        continue;
                    place.Drawn = false;
                    _device.Context.CopySubresourceRegion(_texture, 0, place.X, place.Y, 0, place.Source, 0, null);
                    _d3dImage.AddDirtyRect(new Int32Rect((int)place.X, (int)place.Y, (int)place.Width, (int)place.Height));
                }
                WaitForGpu();
            }
            finally
            {
                _d3dImage.Unlock();
            }
        }

        /// <summary>Waits for the GPU to have copied: WPF's device, reading the texture next, does not wait for this one.</summary>
        private void WaitForGpu()
        {
            var context = _device.Context;
            context.End(_done);
            context.Flush();
            BOOL finished = false;
            while (true)
            {
                context.GetData(_done, &finished, (uint)sizeof(BOOL), 0);
                if (finished)
                    break;
                System.Threading.Thread.Yield();
            }
        }

        private void Release(Place place)
        {
            if (!_places.Remove(place))
                return;
            Free(place);
            if (_places.Count == 0)
                Close();
        }

        private void Free(Place place)
        {
            if (place.Source != null)
                Marshal.ReleaseComObject(place.Source);
            place.Source = null;
            place.Owner = null;
            place.Image = null;
            place.Drawn = false;
            _free.Add(place);
        }

        /// <summary>With the last place let go of, all of it: the next control makes it again.</summary>
        private void Close()
        {
            MediaControlBase.t_allDrawn -= Show;
            t_ofMonitor?.Remove(_monitor);
            _d3dImage.IsFrontBufferAvailableChanged -= D3DImage_IsFrontBufferAvailableChanged;
            if (_surface != null)
            {
                _d3dImage.Lock();
                _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, IntPtr.Zero);
                _d3dImage.Unlock();
                _surface.Dispose();
                _surface = null;
            }
            if (_texture != null)
                Marshal.ReleaseComObject(_texture);
            _texture = null;
            if (_done != null)
                Marshal.ReleaseComObject(_done);
            _done = null;
            _device.Dispose();
        }
    }
}
