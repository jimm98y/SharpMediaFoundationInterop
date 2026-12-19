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

        private void Display3D_Click(object sender, RoutedEventArgs e)
        {
            bool on = Display3D.IsChecked == true;
            if (_fileControl != null)
                _fileControl.HalfSideBySide = on;

            // where the app runs on Wokna, which draws a window on a 3D display or in a headset once for each eye: its
            // Direct3D pictures are stereo pairs, each half one eye's. It means nothing elsewhere.
            AppContext.SetData("Wokna.Xr.SideBySideD3DImages", on);
        }

        /// <summary>Plays a video, or two as a stereo pair side by side, in the File tab, in the control chosen.</summary>
        private void PlayFiles(string[] files)
        {
            _files = files;

            // the control doesn't own its source: both go, the control first, so that it stops drawing before the source's
            // decoders are released
            var previous = _fileControl?.Source;
            _fileControl?.Dispose();
            previous?.Dispose();

            // an image is a video of one frame, shown and held; a video is repeated as the control's Repeat button says, off
            bool image = files.Length == 1 && ImageFileSource.IsImage(files[0]);
            IVideoSource source = files.Length == 2
                ? new StereoMediaSource(new MediaFileSource(files[0]), new MediaFileSource(files[1]))
                : image ? new ImageFileSource(files[0]) : new MediaFileSource(files[0]);
            _fileControl = UseDirect3D.IsChecked == true ? new GpuMediaControl() : new MediaControl();
            _fileControl.HalfSideBySide = Display3D.IsChecked == true;
            _fileControl.Source = source;
            FileHost.Content = _fileControl;
            Tabs.SelectedItem = FileTab;
            Title = $"SharpMediaPlayer - {string.Join(" + ", Array.ConvertAll(files, System.IO.Path.GetFileName))}";
        }
    }
}
