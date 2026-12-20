using Microsoft.Win32;
using SharpMediaFoundationInterop.WPF;
using System;
using System.Windows;

namespace SharpMediaFoundationInterop
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        public IVideoSource ScreenSource { get { return new ScreenSource(); } }
        public IVideoSource CameraSource { get { return new CameraSource(); } }
        public IVideoSource MP4Source { get { return new MediaFileSource("frag_bunny.mp4"); } } // H264
        public IVideoSource HeicSource { get { return new ImageFileSource("test.heic"); } } // heic
        public IVideoSource RtspSource { get { return new RtspSource("rtsp://127.0.0.1:8554", "admin", "password"); } }
        // a camera from an RTSPtoWebRTC gateway (https://github.com/jimm98y/SharpRTSPtoWebRTC) with its sample's settings, over WHEP
        public IVideoSource WebRtcSource { get { return new WebRtcSource("http://localhost:5218/api/whep/Strbske%20Pleso"); } }

        private const string VideoFilter = "Videos, sound and images|*.mp4;*.mov;*.m4v;*.m4a;*.3gp;*.heic;*.heif;*.hif;*.avif|Videos and sound|*.mp4;*.mov;*.m4v;*.m4a;*.3gp|Images|*.heic;*.heif;*.hif;*.avif|All files|*.*";

        // what the File tab plays: one video, or a stereo pair's two
        private string[] _files;
        private MediaControlBase _fileControl;

        public MainWindow()
        {
            InitializeComponent();
            this.DataContext = this;

            // a video, or a stereo pair - left, then right - given on the command line
            var args = Environment.GetCommandLineArgs();
            if (args.Length > 1)
                Loaded += (s, e) => PlayFiles(args[1..Math.Min(args.Length, 3)]);
        }

        private void OpenVideo_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog { Filter = VideoFilter, Title = "Open a video" };
            if (dialog.ShowDialog(this) == true)
                PlayFiles(new[] { dialog.FileName });
        }

        private void OpenStereo_Click(object sender, RoutedEventArgs e)
        {
            var left = new OpenFileDialog { Filter = VideoFilter, Title = "Open the left eye's video" };
            if (left.ShowDialog(this) != true)
                return;
            var right = new OpenFileDialog { Filter = VideoFilter, Title = "Open the right eye's video", InitialDirectory = System.IO.Path.GetDirectoryName(left.FileName) };
            if (right.ShowDialog(this) == true)
                PlayFiles(new[] { left.FileName, right.FileName });
        }

        private void UseDirect3D_Click(object sender, RoutedEventArgs e)
        {
            if (_files != null)
                PlayFiles(_files);
        }

        // whether the video is shown for a 3D display, as the control's eye button chose: kept from one file to the next
        private bool _display3D;

        private static readonly System.ComponentModel.DependencyPropertyDescriptor HalfSideBySide =
            System.ComponentModel.DependencyPropertyDescriptor.FromProperty(MediaControlBase.HalfSideBySideProperty, typeof(MediaControlBase));

        private void Display3D_Changed(object sender, EventArgs e)
        {
            bool on = _display3D = ((MediaControlBase)sender).HalfSideBySide;

            // where the app runs on Wokna, which draws a window on a 3D display or in a headset once for each eye: its
            // Direct3D pictures are stereo pairs, each half one eye's. It means nothing elsewhere.
            AppContext.SetData("Wokna.Xr.SideBySideD3DImages", on);
        }

        private bool _immersive;

        /// <summary>
        /// Where the app runs on Wokna in a headset: a 180 or 360 degree video's full screen is the sphere round the viewer,
        /// which the headset draws of the whole frame - the control shows it flat meanwhile. Nothing elsewhere.
        /// </summary>
        private void Immersive(bool on)
        {
            if (AppContext.GetData("Wokna.Xr.Immersive") is not Func<double[], bool> immersive || _fileControl == null)
                return;
            var info = _fileControl.Source?.VideoInfo;
            if (on && !_immersive && info?.Projection == WPF.VideoProjection.Equirectangular)
            {
                var b = info.ProjectionBounds;
                double layout = info.StereoLayout switch { WPF.StereoLayout.SideBySide => 1, WPF.StereoLayout.TopBottom => 2, _ => 0 };
                // and the bar of controls' share of the full screen window's height: shown alone over the sphere
                var window = Window.GetWindow(_fileControl);
                window?.UpdateLayout();
                double strip = _fileControl.Template?.FindName("PART_ControlsBar", _fileControl) is FrameworkElement bar && window?.ActualHeight > 0
                    ? bar.ActualHeight / window.ActualHeight : 0;
                // and its frames a second: the headset's display set to a multiple of it
                double fps = info.FpsDenom > 0 ? (double)info.FpsNom / info.FpsDenom : 0;
                if (immersive(new[] { layout, b.Left, b.Top, b.Right, b.Bottom, strip, fps }))
                {
                    _immersive = true;
                    _fileControl.Projection = WPF.VideoProjection.Flat;
                    // the bar always there in the window: the headset shows it over the sphere when clicked, and fades it
                    _fileControl.AutoHideControls = false;
                }
            }
            else if (!on && _immersive)
            {
                _immersive = false;
                immersive(null);
                _fileControl.Projection = null;
                _fileControl.ClearValue(WPF.MediaControlBase.AutoHideControlsProperty);
            }
        }

        /// <summary>Plays a video, or two as a stereo pair side by side, in the File tab, in the control chosen.</summary>
        private void PlayFiles(string[] files)
        {
            _files = files;

            // the control doesn't own its source: both go, the control first, so that it stops drawing before the source's
            // decoders are released
            var previous = _fileControl?.Source;
            Immersive(false);
            if (_fileControl != null)
                HalfSideBySide.RemoveValueChanged(_fileControl, Display3D_Changed);
            _fileControl?.Dispose();
            previous?.Dispose();

            // an image is a video of one frame, shown and held; a video is repeated as the control's Repeat button says, off
            bool image = files.Length == 1 && ImageFileSource.IsImage(files[0]);
            IVideoSource source = files.Length == 2
                ? new StereoMediaSource(new MediaFileSource(files[0]), new MediaFileSource(files[1]))
                : image ? new ImageFileSource(files[0]) : new MediaFileSource(files[0]);
            _fileControl = UseDirect3D.IsChecked == true ? new GpuMediaControl() : new MediaControl();
            _fileControl.HalfSideBySide = _display3D;
            HalfSideBySide.AddValueChanged(_fileControl, Display3D_Changed);
            _fileControl.FullScreenChanged += (s, e) => Immersive(e.NewValue);
            _fileControl.Source = source;
            FileHost.Content = _fileControl;
            Tabs.SelectedItem = FileTab;
            Title = $"SharpMediaPlayer - {string.Join(" + ", Array.ConvertAll(files, System.IO.Path.GetFileName))}";
        }
    }
}
