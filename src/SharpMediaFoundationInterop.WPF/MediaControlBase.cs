using SharpMediaFoundationInterop.Output;
using System;
using SharpMediaFoundationInterop.Utils;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SharpMediaFoundationInterop.WPF
{
    /// <summary>How a control shows the position, and what it steps by: see <see cref="MediaControlBase.PositionFormat"/>.</summary>
    public enum PositionFormat
    {
        /// <summary>A time, of minutes and seconds; a step is a second.</summary>
        Time,

        /// <summary>The frame shown, of how many; a step is a frame.</summary>
        Frames
    }

    /// <summary>
    /// What a video control does whatever it draws with: its properties, its threads, its clock, trick play and its bar of
    /// controls. Drawing a frame is left to the control made of it - <see cref="MediaControl"/> into a bitmap,
    /// <see cref="GpuMediaControl"/> with Direct3D - which makes the surface the frames are drawn on, draws each, and says
    /// what frames it takes.
    /// </summary>
    /// <remarks>
    /// <para>The bar of controls is the template's, and styled or templated from XAML as any control's is. Its buttons are
    /// whatever sends the control one of WPF's <see cref="MediaCommands"/> - <see cref="MediaCommands.TogglePlayPause"/>,
    /// <see cref="MediaCommands.Play"/>, <see cref="MediaCommands.Pause"/>, <see cref="MediaCommands.Rewind"/>,
    /// <see cref="MediaCommands.FastForward"/>, <see cref="MediaCommands.MuteVolume"/> - from within the template or
    /// without. What they show is of the control's properties: <see cref="IsPlaying"/>, <see cref="CanSeek"/>,
    /// <see cref="PlaybackRate"/>, <see cref="Position"/>, <see cref="Duration"/>, <see cref="TimeText"/>.</para>
    /// <para>The bar is shown as the mouse moves over the video, and hidden again a while after it stops, as it leaves the
    /// video, or never - see <see cref="AutoHideControls"/>: <see cref="AreControlsVisible"/> says which, and the template
    /// is put in the visual state <c>ControlsVisible</c> or <c>ControlsHidden</c> of the group <c>ControlsStates</c>.</para>
    /// <para>Without the overlay - <see cref="IsOverlayEnabled"/> false - there is no bar, nor keys to play by: what it does is
    /// the host's to do, of the control's methods - <see cref="Play"/>, <see cref="Pause"/>, <see cref="TogglePlayPause"/>,
    /// <see cref="Rewind"/>, <see cref="FastForward"/>, <see cref="SetRate"/>, <see cref="Seek"/>, <see cref="SeekBy"/>,
    /// <see cref="StepBackward"/>, <see cref="StepForward"/>, <see cref="TogglePositionFormat"/>, <see cref="ToggleRepeat"/>,
    /// <see cref="ToggleBinaural"/>, <see cref="NextEyeView"/>, <see cref="NextSubtitleTrack"/>, <see cref="ResetView"/> - and
    /// properties.</para>
    /// <para>Parts of the template, each optional: <c>PART_Image</c>, the image frames are drawn on; <c>PART_Seek</c>, a
    /// slider of the position, which seeks; <c>PART_ControlsBar</c>, the bar, kept shown while the mouse is over it.</para>
    /// <para>Subtitles are the template's too: the text shown now is <see cref="SubtitleText"/>, shown twice - over each
    /// eye's view - where <see cref="ShowsSideBySide"/>; the default template draws it with the data template
    /// <see cref="SubtitleTemplateKey"/>.</para>
    /// </remarks>
    [TemplatePart(Name = "PART_Image", Type = typeof(Image))]
    [TemplatePart(Name = "PART_Seek", Type = typeof(Slider))]
    [TemplatePart(Name = "PART_ControlsBar", Type = typeof(FrameworkElement))]
    [TemplateVisualState(GroupName = ControlsStates, Name = ControlsVisibleState)]
    [TemplateVisualState(GroupName = ControlsStates, Name = ControlsHiddenState)]
    public abstract partial class MediaControlBase : Control, IDisposable
    {
        private object _waveSync = new object();
        private IAudioOutput _waveOut;

        /// <summary>Of a sound field, what plays it on the speakers, turned as the view is; null of other sound.</summary>
        private AmbisonicRenderer _ambisonics;

        /// <summary>Of <see cref="Binaural"/>, for the sound's thread: -1 of null, 0 of false, 1 of true.</summary>
        private int _binaural = -1;

        /// <summary>Whether the sound's device is to be made anew, of <see cref="Binaural"/> changed: 1 where it is.</summary>
        private int _audioOutputChanged;

        /// <summary>Whether the sound is mono, played on two channels: the front left and right.</summary>
        private bool _monoToStereo;

        /// <summary>What the sound field, or mono made stereo, is played into, for the device to copy.</summary>
        private byte[] _speakerBuffer;

        // where the listener looks, of a spherical video's view, for the sound's thread: degrees right and up
        private double _listenerYaw, _listenerPitch;

        private const string ControlsStates = "ControlsStates";
        private const string ControlsVisibleState = "ControlsVisible";
        private const string ControlsHiddenState = "ControlsHidden";

        /// <summary>
        /// The style of the default template's buttons, to base another on:
        /// <c>BasedOn="{StaticResource {x:Static local:MediaControlBase.ButtonStyleKey}}"</c>.
        /// </summary>
        public static ComponentResourceKey ButtonStyleKey { get; } = new ComponentResourceKey(typeof(MediaControlBase), "ButtonStyle");

        /// <summary>
        /// The style of the default template's seek bar - a thin track of the accent color, its Foreground, and a round
        /// thumb with a dot in it - to base another on: <c>BasedOn="{StaticResource {x:Static local:MediaControlBase.SeekSliderStyleKey}}"</c>.
        /// </summary>
        public static ComponentResourceKey SeekSliderStyleKey { get; } = new ComponentResourceKey(typeof(MediaControlBase), "SeekSliderStyle");

        /// <summary>
        /// The data template the default template draws a subtitle with, its text the content: to draw them otherwise, one of
        /// this key in the application's resources.
        /// </summary>
        public static ComponentResourceKey SubtitleTemplateKey { get; } = new ComponentResourceKey(typeof(MediaControlBase), "SubtitleTemplate");

        private Image _image;
        private Slider _seekSlider;
        private FrameworkElement _controlsBar;

        private Stopwatch _stopwatch = new Stopwatch();

        private long _videoFrames = 0;
        private long _audioFrames = 0;

        /// <summary>
        /// Decoded frames waiting to be shown, each with its time - -1 to be shown as it comes - the number of the seek it is
        /// of, which a later seek leaves it behind, and when it was queued, on the clock's stopwatch.
        /// </summary>
        private FrameQueue<(object Frame, long Timestamp, long Request, long Queued)> _videoOut = new FrameQueue<(object Frame, long Timestamp, long Request, long Queued)>();

        private bool _disposedValue;

        private IVideoSource _source = null;

        public IVideoSource Source
        {
            get { return (IVideoSource)GetValue(SourceProperty); }
            set { SetValue(SourceProperty, value); }
        }

        public static readonly DependencyProperty SourceProperty =
            DependencyProperty.Register("Source", typeof(IVideoSource), typeof(MediaControlBase), new PropertyMetadata(null, OnSourceChanged));

        private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var sender = (MediaControlBase)d;
            var source = e.NewValue as IVideoSource;
            sender._source = source;
            if (source != null && sender.AutoPlay)
            {
                sender.StartPlaying();
            }
            // of the source before, none: those of this one as it is initialized
            sender.UpdateSubtitleTracks();
            sender.Wake();
        }

        private bool _isLooping = false;
        private bool _isMute = false;
        private float _gain = 1;

        /// <summary>
        /// Whether a video plays again from the start as it ends - the overlay's Repeat button, R; off, it stops there,
        /// paused. Of a live source, whether it is started again as it ends.
        /// </summary>
        public bool Looping
        {
            get { return (bool)GetValue(LoopingProperty); }
            set { SetValue(LoopingProperty, value); }
        }

        public static readonly DependencyProperty LoopingProperty =
            DependencyProperty.Register("Looping", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(false, OnIsLoopingChanged));

        private static void OnIsLoopingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var sender = d as MediaControlBase;
            if (sender != null)
            {
                sender._isLooping = (bool)e.NewValue;
            }
        }

        public bool AutoPlay
        {
            get { return (bool)GetValue(AutoPlayProperty); }
            set { SetValue(AutoPlayProperty, value); }
        }

        public static readonly DependencyProperty AutoPlayProperty =
            DependencyProperty.Register("AutoPlay", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(true));

        /// <summary>
        /// Whether a sound field - ambisonics, see <see cref="AudioInfo.IsAmbisonic"/> - is heard binaurally, on headphones,
        /// rather than played on speakers: null, the default, as Windows says the default sound output is - headphones or a
        /// headset. Either way it is turned as a spherical video's view is. Other sound is played as it is.
        /// </summary>
        public bool? Binaural
        {
            get { return (bool?)GetValue(BinauralProperty); }
            set { SetValue(BinauralProperty, value); }
        }

        public static readonly DependencyProperty BinauralProperty =
            DependencyProperty.Register("Binaural", typeof(bool?), typeof(MediaControlBase), new PropertyMetadata(null, OnBinauralChanged));

        private static void OnBinauralChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is MediaControlBase sender)
            {
                var binaural = (bool?)e.NewValue;
                Volatile.Write(ref sender._binaural, binaural == null ? -1 : binaural.Value ? 1 : 0);
                Interlocked.Exchange(ref sender._audioOutputChanged, 1);
                sender._audioWake.Set();
            }
        }

        public bool Mute
        {
            get { return (bool)GetValue(MuteProperty); }
            set { SetValue(MuteProperty, value); }
        }

        public static readonly DependencyProperty MuteProperty =
            DependencyProperty.Register("Mute", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(false, OnMuteChanged));

        private static void OnMuteChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var sender = d as MediaControlBase;
            if (sender != null)
            {
                sender._isMute = (bool)e.NewValue;

                // a live source's sound is not played muted - see DecodeAudioPass: heard again, it starts anew, and its clock
                if (!sender._isMute && sender.SeekableSource == null)
                {
                    sender._audioReset = true;
                    sender._audioWake.Set();
                }
            }
        }

        /// <summary>
        /// How loud the sound is played, from 0 to 1, the default: the overlay's volume slider. The samples are scaled by its
        /// square, which is heard as even steps, as a player's slider is. Turned, the sound is no longer <see cref="Mute"/>d.
        /// </summary>
        public double Volume
        {
            get { return (double)GetValue(VolumeProperty); }
            set { SetValue(VolumeProperty, value); }
        }

        public static readonly DependencyProperty VolumeProperty =
            DependencyProperty.Register("Volume", typeof(double), typeof(MediaControlBase),
                new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnVolumeChanged, (d, value) => Math.Clamp((double)value, 0, 1)));

        private static void OnVolumeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is MediaControlBase sender)
            {
                double volume = (double)e.NewValue;
                Volatile.Write(ref sender._gain, (float)(volume * volume));
                // a volume turned up is to be heard; of none, there is nothing to unmute for
                if (volume > 0 && sender.IsLoaded)
                    sender.Mute = false;
            }
        }

        /// <summary>Whether the source has sound that plays: the overlay's mute button and volume are shown for it.</summary>
        public bool HasAudio
        {
            get { return (bool)GetValue(HasAudioProperty); }
            private set { SetValue(HasAudioPropertyKey, value); }
        }

        private static readonly DependencyPropertyKey HasAudioPropertyKey =
            DependencyProperty.RegisterReadOnly("HasAudio", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(false));
        public static readonly DependencyProperty HasAudioProperty = HasAudioPropertyKey.DependencyProperty;

        #region Trick play properties

        /// <summary>Whether the bar of buttons, the seek bar and the time are shown over the bottom of the video at all.</summary>
        public bool ShowControls
        {
            get { return (bool)GetValue(ShowControlsProperty); }
            set { SetValue(ShowControlsProperty, value); }
        }

        public static readonly DependencyProperty ShowControlsProperty =
            DependencyProperty.Register("ShowControls", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(true, OnControlsShownChanged));

        /// <summary>
        /// Whether the overlay is there at all: the bar of controls, and the keys that do what it does - played, sought,
        /// the eye or the subtitles chosen. Without it, the video alone is shown, and the host plays it, of the control's
        /// methods. The subtitles, of the picture, stay - see <see cref="SubtitleTrack"/> - and a spherical view is
        /// still looked around with the mouse.
        /// </summary>
        public bool IsOverlayEnabled
        {
            get { return (bool)GetValue(IsOverlayEnabledProperty); }
            set { SetValue(IsOverlayEnabledProperty, value); }
        }

        public static readonly DependencyProperty IsOverlayEnabledProperty =
            DependencyProperty.Register("IsOverlayEnabled", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(true, OnControlsShownChanged));

        /// <summary>
        /// Whether the bar is shown only while the mouse moves over the video, or a key is pressed, and hidden
        /// <see cref="ControlsHideDelay"/> after - or as the mouse leaves - as a player's is; paused, it stays. If not, it is
        /// shown all the time.
        /// </summary>
        public bool AutoHideControls
        {
            get { return (bool)GetValue(AutoHideControlsProperty); }
            set { SetValue(AutoHideControlsProperty, value); }
        }

        public static readonly DependencyProperty AutoHideControlsProperty =
            DependencyProperty.Register("AutoHideControls", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(true, OnControlsShownChanged));

        /// <summary>How long the bar stays after the mouse stops moving over the video.</summary>
        public TimeSpan ControlsHideDelay
        {
            get { return (TimeSpan)GetValue(ControlsHideDelayProperty); }
            set { SetValue(ControlsHideDelayProperty, value); }
        }

        public static readonly DependencyProperty ControlsHideDelayProperty =
            DependencyProperty.Register("ControlsHideDelay", typeof(TimeSpan), typeof(MediaControlBase), new PropertyMetadata(TimeSpan.FromSeconds(2.5)));

        /// <summary>Whether the bar is shown now: for a template's triggers, as the visual states say it.</summary>
        public bool AreControlsVisible
        {
            get { return (bool)GetValue(AreControlsVisibleProperty); }
            private set { SetValue(AreControlsVisiblePropertyKey, value); }
        }

        private static readonly DependencyPropertyKey AreControlsVisiblePropertyKey =
            DependencyProperty.RegisterReadOnly("AreControlsVisible", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(false));
        public static readonly DependencyProperty AreControlsVisibleProperty = AreControlsVisiblePropertyKey.DependencyProperty;

        private static void OnControlsShownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            ((MediaControlBase)d).UpdateControlsVisibility(true);
        }

        public bool IsPaused
        {
            get { return (bool)GetValue(IsPausedProperty); }
            set { SetValue(IsPausedProperty, value); }
        }

        public static readonly DependencyProperty IsPausedProperty =
            DependencyProperty.Register("IsPaused", typeof(bool), typeof(MediaControlBase), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnIsPausedChanged));

        /// <summary>
        /// Whether the video plays forwards at 1x: what a play/pause button pauses - paused, or played at another rate, it
        /// plays.
        /// </summary>
        public bool IsPlaying
        {
            get { return (bool)GetValue(IsPlayingProperty); }
            private set { SetValue(IsPlayingPropertyKey, value); }
        }

        private static readonly DependencyPropertyKey IsPlayingPropertyKey =
            DependencyProperty.RegisterReadOnly("IsPlaying", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(false));
        public static readonly DependencyProperty IsPlayingProperty = IsPlayingPropertyKey.DependencyProperty;

        private static void OnIsPausedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            ((MediaControlBase)d).SetPaused((bool)e.NewValue);
        }

        /// <summary>
        /// How fast, and which way, the video plays: 1 forwards as recorded, 2, 4 and 8 that many times faster, and the same
        /// below 0 backwards. Only a source that can be sought in plays at any other than 1.
        /// </summary>
        public int PlaybackRate
        {
            get { return (int)GetValue(PlaybackRateProperty); }
            private set { SetValue(PlaybackRatePropertyKey, value); }
        }

        private static readonly DependencyPropertyKey PlaybackRatePropertyKey =
            DependencyProperty.RegisterReadOnly("PlaybackRate", typeof(int), typeof(MediaControlBase), new PropertyMetadata(1));
        public static readonly DependencyProperty PlaybackRateProperty = PlaybackRatePropertyKey.DependencyProperty;

        /// <summary>The time of the frame shown, from the start of the video.</summary>
        public TimeSpan Position
        {
            get { return (TimeSpan)GetValue(PositionProperty); }
            private set { SetValue(PositionPropertyKey, value); }
        }

        private static readonly DependencyPropertyKey PositionPropertyKey =
            DependencyProperty.RegisterReadOnly("Position", typeof(TimeSpan), typeof(MediaControlBase), new PropertyMetadata(TimeSpan.Zero));
        public static readonly DependencyProperty PositionProperty = PositionPropertyKey.DependencyProperty;

        /// <summary>How long the video is; zero where it is not known - a live stream.</summary>
        public TimeSpan Duration
        {
            get { return (TimeSpan)GetValue(DurationProperty); }
            private set { SetValue(DurationPropertyKey, value); }
        }

        private static readonly DependencyPropertyKey DurationPropertyKey =
            DependencyProperty.RegisterReadOnly("Duration", typeof(TimeSpan), typeof(MediaControlBase), new PropertyMetadata(TimeSpan.Zero));
        public static readonly DependencyProperty DurationProperty = DurationPropertyKey.DependencyProperty;

        /// <summary>Whether the video can be sought in, and played at other rates: a file can, a live stream cannot.</summary>
        public bool CanSeek
        {
            get { return (bool)GetValue(CanSeekProperty); }
            private set { SetValue(CanSeekPropertyKey, value); }
        }

        private static readonly DependencyPropertyKey CanSeekPropertyKey =
            DependencyProperty.RegisterReadOnly("CanSeek", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(false));
        public static readonly DependencyProperty CanSeekProperty = CanSeekPropertyKey.DependencyProperty;

        /// <summary>
        /// Whether the position is shown as a time or as frames - the frame shown, of how many - and what a step goes by: a
        /// second, or a frame. The overlay's time, clicked, or T, turns it the other way.
        /// </summary>
        public PositionFormat PositionFormat
        {
            get { return (PositionFormat)GetValue(PositionFormatProperty); }
            set { SetValue(PositionFormatProperty, value); }
        }

        public static readonly DependencyProperty PositionFormatProperty =
            DependencyProperty.Register("PositionFormat", typeof(PositionFormat), typeof(MediaControlBase),
                new PropertyMetadata(PositionFormat.Time, (d, e) => ((MediaControlBase)d).OnPositionFormatChanged()));

        private void OnPositionFormatChanged()
        {
            _timeTextSeconds = -1; // made again
            UpdatePosition();
        }

        /// <summary>Whether the source is a picture, not a video - see <see cref="IVideoSource.IsStill"/>: of no time to show, nor to seek in.</summary>
        public bool IsStill
        {
            get { return (bool)GetValue(IsStillProperty); }
            private set { SetValue(IsStillPropertyKey, value); }
        }

        private static readonly DependencyPropertyKey IsStillPropertyKey =
            DependencyProperty.RegisterReadOnly("IsStill", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(false));
        public static readonly DependencyProperty IsStillProperty = IsStillPropertyKey.DependencyProperty;

        /// <summary>
        /// The position, the duration where it is known and the rate where it is not 1, as the bar shows them:
        /// <c>1:23 / 4:56  ×2</c>.
        /// </summary>
        public string TimeText
        {
            get { return (string)GetValue(TimeTextProperty); }
            private set { SetValue(TimeTextPropertyKey, value); }
        }

        private static readonly DependencyPropertyKey TimeTextPropertyKey =
            DependencyProperty.RegisterReadOnly("TimeText", typeof(string), typeof(MediaControlBase), new PropertyMetadata(string.Empty));
        public static readonly DependencyProperty TimeTextProperty = TimeTextPropertyKey.DependencyProperty;

        #endregion

        #region Stereo and spherical view properties

        /// <summary>Which eye's view of a stereo video is shown: both, as the frame has them, or one alone.</summary>
        public EyeView EyeView
        {
            get { return (EyeView)GetValue(EyeViewProperty); }
            set { SetValue(EyeViewProperty, value); }
        }

        public static readonly DependencyProperty EyeViewProperty =
            DependencyProperty.Register("EyeView", typeof(EyeView), typeof(MediaControlBase),
                new FrameworkPropertyMetadata(EyeView.Both, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnViewChanged));

        /// <summary>
        /// How the frames hold the eyes' views, where the source does not say, or says otherwise; null, as it is by default,
        /// for what the source says - see <see cref="VideoInfo.StereoLayout"/>.
        /// </summary>
        public StereoLayout? StereoLayout
        {
            get { return (StereoLayout?)GetValue(StereoLayoutProperty); }
            set { SetValue(StereoLayoutProperty, value); }
        }

        public static readonly DependencyProperty StereoLayoutProperty =
            DependencyProperty.Register("StereoLayout", typeof(StereoLayout?), typeof(MediaControlBase), new PropertyMetadata(null, OnViewChanged));

        /// <summary>
        /// What each eye's picture is of, where the source does not say, or says otherwise; null, as it is by default, for
        /// what the source says - see <see cref="VideoInfo.Projection"/>. An equirectangular video the source says nothing of
        /// is taken to be of 180 degrees, as a VR180 camera's is.
        /// </summary>
        public VideoProjection? Projection
        {
            get { return (VideoProjection?)GetValue(ProjectionProperty); }
            set { SetValue(ProjectionProperty, value); }
        }

        public static readonly DependencyProperty ProjectionProperty =
            DependencyProperty.Register("Projection", typeof(VideoProjection?), typeof(MediaControlBase), new PropertyMetadata(null, OnViewChanged));

        /// <summary>
        /// Whether each eye's view of a spherical stereo video, shown side by side, is drawn as wide as the control and
        /// squeezed into its half - "half side by side", what a 3D display takes that shows each half to one eye over the
        /// whole screen. False by default: each eye's view in its half as it is, for looking at both.
        /// </summary>
        public bool HalfSideBySide
        {
            get { return (bool)GetValue(HalfSideBySideProperty); }
            set { SetValue(HalfSideBySideProperty, value); }
        }

        public static readonly DependencyProperty HalfSideBySideProperty =
            DependencyProperty.Register("HalfSideBySide", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(false, OnViewChanged));

        /// <summary>Of a spherical video, degrees to the right of straight ahead the view looks: dragged with the mouse.</summary>
        public double Yaw
        {
            get { return (double)GetValue(YawProperty); }
            set { SetValue(YawProperty, value); }
        }

        public static readonly DependencyProperty YawProperty =
            DependencyProperty.Register("Yaw", typeof(double), typeof(MediaControlBase),
                new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnViewChanged));

        /// <summary>Of a spherical video, degrees up from straight ahead the view looks, -90 to 90: dragged with the mouse.</summary>
        public double Pitch
        {
            get { return (double)GetValue(PitchProperty); }
            set { SetValue(PitchProperty, value); }
        }

        public static readonly DependencyProperty PitchProperty =
            DependencyProperty.Register("Pitch", typeof(double), typeof(MediaControlBase),
                new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnViewChanged, CoercePitch));

        private static object CoercePitch(DependencyObject d, object value) => Math.Clamp((double)value, -90.0, 90.0);

        /// <summary>Of a spherical video, degrees across each eye's view, 20 to 150: zoomed with the mouse wheel.</summary>
        public double FieldOfView
        {
            get { return (double)GetValue(FieldOfViewProperty); }
            set { SetValue(FieldOfViewProperty, value); }
        }

        public static readonly DependencyProperty FieldOfViewProperty =
            DependencyProperty.Register("FieldOfView", typeof(double), typeof(MediaControlBase),
                new FrameworkPropertyMetadata(DefaultFieldOfView, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnViewChanged, CoerceFieldOfView));

        private const double DefaultFieldOfView = 90;

        private static object CoerceFieldOfView(DependencyObject d, object value) => Math.Clamp((double)value, 20.0, 150.0);

        /// <summary>Whether the video is of two eyes' views: what an eye can be chosen of.</summary>
        public bool IsStereo
        {
            get { return (bool)GetValue(IsStereoProperty); }
            private set { SetValue(IsStereoPropertyKey, value); }
        }

        private static readonly DependencyPropertyKey IsStereoPropertyKey =
            DependencyProperty.RegisterReadOnly("IsStereo", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(false));
        public static readonly DependencyProperty IsStereoProperty = IsStereoPropertyKey.DependencyProperty;

        /// <summary>
        /// Whether the video is shown as a view into a sphere, looked around with the mouse: a spherical video, in a control
        /// that draws one - <see cref="GpuMediaControl"/>; <see cref="MediaControl"/> shows it flat.
        /// </summary>
        public bool IsSpherical
        {
            get { return (bool)GetValue(IsSphericalProperty); }
            private set { SetValue(IsSphericalPropertyKey, value); }
        }

        private static readonly DependencyPropertyKey IsSphericalPropertyKey =
            DependencyProperty.RegisterReadOnly("IsSpherical", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(false));
        public static readonly DependencyProperty IsSphericalProperty = IsSphericalPropertyKey.DependencyProperty;

        /// <summary>Steps back a second, or a frame - see <see cref="PositionFormat"/>. The Left key, over the video.</summary>
        public static RoutedUICommand StepBackwardCommand { get; } =
            new RoutedUICommand("Step backward", "StepBackward", typeof(MediaControlBase));

        /// <summary>Steps forward a second, or a frame - see <see cref="PositionFormat"/>. The Right key, over the video.</summary>
        public static RoutedUICommand StepForwardCommand { get; } =
            new RoutedUICommand("Step forward", "StepForward", typeof(MediaControlBase));

        /// <summary>Shows the position as frames, or as a time again: see <see cref="PositionFormat"/>. The T key, over the video.</summary>
        public static RoutedUICommand TogglePositionFormatCommand { get; } =
            new RoutedUICommand("Time or frames", "TogglePositionFormat", typeof(MediaControlBase));

        /// <summary>Repeats the video as it ends, or stops repeating it: see <see cref="Looping"/>. The R key, over the video.</summary>
        public static RoutedUICommand ToggleRepeatCommand { get; } =
            new RoutedUICommand("Repeat", "ToggleRepeat", typeof(MediaControlBase));

        /// <summary>
        /// Hears a sound field on headphones, or plays it on speakers again: see <see cref="Binaural"/>. The H key, over the
        /// video.
        /// </summary>
        public static RoutedUICommand ToggleBinauralCommand { get; } =
            new RoutedUICommand("Headphones", "ToggleBinaural", typeof(MediaControlBase));

        /// <summary>Whether the sound is a sound field - ambisonics - which can be heard on headphones or played on speakers.</summary>
        public bool HasSoundField
        {
            get { return (bool)GetValue(HasSoundFieldProperty); }
            private set { SetValue(HasSoundFieldPropertyKey, value); }
        }

        private static readonly DependencyPropertyKey HasSoundFieldPropertyKey =
            DependencyProperty.RegisterReadOnly("HasSoundField", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(false));
        public static readonly DependencyProperty HasSoundFieldProperty = HasSoundFieldPropertyKey.DependencyProperty;

        /// <summary>
        /// Whether the sound field is heard on headphones now, binaurally: as <see cref="Binaural"/> says, or, where it is
        /// null, as Windows says the default output is.
        /// </summary>
        public bool IsBinaural
        {
            get { return (bool)GetValue(IsBinauralProperty); }
            private set { SetValue(IsBinauralPropertyKey, value); }
        }

        private static readonly DependencyPropertyKey IsBinauralPropertyKey =
            DependencyProperty.RegisterReadOnly("IsBinaural", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(false));
        public static readonly DependencyProperty IsBinauralProperty = IsBinauralPropertyKey.DependencyProperty;

        /// <summary>Shows the next eye's view: both, then the left, then the right. The E key, over the video.</summary>
        public static RoutedUICommand NextEyeViewCommand { get; } =
            new RoutedUICommand("Next eye", "NextEyeView", typeof(MediaControlBase));

        /// <summary>Looks straight ahead again, at the field of view a spherical video starts at.</summary>
        public static RoutedUICommand ResetViewCommand { get; } =
            new RoutedUICommand("Reset view", "ResetView", typeof(MediaControlBase));

        private static void OnViewChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            ((MediaControlBase)d).OnViewChanged(e.Property);
        }

        /// <summary>
        /// Whether what is shown is two eyes' views side by side - a stereo frame side by side, both eyes, or both eyes'
        /// views of a spherical video: what is shown over the video, a subtitle, is shown over each.
        /// </summary>
        public bool ShowsSideBySide
        {
            get { return (bool)GetValue(ShowsSideBySideProperty); }
            private set { SetValue(ShowsSideBySidePropertyKey, value); }
        }

        private static readonly DependencyPropertyKey ShowsSideBySidePropertyKey =
            DependencyProperty.RegisterReadOnly("ShowsSideBySide", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(false));
        public static readonly DependencyProperty ShowsSideBySideProperty = ShowsSideBySidePropertyKey.DependencyProperty;

        #endregion

        #region Subtitle properties

        /// <summary>
        /// The track of subtitles shown, of <see cref="SubtitleTracks"/>; -1, as it is by default, for none - but a forced
        /// track, which is shown whether subtitles are on or not.
        /// </summary>
        public int SubtitleTrack
        {
            get { return (int)GetValue(SubtitleTrackProperty); }
            set { SetValue(SubtitleTrackProperty, value); }
        }

        public static readonly DependencyProperty SubtitleTrackProperty =
            DependencyProperty.Register("SubtitleTrack", typeof(int), typeof(MediaControlBase),
                new FrameworkPropertyMetadata(-1, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSubtitleTrackChanged));

        private static void OnSubtitleTrackChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            ((MediaControlBase)d).LoadSubtitles();
        }

        /// <summary>The tracks of subtitles the source has: of a file, its own and those of files beside it.</summary>
        public IReadOnlyList<SubtitleTrackInfo> SubtitleTracks
        {
            get { return (IReadOnlyList<SubtitleTrackInfo>)GetValue(SubtitleTracksProperty); }
            private set { SetValue(SubtitleTracksPropertyKey, value); }
        }

        private static readonly DependencyPropertyKey SubtitleTracksPropertyKey =
            DependencyProperty.RegisterReadOnly("SubtitleTracks", typeof(IReadOnlyList<SubtitleTrackInfo>), typeof(MediaControlBase),
                new PropertyMetadata(Array.Empty<SubtitleTrackInfo>()));
        public static readonly DependencyProperty SubtitleTracksProperty = SubtitleTracksPropertyKey.DependencyProperty;

        /// <summary>Whether the source has subtitles to choose.</summary>
        public bool HasSubtitles
        {
            get { return (bool)GetValue(HasSubtitlesProperty); }
            private set { SetValue(HasSubtitlesPropertyKey, value); }
        }

        private static readonly DependencyPropertyKey HasSubtitlesPropertyKey =
            DependencyProperty.RegisterReadOnly("HasSubtitles", typeof(bool), typeof(MediaControlBase), new PropertyMetadata(false));
        public static readonly DependencyProperty HasSubtitlesProperty = HasSubtitlesPropertyKey.DependencyProperty;

        /// <summary>The subtitle shown now, of the frame shown: empty where there is none. Lines apart by line breaks.</summary>
        public string SubtitleText
        {
            get { return (string)GetValue(SubtitleTextProperty); }
            private set { SetValue(SubtitleTextPropertyKey, value); }
        }

        private static readonly DependencyPropertyKey SubtitleTextPropertyKey =
            DependencyProperty.RegisterReadOnly("SubtitleText", typeof(string), typeof(MediaControlBase), new PropertyMetadata(string.Empty));
        public static readonly DependencyProperty SubtitleTextProperty = SubtitleTextPropertyKey.DependencyProperty;

        /// <summary>Shows the next track of subtitles: none, then each track, then none again. The C key, over the video.</summary>
        public static RoutedUICommand NextSubtitleTrackCommand { get; } =
            new RoutedUICommand("Next subtitles", "NextSubtitleTrack", typeof(MediaControlBase));

        #endregion

        static MediaControlBase()
        {
            // one template for every control made of this: each is styled as this, the drawing of frames aside
            DefaultStyleKeyProperty.OverrideMetadata(typeof(MediaControlBase), new FrameworkPropertyMetadata(typeof(MediaControlBase)));
        }

        protected MediaControlBase()
        {
            Loaded += VideoControl_Loaded;
            Unloaded += VideoControl_Unloaded;
            IsVisibleChanged += VideoControl_IsVisibleChanged;

            _hideTimer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher);
            _soundClock = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, SoundClock_Tick, Dispatcher);
            _soundClock.Stop();
            _hideTimer.Tick += HideTimer_Tick;

            // the buttons of any template, or of none: WPF's media commands, routed to the control
            CommandBindings.Add(new CommandBinding(MediaCommands.TogglePlayPause, (s, e) => TogglePlayPause(), CanPlayCommand));
            CommandBindings.Add(new CommandBinding(MediaCommands.Play, (s, e) => Play(), CanPlayCommand));
            CommandBindings.Add(new CommandBinding(MediaCommands.Pause, (s, e) => Pause(), CanPlayCommand));
            CommandBindings.Add(new CommandBinding(MediaCommands.Rewind, (s, e) => Rewind(), CanSeekCommand));
            CommandBindings.Add(new CommandBinding(MediaCommands.FastForward, (s, e) => FastForward(), CanSeekCommand));
            CommandBindings.Add(new CommandBinding(MediaCommands.MuteVolume, (s, e) => Mute = !Mute));
            CommandBindings.Add(new CommandBinding(ToggleRepeatCommand, (s, e) => ToggleRepeat(), CanSeekCommand));
            CommandBindings.Add(new CommandBinding(ToggleBinauralCommand, (s, e) => ToggleBinaural(), (s, e) => e.CanExecute = HasSoundField));
            CommandBindings.Add(new CommandBinding(StepBackwardCommand, (s, e) => StepBackward(), CanSeekCommand));
            CommandBindings.Add(new CommandBinding(StepForwardCommand, (s, e) => StepForward(), CanSeekCommand));
            CommandBindings.Add(new CommandBinding(TogglePositionFormatCommand, (s, e) => TogglePositionFormat(), CanSeekCommand));
            CommandBindings.Add(new CommandBinding(NextEyeViewCommand, (s, e) => NextEyeView(), (s, e) => e.CanExecute = IsStereo));
            CommandBindings.Add(new CommandBinding(ResetViewCommand, (s, e) => ResetView(), (s, e) => e.CanExecute = IsSpherical));
            CommandBindings.Add(new CommandBinding(NextSubtitleTrackCommand, (s, e) => NextSubtitleTrack(), (s, e) => e.CanExecute = HasSubtitles));
            CommandBindings.Add(new CommandBinding(ToggleFullScreenCommand, (s, e) => ToggleFullScreen()));
        }

        private void CanSeekCommand(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = SeekableSource != null && !IsStill;
        }

        /// <summary>Whether there is anything to play: a picture, shown and held, has not.</summary>
        private void CanPlayCommand(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = !IsStill;
        }

        private void VideoControl_Unloaded(object sender, RoutedEventArgs e)
        {
            _hidden = true;
            ApplyRunning();
        }

        /// <summary>
        /// Out of sight - on another tab, collapsed - nothing of the control is decoded, made or started. The sound and the
        /// clock wait with the video, rather than the sound queued playing out alone, and go on where they were when it is
        /// in sight again.
        /// </summary>
        private void VideoControl_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            _hidden = !(bool)e.NewValue;
            ApplyRunning();
        }

        private void VideoControl_Loaded(object sender, RoutedEventArgs e)
        {
            // a disposed control can still be loaded while it is in the tree: it starts nothing again
            if (_disposedValue)
                return;

            _hidden = !IsVisible;
            ApplyRunning();
            StartThreads();

            // the window it is in, closing, ends it: once of each window - it is loaded again of each tab shown - and of the
            //  one it is in as that closes alone, as it moves to a window over the screen and back
            var window = Window.GetWindow(this);
            if (window != null && _closingWindows.Add(window))
                window.Closing += Window_Closing;
        }

        private readonly HashSet<Window> _closingWindows = new HashSet<Window>();

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            var window = (Window)sender;
            window.Closing -= Window_Closing;
            _closingWindows.Remove(window);
            if (e.Cancel || Window.GetWindow(this) != window)
                return;
            _closed = true;
            HookRendering(false);
            StopThreads();
        }

        /// <summary>On the UI thread, as the control is disposed: unsubscribes from its windows and stops drawing for good.</summary>
        private void Detach()
        {
            _closed = true;
            HookRendering(false);
            foreach (var window in _closingWindows)
                window.Closing -= Window_Closing;
            _closingWindows.Clear();
        }

        /// <summary>Whether the window the control was in has closed: it draws nothing more.</summary>
        private bool _closed;

        private bool _renderingHooked;

        /// <summary>
        /// Draws at each frame WPF renders, or stops: in sight, and not of a closed window, it does. WPF renders the whole
        /// window at every refresh of the screen while any handler of <see cref="CompositionTarget.Rendering"/> is there,
        /// and allocates as it does: a control out of sight - on another tab - has nothing to draw.
        /// </summary>
        private void HookRendering(bool hook)
        {
            hook &= !_closed;
            if (hook == _renderingHooked)
                return;
            _renderingHooked = hook;
            var drawing = t_drawing ??= new List<MediaControlBase>();
            if (hook)
            {
                drawing.Add(this);
                if (drawing.Count == 1)
                    CompositionTarget.Rendering += AllRendering;
            }
            else
            {
                drawing.Remove(this);
                if (drawing.Count == 0)
                    CompositionTarget.Rendering -= AllRendering;
            }
            t_drawingNow = null;
        }

        // the controls of this thread that draw at each frame WPF renders, and the same as they are gone through
        [ThreadStatic]
        private static List<MediaControlBase> t_drawing;
        [ThreadStatic]
        private static MediaControlBase[] t_drawingNow;

        /// <summary>Called once every control of the thread has drawn its frame of a tick: what is shown of them all at once.</summary>
        [ThreadStatic]
        internal static Action t_allDrawn;

        /// <summary>One handler of all the thread's controls, each drawing in turn, and then what follows them all.</summary>
        private static void AllRendering(object sender, EventArgs e)
        {
            try
            {
                foreach (var control in t_drawingNow ??= t_drawing.ToArray())
                {
                    if (control._renderingHooked)
                        control.CompositionTarget_Rendering(sender, e);
                }
            }
            finally
            {
                t_allDrawn?.Invoke();
            }
        }

        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            this._image = this.Template.FindName("PART_Image", this) as Image;

            if (_seekSlider != null)
            {
                _seekSlider.ValueChanged -= SeekSlider_ValueChanged;
                _seekSlider.RemoveHandler(Thumb.DragStartedEvent, (DragStartedEventHandler)SeekSlider_DragStarted);
                _seekSlider.RemoveHandler(Thumb.DragCompletedEvent, (DragCompletedEventHandler)SeekSlider_DragCompleted);
            }

            _seekSlider = this.Template.FindName("PART_Seek", this) as Slider;
            _controlsBar = this.Template.FindName("PART_ControlsBar", this) as FrameworkElement;

            if (_seekSlider != null)
            {
                _seekSlider.ValueChanged += SeekSlider_ValueChanged;
                _seekSlider.AddHandler(Thumb.DragStartedEvent, (DragStartedEventHandler)SeekSlider_DragStarted);
                _seekSlider.AddHandler(Thumb.DragCompletedEvent, (DragCompletedEventHandler)SeekSlider_DragCompleted);
            }

            UpdateControls();
            UpdateControlsVisibility(false);
        }

        #region Trick play

        // The state the user asked for, kept here for the decode thread and the renderer: the dependency properties are the
        // UI thread's.
        private volatile bool _paused;
        private volatile int _rate = 1;

        /// <summary>The number of the seek asked for last: frames of the ones before it are not shown.</summary>
        private long _request;

        /// <summary>The number of the seek the frame shown last was of: the first of another is shown even paused.</summary>
        private long _shownRequest = -1;

        /// <summary>The number of the seek the clock was set for, by its first frame.</summary>
        private long _anchoredRequest = -1;

        /// <summary>The time the seek asked for last is to: what the clock starts at, of a file.</summary>
        private long _seekTime = -1;

        /// <summary>The number of the seek whose frames ran out - the end, or the start backwards; -1 while there are frames.</summary>
        private long _endedRequest = -1;

        // The sound waits from a seek until the first frame of it is shown, the video having to be decoded from the key frame
        // before: the queued sound of before it is let go of, on the decode thread, which the wave device is written from.
        private volatile bool _audioHold;
        private volatile bool _audioReset;

        // Whether the seek bar is being dragged, and whether its value is being set by playback, not by the user.
        private bool _dragging;
        private bool _updatingSlider;

        private ISeekableVideoSource SeekableSource => _source is ISeekableVideoSource seekable && seekable.CanSeek ? seekable : null;

        /// <summary>Whether what plays is live and not paused: its frames follow one another, and one not shown is made up for by the next.</summary>
        private protected bool IsLivePlaying => SeekableSource == null && !_paused;

        /// <summary>Plays forwards, at 1x - from the start again, where the video had come to its end.</summary>
        public void Play()
        {
            var seekable = SeekableSource;
            if (seekable != null && Interlocked.Read(ref _endedRequest) == Interlocked.Read(ref _request))
                SeekTo(seekable.StartTime, 1);
            else if (_rate != 1)
                SeekTo(CurrentTime(), 1);
            IsPaused = false;
        }

        public void Pause()
        {
            IsPaused = true;
        }

        public void TogglePlayPause()
        {
            if (IsPaused || _rate != 1)
                Play();
            else
                Pause();
        }

        /// <summary>Moves to a time from the start of the video, playing on, or paused, as before.</summary>
        public void Seek(TimeSpan position)
        {
            var seekable = SeekableSource;
            if (seekable == null)
                return;

            long time = seekable.StartTime + Math.Max(0, position.Ticks);
            if (seekable.Duration >= 0)
                time = Math.Min(time, seekable.StartTime + seekable.Duration);
            SeekTo(time, _rate);
        }

        /// <summary>Moves by a time, forwards or - below 0 - backwards.</summary>
        public void SeekBy(TimeSpan offset)
        {
            var seekable = SeekableSource;
            if (seekable == null)
                return;
            Seek(TimeSpan.FromTicks(CurrentTime() - seekable.StartTime + offset.Ticks));
        }

        /// <summary>Plays forwards faster: 2x, then 4x, then 8x, then 2x again.</summary>
        public void FastForward()
        {
            SetRate(_rate >= 2 && _rate < 8 ? _rate * 2 : 2);
        }

        /// <summary>Plays backwards: 1x, then 2x, 4x and 8x, then 1x again.</summary>
        public void Rewind()
        {
            SetRate(_rate <= -1 && _rate > -8 ? _rate * 2 : -1);
        }

        /// <summary>
        /// Steps back: a second, playing on as before; or of frames, to the frame before the one shown, paused - see
        /// <see cref="PositionFormat"/>.
        /// </summary>
        public void StepBackward() => Step(-1);

        /// <summary>
        /// Steps forward: a second, playing on as before; or of frames, to the frame after the one shown, paused - see
        /// <see cref="PositionFormat"/>.
        /// </summary>
        public void StepForward() => Step(1);

        /// <summary>Shows the position as frames, or as a time again: <see cref="PositionFormat"/> turned the other way.</summary>
        public void TogglePositionFormat()
        {
            PositionFormat = PositionFormat == PositionFormat.Time ? PositionFormat.Frames : PositionFormat.Time;
        }

        private void Step(int direction)
        {
            var seekable = SeekableSource;
            if (seekable == null || IsStill)
                return;
            if (PositionFormat == PositionFormat.Time)
            {
                SeekBy(TimeSpan.FromSeconds(direction));
                return;
            }

            // A frame on, paused there, as a player steps. Of a source that indexes its frames, that frame's time; of one
            // that does not, of the frame rate - half a frame from the frame wanted, as a seek is to the frame at a time or
            // the first after it.
            long current = CurrentTime();
            long target;
            long frame = seekable.FrameAt(current);
            if (frame >= 0)
            {
                long count = seekable.FrameCount;
                long next = Math.Clamp(frame + direction, 0, count > 0 ? count - 1 : long.MaxValue);
                target = seekable.TimeOfFrame(next);
                if (target < 0)
                    return;
            }
            else
            {
                long duration = FrameDuration();
                if (duration <= 0)
                    return;
                target = Math.Max(seekable.StartTime, current + direction * duration - duration / 2);
            }
            IsPaused = true;
            SeekTo(target, 1);
        }

        /// <summary>The time a frame is shown for, of the source's frame rate; 0 where it says none.</summary>
        private long FrameDuration()
        {
            var info = (_source as IVideoSource)?.VideoInfo;
            return info != null && info.FpsNom > 0 && info.FpsDenom > 0 ? TimeSpan.TicksPerSecond * info.FpsDenom / info.FpsNom : 0;
        }

        /// <summary>The frame shown, from 1, and of how many: of the source's index, or of its frame rate; null where neither is.</summary>
        private (long Frame, long Count)? FramesOf(long time)
        {
            var seekable = SeekableSource;
            if (seekable == null)
                return null;
            long frame = seekable.FrameAt(time);
            if (frame >= 0)
                return (frame + 1, seekable.FrameCount);
            long duration = FrameDuration();
            if (duration <= 0)
                return null;
            return ((time - seekable.StartTime + duration / 2) / duration + 1, seekable.Duration > 0 ? (seekable.Duration + duration / 2) / duration : -1);
        }

        /// <summary>Repeats the video as it ends, or stops repeating it: <see cref="Looping"/> turned the other way.</summary>
        public void ToggleRepeat()
        {
            Looping = !Looping;
        }

        /// <summary>
        /// Hears a sound field on headphones, or plays it on speakers again: <see cref="Binaural"/> set the other way of what
        /// it is heard on now, <see cref="IsBinaural"/>.
        /// </summary>
        public void ToggleBinaural()
        {
            Binaural = !IsBinaural;
        }

        /// <summary>
        /// Shows the next view of a stereo video: both eyes', then the left, then the right - see <see cref="EyeView"/> - then
        /// both for a 3D display - see <see cref="HalfSideBySide"/>.
        /// </summary>
        public void NextEyeView()
        {
            if (EyeView == EyeView.Both && !HalfSideBySide)
            {
                EyeView = EyeView.Left;
            }
            else if (EyeView == EyeView.Left)
            {
                EyeView = EyeView.Right;
            }
            else
            {
                // after the right eye's, both for a 3D display; after that, both as they are
                HalfSideBySide = EyeView != EyeView.Both;
                EyeView = EyeView.Both;
            }
        }

        /// <summary>Shows the next track's subtitles, and after the last none - see <see cref="SubtitleTrack"/>.</summary>
        public void NextSubtitleTrack()
        {
            SubtitleTrack = SubtitleTrack + 1 >= SubtitleTracks.Count ? -1 : SubtitleTrack + 1;
        }

        /// <summary>Plays at a rate, from the frame shown: see <see cref="PlaybackRate"/>.</summary>
        public void SetRate(int rate)
        {
            var seekable = SeekableSource;
            if (seekable == null)
                return;
            SeekTo(CurrentTime(), rate);
            IsPaused = false;
        }

        /// <summary>Whether a seek was asked for and none of its frames shown yet: decoding from the key frame before it.</summary>
        private bool IsSeekPending => _seekTime >= 0 && _shownRequest != Interlocked.Read(ref _request);

        /// <summary>
        /// The time of the frame shown - or sought, where none of the seek is shown yet: what a new rate, or a seek by an
        /// offset, plays on from. Not from the frame of before a seek, which a key pressed while it decodes would go back to.
        /// </summary>
        private long CurrentTime()
        {
            var seekable = SeekableSource;
            if (IsSeekPending)
                return _seekTime;
            long shown = Interlocked.Read(ref _lastShownTime);
            return shown >= 0 ? shown : seekable?.StartTime ?? 0;
        }

        private void SeekTo(long time, int rate)
        {
            var seekable = SeekableSource;
            if (seekable == null)
                return;

            _rate = rate;
            PlaybackRate = rate;
            _seekTime = time;
            Interlocked.Exchange(ref _request, seekable.Seek(time, rate));
            _audioHold = true;
            _audioReset = true;
            Wake();
            UpdateControls();
        }

        private void SetPaused(bool paused)
        {
            _paused = paused;
            ApplyRunning();
            UpdateControls();
            UpdateControlsVisibility(true);
        }

        /// <summary>Whether the control is out of sight - not yet shown, on another tab, collapsed - and nothing of it decoded.</summary>
        private volatile bool _hidden = true;

        /// <summary>Whether the clock and the sound stand still: paused, or out of sight.</summary>
        private bool IsHalted => _paused || _hidden;

        /// <summary>Runs the clock and the sound, or stops them where they are, as <see cref="IsHalted"/> says.</summary>
        private void ApplyRunning()
        {
            HookRendering(!_hidden);
            Wake();
            if (IsHalted)
                _stopwatch.Stop();
            else
                _stopwatch.Start();
            lock (_waveSync)
            {
                if (IsHalted)
                    _waveOut?.Pause();
                else
                    _waveOut?.Resume();
            }
        }

        /// <summary>The frames ran out, at the end or, backwards, the start: paused there, or, looping, from the start again.</summary>
        private void OnEnded(long request)
        {
            Interlocked.Exchange(ref _endedRequest, request);
            Dispatcher.InvokeAsync(() =>
            {
                if (Interlocked.Read(ref _request) != request)
                    return; // sought elsewhere since

                // a picture is shown and held: repeated, it would be handed out and drawn again at every frame
                if (_isLooping && _rate > 0 && !IsStill)
                {
                    Interlocked.Exchange(ref _endedRequest, -1);
                    SeekTo(SeekableSource?.StartTime ?? 0, _rate);
                }
                else
                {
                    IsPaused = true;
                }
            });
        }

        private void SeekSlider_DragStarted(object sender, DragStartedEventArgs e)
        {
            _dragging = true;
            UpdateControlsVisibility(true);
        }

        private void SeekSlider_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            _dragging = false;
            Seek(TimeSpan.FromTicks((long)_seekSlider.Value));
            ShowControlsForAWhile();
        }

        private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            // The user's, by a click on the bar, or a drag of its thumb: dragged, each move is a seek, which the source
            // takes the last of when it gets to it - the video follows the thumb as fast as it can be decoded.
            if (_updatingSlider)
                return;
            Seek(TimeSpan.FromTicks((long)e.NewValue));
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            ShowControlsForAWhile();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            // over the screen, Escape goes back, overlay or none: there is nothing else to leave it of
            if (!e.Handled && e.Key == Key.Escape && IsFullScreen)
            {
                IsFullScreen = false;
                e.Handled = true;
                return;
            }
            // the keys are the overlay's: without it, the host's
            if (e.Handled || !IsOverlayEnabled)
                return;

            // a picture has nothing to play, nor to seek in
            switch (e.Key)
            {
                case Key.Space when !IsStill:
                case Key.K when !IsStill:
                    TogglePlayPause();
                    break;
                case Key.J when !IsStill:
                    Rewind();
                    break;
                case Key.L when !IsStill:
                    FastForward();
                    break;
                case Key.Left when !IsStill:
                    StepBackward();
                    break;
                case Key.Right when !IsStill:
                    StepForward();
                    break;
                case Key.T when !IsStill && SeekableSource != null:
                    TogglePositionFormat();
                    break;
                case Key.Home when !IsStill:
                    Seek(TimeSpan.Zero);
                    break;
                case Key.End when !IsStill:
                    Seek(Duration);
                    break;
                case Key.R when !IsStill && SeekableSource != null:
                    ToggleRepeat();
                    break;
                case Key.H when HasSoundField:
                    ToggleBinaural();
                    break;
                case Key.M when HasAudio:
                    Mute = !Mute;
                    break;
                case Key.E when IsStereo:
                    NextEyeView();
                    break;
                case Key.C when HasSubtitles:
                    NextSubtitleTrack();
                    break;
                case Key.F:
                case Key.F11:
                    ToggleFullScreen();
                    break;
                default:
                    return;
            }
            e.Handled = true;
            ShowControlsForAWhile();
        }

        #endregion

        #region Showing and hiding the controls

        private readonly DispatcherTimer _hideTimer;

        /// <summary>Of a source of sound alone - which draws no frame - the source, and what shows the position of its sound.</summary>
        private volatile object _soundOnlySource;
        private readonly DispatcherTimer _soundClock;

        /// <summary>The position of sound alone: where the device is in it, as a video's is of the frame shown.</summary>
        private void SoundClock_Tick(object sender, EventArgs e)
        {
            if (!ReferenceEquals(_soundOnlySource, _source))
            {
                _soundClock.Stop();
                return;
            }
            long time = AudioClock();
            if (time >= 0)
            {
                Interlocked.Exchange(ref _lastShownTime, time);
                _shownRequest = Interlocked.Read(ref _request);
            }
            UpdatePosition();
        }

        /// <summary>Whether the mouse moved over the video, or a key was pressed, less than <see cref="ControlsHideDelay"/> ago.</summary>
        private bool _recentActivity;

        /// <summary>Where the mouse was last over the control: WPF tells of a move as what is under it changes too, of no move.</summary>
        private Point _lastMouse = new Point(double.NaN, double.NaN);

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var position = e.GetPosition(this);
            if (position == _lastMouse)
                return;
            _lastMouse = position;
            if (_viewDrag != null)
            {
                DragView(position);
                return; // looking around, not at the controls
            }
            ShowControlsForAWhile();
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            _lastMouse = new Point(double.NaN, double.NaN);
            _recentActivity = false;
            _hideTimer.Stop();
            UpdateControlsVisibility(true);
        }

        /// <summary>Shows the bar, and hides it again <see cref="ControlsHideDelay"/> from now, where it hides itself.</summary>
        private void ShowControlsForAWhile()
        {
            _recentActivity = true;
            _hideTimer.Stop();
            _hideTimer.Interval = ControlsHideDelay;
            _hideTimer.Start();
            UpdateControlsVisibility(true);
        }

        private void HideTimer_Tick(object sender, EventArgs e)
        {
            _hideTimer.Stop();
            _recentActivity = false;
            UpdateControlsVisibility(true);
        }

        /// <summary>
        /// Shows the bar or hides it: shown where it does not hide itself, and where it does, while paused, the seek bar
        /// dragged, the mouse on the bar, or moved over the video a moment ago.
        /// </summary>
        private void UpdateControlsVisibility(bool useTransitions)
        {
            bool visible = IsOverlayEnabled && ShowControls &&
                (!AutoHideControls || _paused || _dragging || _recentActivity || (_controlsBar?.IsMouseOver ?? false));
            AreControlsVisible = visible;
            VisualStateManager.GoToState(this, visible ? ControlsVisibleState : ControlsHiddenState, useTransitions);
        }

        private void UpdateControls()
        {
            UpdateViewState();

            // A live source is played as it comes: there is nothing to seek in, no other rate to play it at and no position
            // to show - pausing is all there is to do, and the template shows no more.
            bool canSeek = SeekableSource != null;
            if (CanSeek != canSeek)
            {
                CanSeek = canSeek;
                CommandManager.InvalidateRequerySuggested();
            }
            bool still = (_source as IVideoSource)?.IsStill ?? false;
            if (IsStill != still)
            {
                IsStill = still;
                CommandManager.InvalidateRequerySuggested();
            }
            IsPlaying = !_paused && _rate == 1;

            if (_seekSlider != null)
            {
                _updatingSlider = true;
                _seekSlider.Maximum = Math.Max(1, Duration.Ticks);
                _updatingSlider = false;
            }
            UpdatePosition();
        }

        private void UpdatePosition()
        {
            UpdateSubtitle();

            // the frame shown - but sought, and none of the seek shown yet, the time sought: the bar stays where it was let go,
            // rather than going back to the frame of before until the one after is decoded
            var seekable = SeekableSource;
            long shown = Interlocked.Read(ref _lastShownTime);
            if (IsSeekPending)
                shown = _seekTime;
            if (seekable != null && shown >= 0)
                Position = TimeSpan.FromTicks(Math.Max(0, shown - seekable.StartTime));
            // at the end - its frames run out, played forwards - the end itself: the last frame's time is a frame short of
            //  it, and the bar would stop short of its end, which a video of seconds shows
            if (seekable != null && !IsSeekPending && _rate > 0 && Duration > TimeSpan.Zero
                && Interlocked.Read(ref _endedRequest) == Interlocked.Read(ref _request))
                Position = Duration;

            // The thumb moved as it moves a pixel at least, or comes to either end: not of every frame, each of which would
            // box the value, and lay the bar out again - and the window's layout with it, which allocates as it goes.
            if (_seekSlider != null && !_dragging)
            {
                double value = Math.Min(_seekSlider.Maximum, Position.Ticks);
                double current = _seekSlider.Value;
                double perPixel = (_seekSlider.Maximum - _seekSlider.Minimum) / Math.Max(1, _seekSlider.ActualWidth);
                if (value != current && (Math.Abs(value - current) >= perPixel || value == _seekSlider.Maximum || value == _seekSlider.Minimum))
                {
                    _updatingSlider = true;
                    _seekSlider.Value = value;
                    _updatingSlider = false;
                }
            }

            // of frames: the frame shown, of how many, where they are known
            if (PositionFormat == PositionFormat.Frames && seekable != null && shown >= 0 && FramesOf(shown) is { } frames)
            {
                var (frame, count) = frames;
                if (frame != _timeTextSeconds || count != _timeTextDuration || _rate != _timeTextRate)
                {
                    _timeTextSeconds = frame;
                    _timeTextDuration = count;
                    _timeTextRate = _rate;
                    string frameRate = _rate == 1 ? "" : _rate > 0 ? $"  ×{_rate}" : $"  ◀×{-_rate}";
                    TimeText = count > 0 ? $"frame {frame} / {count}{frameRate}" : $"frame {frame}{frameRate}";
                }
                return;
            }

            // made again only as the second shown, the duration or the rate changes: not of every frame
            long seconds = (long)Position.TotalSeconds, durationSeconds = (long)Duration.TotalSeconds;
            if (seconds != _timeTextSeconds || durationSeconds != _timeTextDuration || _rate != _timeTextRate)
            {
                _timeTextSeconds = seconds;
                _timeTextDuration = durationSeconds;
                _timeTextRate = _rate;
                string rate = _rate == 1 ? "" : _rate > 0 ? $"  ×{_rate}" : $"  ◀×{-_rate}";
                TimeText = Duration > TimeSpan.Zero
                    ? $"{FormatTime(Position)} / {FormatTime(Duration)}{rate}"
                    : $"{FormatTime(Position)}{rate}";
            }
        }

        // what TimeText was made of last
        private long _timeTextSeconds = -1;
        private long _timeTextDuration = -1;
        private int _timeTextRate;

        private static string FormatTime(TimeSpan time)
        {
            return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
        }

        #endregion

        /// <summary>
        /// How far a frame's time may be from the clock before the clock is set by it again: a stream whose times jump -
        /// one that starts over, a live one the sender's clock has drifted from - is followed rather than frozen on, or
        /// raced through.
        /// </summary>
        private static readonly long ResyncThreshold = TimeSpan.FromSeconds(1).Ticks;

        // The playback clock: the stopwatch since the first frame shown, against the frames' own times since that one's, at
        // the rate played - backwards, the clock runs down.
        private long _clockFrameTime = -1;
        private long _clockStart;

        /// <summary>The time of the frame shown last; -1 before the first.</summary>
        private long _lastShownTime = -1;

        /// <summary>How late after the sound a frame may be shown: later, it is let go of, for the video to catch up.</summary>
        private static readonly long LateFrame = TimeSpan.FromMilliseconds(100).Ticks;
        private const int MaxLateFramesDropped = 10;
        private int _lateFramesDropped;

        // The sound's clock: the time the device's position 0 is at - from the first frame of a time queued since it was
        // reset or made, and the bytes queued before it - and how many bytes it plays a second, its position counting on
        // from there. -1 where the sound has no time: of a source that gives none, or none of a time queued yet.
        private long _audioClockStart = -1;
        private long _audioBytesPerSecond;
        private long _audioBytesQueued;

        /// <summary>
        /// The time of the sound the device is playing, on the clock of the video's frames: -1 where none of a time plays -
        /// paused, sought and not yet playing, played at another rate than 1, or all of it played.
        /// </summary>
        private long AudioClock()
        {
            if (IsHalted || _rate != 1 || _audioHold)
                return -1;

            var waveOut = _waveOut;
            if (waveOut == null || waveOut.QueuedFrames <= 0)
                return -1;

            // What the sound's thread last read of the device, and the time since: the UI thread does not ask the device -
            // a call into the system's mixer, under the lock the sound is queued under, of each control at each frame.
            long time, at;
            int version;
            do
            {
                version = Volatile.Read(ref _audioClockVersion);
                time = Volatile.Read(ref _audioClockTime);
                at = Volatile.Read(ref _audioClockAt);
            }
            while ((version & 1) != 0 || version != Volatile.Read(ref _audioClockVersion));

            long since = Stopwatch.GetTimestamp() - at;
            if (time < 0 || since > AudioClockStale)
                return -1;
            return time + since * TimeSpan.TicksPerSecond / Stopwatch.Frequency;
        }

        // The sound's clock as the sound's thread read it, and when, by the stopwatch's timestamp: -1 where there is none.
        // Written under _waveSync, the version odd meanwhile, and read without it.
        private long _audioClockTime = -1;
        private long _audioClockAt;
        private int _audioClockVersion;
        private long _audioClockRead;
        private static readonly long AudioClockInterval = Stopwatch.Frequency * 50 / 1000;
        private static readonly long AudioClockStale = Stopwatch.Frequency / 4;
        private static readonly long AudioClockGap = TimeSpan.FromMilliseconds(200).Ticks;

        /// <summary>Under _waveSync: the sound's clock as it is now, for <see cref="AudioClock"/>.</summary>
        private void SetAudioClock(long time)
        {
            Interlocked.Increment(ref _audioClockVersion);
            Volatile.Write(ref _audioClockTime, time);
            Volatile.Write(ref _audioClockAt, Stopwatch.GetTimestamp());
            Interlocked.Increment(ref _audioClockVersion);
        }

        /// <summary>
        /// Of the sound's thread, every <see cref="AudioClockInterval"/>: the time of the sound the device is playing, read
        /// of the device's position. Between two readings the sound plays on at its rate, which is what is counted.
        /// </summary>
        private void ReadAudioClock()
        {
            long now = Stopwatch.GetTimestamp();
            if (now - _audioClockRead < AudioClockInterval)
                return;
            _audioClockRead = now;

            lock (_waveSync)
            {
                long time = -1;
                if (_waveOut != null && !_audioCushioning && _audioClockStart >= 0 && _audioBytesPerSecond > 0 && _waveOut.QueuedFrames > 0)
                {
                    try
                    {
                        time = _audioClockStart + _waveOut.GetPosition() * TimeSpan.TicksPerSecond / _audioBytesPerSecond;
                    }
                    catch (Exception)
                    {
                        // a device that does not tell its position in bytes
                    }
                }
                if (time >= 0 || Volatile.Read(ref _audioClockTime) >= 0)
                    SetAudioClock(time);
            }
        }

        #region Stereo and spherical view

        /// <summary>
        /// Whether the control draws a spherical video as a view into the sphere: if not, it shows it flat, and it is not
        /// looked around.
        /// </summary>
        protected virtual bool CanShowSpherical => false;

        /// <summary>
        /// What is shown of a frame of the source: the eye and the view, of the layout and projection the source says, but
        /// where the control's properties say otherwise. On the UI thread.
        /// </summary>
        protected VideoView GetView(VideoInfo info)
        {
            var layout = StereoLayout ?? info?.StereoLayout ?? WPF.StereoLayout.Mono;
            var projection = Projection ?? info?.Projection ?? VideoProjection.Flat;
            if (!CanShowSpherical)
                projection = VideoProjection.Flat;
            var bounds = info != null && info.Projection == VideoProjection.Equirectangular ? info.ProjectionBounds : ProjectionBounds.Half;
            return new VideoView(EyeView, layout, projection, bounds, Yaw, Pitch, FieldOfView, HalfSideBySide);
        }

        /// <summary>
        /// Draws the frame shown last again, of the view as it is now: as the view is turned, paused. Whether the control
        /// could - if not, the frame is decoded again.
        /// </summary>
        protected virtual bool RedrawView() => false;

        /// <summary>
        /// Whether a view turned, that <see cref="RedrawView"/> did not draw, takes the frame decoded again: where the control
        /// draws the view from a frame it no longer has - of another size since. Asked once of a size: the frame comes later.
        /// </summary>
        protected virtual bool TurnedViewNeedsFrame() => false;

        private void UpdateViewState()
        {
            var view = GetView(_source?.VideoInfo);
            bool stereo = view.Layout != WPF.StereoLayout.Mono;
            bool spherical = view.Projection == VideoProjection.Equirectangular;
            Volatile.Write(ref _listenerYaw, spherical ? view.Yaw : 0);
            Volatile.Write(ref _listenerPitch, spherical ? view.Pitch : 0);
            // half side by side is for a display that shows one picture of the two: what is drawn over it is drawn once
            ShowsSideBySide = (view.IsBothSpherical && !view.HalfSideBySide) ||
                (view.Projection == VideoProjection.Flat && view.Layout == WPF.StereoLayout.SideBySide && view.Eye == EyeView.Both);
            if (IsStereo != stereo || IsSpherical != spherical)
            {
                IsStereo = stereo;
                IsSpherical = spherical;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        private void OnViewChanged(DependencyProperty property)
        {
            UpdateViewState();
            if (RedrawView())
                return;

            // paused, a new frame comes only of a seek: the one shown, decoded again - not as the view is turned, which a
            // control that can turn it redraws, but of a size it was not drawn at: the control resized while paused
            bool turned = (property == YawProperty || property == PitchProperty || property == FieldOfViewProperty) && !TurnedViewNeedsFrame();
            if (!turned && _paused && SeekableSource != null && Interlocked.Read(ref _lastShownTime) >= 0)
                SeekTo(CurrentTime(), _rate);
        }

        /// <summary>Looks straight ahead again, at the field of view a view starts at.</summary>
        public void ResetView()
        {
            Yaw = 0;
            Pitch = 0;
            FieldOfView = DefaultFieldOfView;
        }

        // A drag of the view: where the mouse was last, while the left button is down over the video.
        private Point? _viewDrag;

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            // a double click of the video - not of the bar - to the whole of the screen and back, as a player's; of a
            //  spherical video, which a double click looks straight ahead in, the F key
            if (!e.Handled && !IsSpherical && e.ClickCount == 2 && IsOverlayEnabled && !(_controlsBar?.IsMouseOver ?? false))
            {
                ToggleFullScreen();
                e.Handled = true;
                return;
            }
            if (e.Handled || !IsSpherical || (_controlsBar?.IsMouseOver ?? false))
                return;
            if (e.ClickCount == 2)
            {
                ResetView();
                e.Handled = true;
                return;
            }
            _viewDrag = e.GetPosition(this);
            CaptureMouse();
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (_viewDrag == null)
                return;
            _viewDrag = null;
            ReleaseMouseCapture();
            e.Handled = true;
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            _viewDrag = null;
        }

        /// <summary>
        /// The view follows the mouse, as if the picture were held and moved: dragged right, it looks left - by as many degrees
        /// as the pixels moved are of the field of view.
        /// </summary>
        private void DragView(Point position)
        {
            var last = _viewDrag.Value;
            _viewDrag = position;
            var view = GetView(_source?.VideoInfo);
            double viewWidth = Math.Max(1, ActualWidth / (view.IsBothSpherical && !view.HalfSideBySide ? 2 : 1));
            double degreesPerPixel = FieldOfView / viewWidth;
            Yaw = NormalizeYaw(Yaw - (position.X - last.X) * degreesPerPixel);
            Pitch += (position.Y - last.Y) * degreesPerPixel;
        }

        private static double NormalizeYaw(double yaw)
        {
            yaw %= 360;
            return yaw > 180 ? yaw - 360 : yaw < -180 ? yaw + 360 : yaw;
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            if (e.Handled || !IsSpherical)
                return;
            // a notch in, a tenth closer
            FieldOfView *= Math.Pow(0.9, e.Delta / 120.0);
            e.Handled = true;
        }

        #endregion

        #region Subtitles

        // The subtitles of the track shown, and those shown now: the first and last of them, and how many.
        private IReadOnlyList<Subtitle> _subtitles = Array.Empty<Subtitle>();
        private (int First, int Last, int Count) _shownSubtitles = (-1, -1, 0);

        /// <summary>
        /// The source's tracks of subtitles, as it is initialized: the track chosen kept where the source has it. On the UI
        /// thread.
        /// </summary>
        private void UpdateSubtitleTracks()
        {
            var tracks = (_source as ISubtitleSource)?.SubtitleTracks ?? Array.Empty<SubtitleTrackInfo>();
            if (!ReferenceEquals(tracks, SubtitleTracks))
            {
                SubtitleTracks = tracks;
                HasSubtitles = tracks.Count > 0;
                CommandManager.InvalidateRequerySuggested();
                if (SubtitleTrack >= tracks.Count)
                    SubtitleTrack = -1;
            }
            LoadSubtitles();
        }

        /// <summary>The subtitles of the track chosen - or, of none, of a forced track - shown from the frame shown.</summary>
        private void LoadSubtitles()
        {
            var source = _source as ISubtitleSource;
            var tracks = SubtitleTracks;
            int track = SubtitleTrack;
            if (track < 0)
            {
                track = -1;
                for (int i = 0; i < tracks.Count; i++)
                    if (tracks[i].Forced) { track = i; break; }
            }
            _subtitles = source != null && track >= 0 && track < tracks.Count ? source.GetSubtitles(track) : Array.Empty<Subtitle>();
            _shownSubtitles = (-1, -1, 0);
            SubtitleText = string.Empty;
            UpdateSubtitle();
        }

        /// <summary>
        /// The subtitle of the frame shown: those shown at its time, all of them where they overlap. The text is made again
        /// only as they change, not of every frame.
        /// </summary>
        private void UpdateSubtitle()
        {
            var subtitles = _subtitles;
            long time = Interlocked.Read(ref _lastShownTime);
            if (subtitles.Count == 0 || time < 0)
            {
                SetShownSubtitles(-1, -1, 0);
                return;
            }

            // the last to start at or before the time, then back over those still shown - a few at most overlap
            int low = 0, high = subtitles.Count - 1, last = -1;
            while (low <= high)
            {
                int middle = (low + high) / 2;
                if (subtitles[middle].Start <= time)
                {
                    last = middle;
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }
            int first = -1, count = 0, lastShown = -1;
            for (int i = last; i >= 0 && i > last - MaxOverlappingSubtitles; i--)
            {
                if (subtitles[i].End > time)
                {
                    first = i;
                    if (lastShown < 0)
                        lastShown = i;
                    count++;
                }
            }
            SetShownSubtitles(first, lastShown, count);
        }

        private const int MaxOverlappingSubtitles = 8;

        private void SetShownSubtitles(int first, int last, int count)
        {
            if (_shownSubtitles == (first, last, count))
                return;
            _shownSubtitles = (first, last, count);
            if (count == 0)
            {
                SubtitleText = string.Empty;
                return;
            }
            if (count == 1)
            {
                SubtitleText = _subtitles[first].Text;
                return;
            }

            // overlapping: each shown, in the order they started
            long time = Interlocked.Read(ref _lastShownTime);
            var lines = new List<string>(count);
            for (int i = first; i <= last; i++)
                if (_subtitles[i].Start <= time && _subtitles[i].End > time)
                    lines.Add(_subtitles[i].Text);
            SubtitleText = string.Join("\n", lines);
        }

        #endregion

        #region Drawing

        /// <summary>Whether there is a surface to draw on. Asked by the video's thread as well as the UI's.</summary>
        protected abstract bool HasSurface { get; }

        /// <summary>
        /// Makes the surface frames of this format are drawn on, the source of the template's image. On the UI thread.
        /// </summary>
        /// <returns>Whether it was made: frames are not decoded until it is.</returns>
        protected abstract bool CreateSurface(Image image, VideoInfo videoInfo);

        /// <summary>
        /// Lets go of the surface, for another to be made: at the end of a source that cannot be sought in, whose next play
        /// is of a source made again. On the video's thread - what belongs to the UI's is let go of there.
        /// </summary>
        protected abstract void ReleaseSurface();

        /// <summary>
        /// Draws a frame, in the format the source gives - see <see cref="VideoInfo.PixelFormat"/>. On the UI thread, as each
        /// is due; the frame goes back to the source after.
        /// </summary>
        protected abstract void Present(object frame, VideoInfo videoInfo);

        /// <summary>
        /// Whether a frame can be drawn now, asked before one is taken to <see cref="Present"/>: where not, the frame stays
        /// queued for the next pass. What it took to say so - a lock - is <see cref="Present"/>'s, or given back by
        /// <see cref="CancelPresent"/> where there is no frame after all.
        /// </summary>
        private protected virtual bool BeginPresent() => true;

        /// <summary>No frame is presented after <see cref="BeginPresent"/> said one could be.</summary>
        private protected virtual void CancelPresent() { }

        /// <summary>
        /// The next frame, not yet due, on a pass that presents none: what of it can be done before it is due - a large
        /// frame converted - is done now, on a pass with time to spare, and not on the pass that presents it, which then
        /// runs late, and the frame shows late. It is presented as ever when due - see <see cref="PresentingFrame"/> - or let
        /// go of unshown: a seek, a frame late. Handed over once or more.
        /// </summary>
        private protected virtual void Prepare(object frame, long timestamp, long request, VideoInfo videoInfo) { }

        /// <summary>Of the frame being presented, its time and the request it is of: with the frame, what it is.</summary>
        private protected (long Timestamp, long Request) PresentingFrame { get; private set; }

        /// <summary>
        /// The source, before it is initialized: where the control would rather have frames of another format than the
        /// source's own, it asks for it here.
        /// </summary>
        protected virtual void OnSourceInitializing(IVideoSource source) { }

        #endregion

        private void CompositionTarget_Rendering(object sender, EventArgs e)
        {
            if (!HasSurface)
                return;

            (object Frame, long Timestamp, long Request, long Queued) next;
            long request = Interlocked.Read(ref _request);
            while (true)
            {
                if (!_videoOut.TryPeek(out next))
                    return;
                if (next.Request >= request)
                    break;
                // of before a seek
                if (_videoOut.TryDequeue(out var stale))
                    _source.ReturnVideoFrame(stale.Frame);
                _videoWake.Set();
            }

            // The first frame of a seek sets the clock: at the time sought, of a file - the key frame after it, played fast,
            // is shown when the clock gets to it - else at the frame's own. It is shown even paused: it is what was sought to.
            // A file's clock starts as its first frame is shown; a live source's as its first frame came, so that showing it
            // late - the first, held up by the bitmap made for it - does not hold every frame after it back by as long, and
            // the source with them, whose next frame waits for room.
            bool first = next.Request != _shownRequest;
            if (next.Request != _anchoredRequest && next.Timestamp >= 0)
            {
                _anchoredRequest = next.Request;
                bool live = SeekableSource == null;
                _clockFrameTime = !live && _seekTime >= 0 ? _seekTime : next.Timestamp;
                _clockStart = live ? next.Queued : _stopwatch.Elapsed.Ticks;
            }
            if (_paused && !first)
                return;

            int rate = _rate;
            if (next.Timestamp >= 0 && !(first && _paused))
            {
                // A frame of before the one shown - which a decoder that joined a stream between its key frames can hand
                // out late - is dropped rather than shown out of order; a jump back as far as a resync is followed.
                long behind = rate > 0 ? _lastShownTime - next.Timestamp : next.Timestamp - _lastShownTime;
                if (!first && _lastShownTime >= 0 && behind > 0 && behind <= ResyncThreshold)
                {
                    if (_videoOut.TryDequeue(out var late))
                        _source.ReturnVideoFrame(late.Frame);
                    _videoWake.Set();
                    return;
                }

                // Each frame is shown at its own time, as the source gives it - of the file's samples, of the RTP
                // timestamps, of the capture - against the clock, at the rate played. Where sound plays, of a time, the
                // clock is the sound's: what of it the device has played. The stopwatch carries on from there where the
                // sound stops - at its end, or the decode thread held up - and sound playing again takes the clock back.
                long now = _stopwatch.Elapsed.Ticks;
                long audio = AudioClock();
                if (audio >= 0)
                {
                    _clockFrameTime = audio;
                    _clockStart = now;
                }
                long clock = _clockFrameTime + (now - _clockStart) * rate;

                // A live frame cannot come early. One that came ahead of the clock shows that the clock is behind the
                // source - by as much more as the frame it was set by took to come, the first, made slow by buffers
                // touched for the first time - and moves it on: the clock keeps to the quickest the frames have come,
                // and none waits for a delay that was another's.
                if (audio < 0 && SeekableSource == null && _clockFrameTime >= 0)
                {
                    long early = next.Timestamp - (_clockFrameTime + (next.Queued - _clockStart));
                    if (early > 0)
                    {
                        _clockFrameTime += early;
                        clock += early;
                    }
                }

                long ahead = (next.Timestamp - clock) * Math.Sign(rate);

                // Behind the sound, frames are let go of until one is in time - as many as are behind, but never so many in
                // a row that a decoder slower than the video shows nothing.
                if (audio >= 0 && -ahead > LateFrame && _lateFramesDropped < MaxLateFramesDropped)
                {
                    if (_videoOut.TryDequeue(out var behindSound))
                        _source.ReturnVideoFrame(behindSound.Frame);
                    _videoWake.Set();
                    _lateFramesDropped++;
                    return;
                }
                _lateFramesDropped = 0;

                // A stream's times may jump either way, and are followed - from when the frame came, as the clock starts:
                // set from when it is shown, a frame late in the queue would leave every frame after it waiting as long.
                // A file's are its own - played fast, or of key frames alone, frames can be far apart - and a frame ahead
                // of the clock is waited for: only a clock run ahead of frames decoded too slowly is set again.
                bool live = SeekableSource == null;
                long off = live ? Math.Abs(ahead) : -ahead;
                if (_clockFrameTime < 0 || off > ResyncThreshold * Math.Abs(rate))
                {
                    _clockFrameTime = next.Timestamp;
                    _clockStart = live ? next.Queued : now;
                }
                else if (ahead > 0)
                {
                    if (_source.VideoInfo is VideoInfo nextInfo)
                        Prepare(next.Frame, next.Timestamp, next.Request, nextInfo);
                    return;
                }

                if (Log.InfoEnabled) Log.Info($"Video {next.Timestamp / (double)TimeSpan.TicksPerSecond}, clock {clock / (double)TimeSpan.TicksPerSecond}");
            }

            // a surface that cannot be drawn on now: the frame waits for the next pass, and is not let go of unshown
            if (!BeginPresent())
                return;
            if (!_videoOut.TryDequeue(out next))
            {
                CancelPresent();
                return;
            }

            // Live, a frame with a frame behind it that is due too is late: it is let go of, and the newer shown - the
            // newest of a screen captured faster than it is drawn. A frame not yet due behind it, as a decoder hands a
            // group of pictures out at once, waits its turn: frames are let go of for being late, not for being older.
            if (SeekableSource == null && _clockFrameTime >= 0)
            {
                long clockNow = _clockFrameTime + (_stopwatch.Elapsed.Ticks - _clockStart);
                while (_videoOut.TryPeek(out var behind) && behind.Timestamp >= 0 && behind.Timestamp <= clockNow
                    && _videoOut.TryDequeue(out var newer))
                {
                    _source.ReturnVideoFrame(next.Frame);
                    next = newer;
                }
            }

            object decoded = next.Frame;
            _videoFrames++;
            _shownRequest = next.Request;
            if (next.Timestamp >= 0)
                Interlocked.Exchange(ref _lastShownTime, next.Timestamp);
            if (first && _audioHold)
            {
                _audioHold = false;
                _audioWake.Set();
            }
            _videoWake.Set(); // room for the next frame

            var videoInfo = _source.VideoInfo;
            if(videoInfo == null)
            {
                CancelPresent();
                _source.ReturnVideoFrame(decoded);
                return;
            }

            PresentingFrame = (next.Timestamp, next.Request);
            Present(decoded, videoInfo);

            _source.ReturnVideoFrame(decoded);

            UpdatePosition();
        }

        private async Task InitializeVideo(IVideoSource videoSource)
        {
            InitializeSource(videoSource);

            // a picture to draw: of a file of sound alone, there is none - its size 0 - and no surface is made for it, whose
            // bitmap or texture of no size would be refused on every pass; the sound plays on its own thread all the same
            var videoInfo = videoSource.VideoInfo;
            bool picture = videoInfo != null && videoInfo.OriginalWidth > 0 && videoInfo.OriginalHeight > 0;
            await Dispatcher.InvokeAsync(() =>
            {
                // disposed while the source started: no surface or timer, which would keep the control alive
                if (_disposedValue)
                    return;

                var image = this._image;
                if (picture && (image == null || !CreateSurface(image, videoInfo)))
                    return;
                if (!picture)
                {
                    // of sound alone: not made again at every pass, and the position is the sound's
                    _soundOnlySource = videoSource;
                    _soundClock.Start();
                }

                // of sound alone, the bar as of a video: its time, and seeking in it
                if (IsHalted)
                    this._stopwatch.Reset();
                else
                    this._stopwatch.Restart();

                var seekable = SeekableSource;
                Duration = seekable != null && seekable.Duration > 0 ? TimeSpan.FromTicks(seekable.Duration) : TimeSpan.Zero;
                UpdateSubtitleTracks();
                UpdateControls();
            });
        }

        private Task UninitializeVideo(IVideoSource videoSource)
        {
            while (_videoOut.TryDequeue(out var sample))
                videoSource.ReturnVideoFrame(sample.Frame);
            ReleaseSurface();

            if (_isLooping)
                StartPlaying();

            return Task.CompletedTask;
        }


        #region Decode threads

        // Each control decodes on two threads of its own, the video's and the sound's: neither waits for the other, nor
        // for another control - a camera started, a file opened, a seek decoded through a long group of pictures. Each
        // sleeps until there is room for what it makes - a frame shown, a buffer of sound played - or something is asked
        // of it, and looks again after IdleWait where its source had nothing ready.
        private Thread _videoThread;
        private Thread _audioThread;
        private readonly AutoResetEvent _videoWake = new AutoResetEvent(false);
        private readonly AutoResetEvent _audioWake = new AutoResetEvent(false);
        private StopFlag _stop;

        /// <summary>Asks a pair of threads to end: each pair has its own, so threads started again never run beside old ones.</summary>
        private sealed class StopFlag
        {
            public volatile bool Requested;
        }
        private const int IdleWait = 5;

        // A source is initialized by one thread at a time: both need it, and its initialization reads the file, or
        // connects, once.
        private readonly object _initLock = new object();

        private void InitializeSource(object source)
        {
            lock (_initLock)
            {
                if (source is IVideoSource video)
                {
                    OnSourceInitializing(video);
                    video.InitializeAsync().GetAwaiter().GetResult();
                }
                else if (source is IAudioSource audio)
                    audio.InitializeAsync().GetAwaiter().GetResult();
            }
        }

        private void StartThreads()
        {
            if (_videoThread != null)
                return;

            var stop = _stop = new StopFlag();
            _videoThread = new Thread(() => VideoLoop(stop)) { IsBackground = true, Name = "MediaControl video" };
            _audioThread = new Thread(() => AudioLoop(stop)) { IsBackground = true, Name = "MediaControl audio" };
            _videoThread.Start();
            _audioThread.Start();
        }

        /// <summary>Ends the threads, without waiting for them: what they are doing may need the UI thread.</summary>
        private void StopThreads()
        {
            if (_stop != null)
                _stop.Requested = true;
            _videoThread = null;
            _audioThread = null;
            Wake();
        }

        private void Wake()
        {
            _videoWake.Set();
            _audioWake.Set();
        }

        private void VideoLoop(StopFlag stop)
        {
            // the source told it is out of sight, or in sight again, as the control is: of this thread, between its reads -
            // once it is initialized, which it is in sight, and as its surface is made
            bool suspended = false;
            IVideoSource told = null;
            while (!stop.Requested)
            {
                bool worked = false;
                try
                {
                    bool hidden = _hidden;
                    if (_source is IVideoSource shown && HasSurface)
                    {
                        if (!ReferenceEquals(shown, told))
                        {
                            told = shown;
                            suspended = false;
                        }
                        if (hidden != suspended)
                        {
                            shown.SetSuspended(hidden);
                            suspended = hidden;
                        }
                    }
                    if (!hidden && _source is IVideoSource videoSource)
                        worked = DecodeVideoPass(videoSource);
                }
                catch (Exception ex)
                {
                    if (Log.ErrorEnabled) Log.Error(ex.Message, ex);
                }

                if (!worked)
                    _videoWake.WaitOne(IdleWait);
            }
        }

        private void AudioLoop(StopFlag stop)
        {
            while (!stop.Requested)
            {
                bool worked = false;
                try
                {
                    if (!_hidden && _source is IAudioSource audioSource)
                        worked = DecodeAudioPass(audioSource);
                }
                catch (Exception ex)
                {
                    if (Log.ErrorEnabled) Log.Error(ex.Message, ex);
                }

                ReadAudioClock();
                if (!worked)
                    _audioWake.WaitOne(IdleWait);
            }
        }

        /// <summary>How many frames of a live source are taken ahead of the one shown: a group of pictures' worth, roughly.</summary>
        private const int LiveQueueLength = 4;

        /// <summary>
        /// How many of a file's frames are decoded ahead of the one shown. With one, the decoder waits for each frame to be
        /// taken before it starts on the next: a video whose frames take nearly as long to decode as they are shown - 8K -
        /// falls behind at the first slow one and never catches up, each frame let go of for being late waited for as long.
        /// </summary>
        private const int FileQueueLength = 3;

        /// <returns>Whether a frame was made, or let go of: there may be more to do at once.</returns>
        private bool DecodeVideoPass(IVideoSource videoSource)
        {
            var seekable = SeekableSource;
            if (!HasSurface)
            {
                if (ReferenceEquals(_soundOnlySource, videoSource))
                    return false; // sound alone: nothing to draw
                InitializeVideo(videoSource).GetAwaiter().GetResult();
                if (!HasSurface)
                    return false;
            }

            // the frames ran out: nothing more to decode, until a seek
            bool ended = seekable != null && Interlocked.Read(ref _endedRequest) == Interlocked.Read(ref _request);

            // A file's frames are each shown at a time of their own, decoded a few ahead. A live source's are taken as they come,
            // a few ahead - the next frame of a screen captured as the last is drawn, a group of pictures a decoder hands out
            // at once - each shown at its own time, and those late let go of by the renderer. Paused, the oldest is let go
            // of to take the next, so that what is live is what is shown on play.
            bool live = seekable == null;
            if (live && _paused && _videoOut.Count >= LiveQueueLength && _videoOut.TryDequeue(out var stale))
                videoSource.ReturnVideoFrame(stale.Frame);
            if (!ended && _videoOut.Count < (live ? LiveQueueLength : FileQueueLength))
            {
                var sample = videoSource.GetVideoFrame(out long timestamp);
                if (sample == null)
                {
                    if (seekable != null)
                        OnEnded(seekable.Request);
                    else
                        UninitializeVideo(videoSource);
                    return false;
                }

                if (sample is byte[] bytes && bytes.Length == 0)
                    return false; // none ready yet

                // read after the frame: a seek is done before the frame after it is handed out, on this thread
                long request = seekable?.Request ?? 0;
                _videoOut.Enqueue((sample, timestamp, request, _stopwatch.Elapsed.Ticks));
                return true;
            }

            return false;
        }

        /// <returns>Whether sound was queued, or let go of: there may be more to do at once.</returns>
        private bool DecodeAudioPass(IAudioSource audioSource)
        {
            if (_waveOut == null)
            {
                // a source of video is initialized by the video's thread: the sound waits for it rather than initialize it
                // a second time beside it
                if (audioSource.AudioInfo == null && _source is IVideoSource)
                    return false;
                InitializeAudio(audioSource);
                if (_waveOut == null)
                    return false;
            }

            // of headphones or speakers anew: what is queued is let go of, and the sound goes on from what comes next
            if (Interlocked.Exchange(ref _audioOutputChanged, 0) != 0)
                CreateAudioOutput(audioSource.AudioInfo);

            if (_audioReset)
            {
                _audioReset = false;
                lock (_waveSync)
                {
                    _ambisonics?.Reset();
                    if (_waveOut != null)
                    {
                        _waveOut.Reset();
                        _audioCushioning = false;
                        _audioCushioned = false;
                        _audioClockStart = -1;
                        SetAudioClock(-1);
                        _audioBytesQueued = 0;
                        if (IsHalted)
                            _waveOut.Pause();
                        else
                            _waveOut.Resume();
                    }
                }
            }

            // A source of no video has no frame for the sound to wait for; a live one keeps sending while it would wait, and
            // what it sent would be played that late - the video follows the sound's clock instead, where it has one.
            if (_audioHold && ((_source as IVideoSource)?.VideoInfo == null || SeekableSource == null || ReferenceEquals(_soundOnlySource, _source)))
                _audioHold = false;

            // As much sound as the queue is short of, or, live and paused, whatever comes, to let go of. Live and muted, it is
            // let go of too, rather than played as silence: the device has nothing queued then, the video goes by its own
            // clock, and the UI thread does not ask a device of each control its position at every frame - of a wall of
            // muted cameras, most of what that thread did.
            bool live = SeekableSource == null;
            bool unheard = live && (_paused || _isMute);
            bool worked = false;
            // the cushion is queued whatever the queue holds: of sound that comes a frame at a time the queue is full short of it
            while (_waveOut != null && !_audioHold && (IsAudioQueueShort() || unheard || _audioCushioning))
            {
                if (!DecodeAudio(audioSource, drop: unheard, out bool queued))
                {
                    _audioBatchLength = 0;
                    UninitializeAudio(audioSource);
                    return false;
                }
                if (!queued)
                    break; // none ready yet
                worked = true;
            }
            FlushAudioBatch();
            if (live && !unheard)
                CushionLiveAudio();

            // Of sound alone, its end is the end, as a video's last frame is: once all of it has played.
            if (ReferenceEquals(_soundOnlySource, _source) && SeekableSource is { } seekable && _source is MediaSourceBase source &&
                source.IsAudioEnded && _waveOut != null && _waveOut.QueuedFrames == 0 &&
                Interlocked.Read(ref _endedRequest) != seekable.Request && seekable.Request == Interlocked.Read(ref _request))
                OnEnded(seekable.Request);
            return worked;
        }

        #endregion

        private Task InitializeAudio(IAudioSource audioSource)
        {
            InitializeSource(audioSource);
            CreateAudioOutput(audioSource.AudioInfo);
            return Task.CompletedTask;
        }

        /// <summary>
        /// The device the sound plays on, of the format of the sound: of a sound field, of the speakers there are - no more
        /// than 7.1's - or of headphones' two ears, as <see cref="Binaural"/> says. Where there is one, it is let go of first.
        /// </summary>
        private void CreateAudioOutput(AudioInfo audioInfo)
        {
            if (audioInfo != null)
            {
                int binaural = Volatile.Read(ref _binaural);
                var ambisonics = !audioInfo.IsAmbisonic ? null
                    : (binaural < 0 ? MediaDevices.AreHeadphones() : binaural > 0)
                    ? AmbisonicRenderer.Binaural(audioInfo.ChannelCount, audioInfo.SampleRate, audioInfo.BitsPerSample)
                    : new AmbisonicRenderer(audioInfo.ChannelCount, Math.Min(MediaDevices.GetSpeakerChannels(), 8), audioInfo.BitsPerSample);
                // Mono is played on the front left and right alike, as players do, not on the centre alone, which is all
                // its speaker mask says: of 5.1, headphones in the sound card's jack - of the front pair - would hear nothing.
                bool monoToStereo = ambisonics == null && audioInfo.ChannelCount == 1;
                uint channels = ambisonics?.Channels ?? (monoToStereo ? 2 : audioInfo.ChannelCount);
                ShowSoundField(ambisonics, true);

                lock (_waveSync)
                {
                    this._waveOut?.Dispose();
                    this._ambisonics = ambisonics;
                    this._monoToStereo = monoToStereo;
                    this._waveOut = MediaDevices.CreateAudioOutput(audioInfo.SampleRate, channels, audioInfo.BitsPerSample,
                        channelMask: ambisonics == null && !monoToStereo ? audioInfo.ChannelMask : 0);
                    this._waveOut.Initialize();
                    this._audioCushioning = false;
                    this._audioCushioned = false;
                    this._audioClockStart = -1;
                    this._audioBytesQueued = 0;
                    SetAudioClock(-1);
                    this._audioBytesPerSecond = (long)audioInfo.SampleRate * channels * audioInfo.BitsPerSample / 8;
                    // a buffer played is room for the next
                    this._waveOut.OnPlaybackCompleted += (s, e) => _audioWake.Set();
                    if (IsHalted)
                        this._waveOut.Pause();
               }
            }
        }

        /// <summary>Of the sound's thread, whether there is a sound field, and what it is heard on, for the overlay.</summary>
        private void ShowSoundField(AmbisonicRenderer ambisonics, bool hasAudio)
        {
            bool field = ambisonics != null, binaural = ambisonics?.IsBinaural == true;
            Dispatcher.BeginInvoke(() =>
            {
                HasAudio = hasAudio;
                HasSoundField = field;
                IsBinaural = binaural;
                CommandManager.InvalidateRequerySuggested();
            });
        }

        private Task UninitializeAudio(IAudioSource audioSource)
        {
            lock (_waveSync)
            {
                this._waveOut.Dispose();
                this._waveOut = null;
                this._ambisonics = null;
                this._audioClockStart = -1;
                SetAudioClock(-1);
                ShowSoundField(null, false);
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// How much sound is kept queued to play: what the decode thread, held up by a frame of video, or the machine, by
        /// another thread, may be late by without the sound stopping. It costs no delay - a seek resets the device, a
        /// pause pauses it - only memory.
        /// </summary>
        private static readonly long AudioQueueTime = TimeSpan.FromMilliseconds(300).Ticks;

        /// <summary>How long the last frame of sound queued plays for: what the queue's frames are counted in.</summary>
        private long _audioFrameTime;

        private bool IsAudioQueueShort()
        {
            int frames = _audioFrameTime > 0 ? (int)Math.Clamp(AudioQueueTime / _audioFrameTime, 2, 100) : 5;
            return _waveOut.QueuedFrames < frames;
        }

        /// <summary>
        /// Of live sound, what is queued before the device plays - at the start, and again once it has played all there
        /// was: a stream's sound comes a packet at a time, tens of milliseconds of it, and now and then late. Played as it
        /// comes, each packet late is heard as a gap; played from a cushion, it is not - and the sound, and the video that
        /// follows it, are as much later. Each time the device plays all there was the cushion is doubled, up to
        /// <see cref="MaxLiveAudioCushion"/>: a machine, or a network, that holds the sound up longer gets the delay it needs,
        /// and one that does not keeps the short one.
        /// </summary>
        private static readonly long LiveAudioCushion = TimeSpan.FromMilliseconds(120).Ticks;
        private static readonly long MaxLiveAudioCushion = TimeSpan.FromMilliseconds(480).Ticks;

        // Whether the device is held, live sound queued until there is the cushion's worth - and how much was queued then;
        // the cushion as it is now, and whether sound has played since the device was made or reset.
        private bool _audioCushioning;
        private long _audioCushionFrom;
        private long _audioCushion = LiveAudioCushion;
        private bool _audioCushioned;

        /// <summary>Of the sound's thread, live sound heard: the device held where it has nothing to play, until the cushion is queued.</summary>
        private void CushionLiveAudio()
        {
            lock (_waveSync)
            {
                if (_waveOut == null || _audioBytesPerSecond <= 0)
                    return;
                if (!_audioCushioning)
                {
                    if (_waveOut.QueuedFrames > 0)
                        return;
                    // played out, not started: the cushion was too short for how late the sound came
                    if (_audioCushioned)
                        _audioCushion = Math.Min(_audioCushion * 2, MaxLiveAudioCushion);
                    _audioCushioning = true;
                    _audioCushionFrom = _audioBytesQueued;
                    _waveOut.Pause();
                    SetAudioClock(-1);
                }
                else if ((_audioBytesQueued - _audioCushionFrom) * TimeSpan.TicksPerSecond >= _audioCushion * _audioBytesPerSecond)
                {
                    _audioCushioning = false;
                    _audioCushioned = true;
                    if (!IsHalted)
                        _waveOut.Resume();
                }
            }
        }

        // Live sound that waited together - a stream's packets come several at once - is handed to the device as one buffer.
        // The system takes the calls of all a process's devices one at a time: of a wall of players each handing over 50
        // frames a second, a call waits for the others' longer than a frame lasts, and the sound breaks up.
        private byte[] _audioBatch;
        private int _audioBatchLength;

        /// <summary>Under _waveSync, of the sound's thread: live sound kept to queue with what else is ready, a tenth of a second at the most.</summary>
        private void BatchAudio(byte[] played, int length)
        {
            if (_audioBatchLength > 0 && _audioBatchLength + length > _audioBytesPerSecond / 10)
            {
                _waveOut.Enqueue(_audioBatch, (uint)_audioBatchLength);
                _audioBatchLength = 0;
            }
            if (_audioBatch == null || _audioBatch.Length < _audioBatchLength + length)
                Array.Resize(ref _audioBatch, Math.Max(_audioBatchLength + length, (int)(_audioBytesPerSecond / 10)));
            Buffer.BlockCopy(played, 0, _audioBatch, _audioBatchLength, length);
            _audioBatchLength += length;
        }

        /// <summary>Of the sound's thread, once no more is ready: what <see cref="BatchAudio"/> kept, queued.</summary>
        private void FlushAudioBatch()
        {
            if (_audioBatchLength == 0)
                return;
            lock (_waveSync)
            {
                _waveOut?.Enqueue(_audioBatch, (uint)_audioBatchLength);
                _audioBatchLength = 0;
            }
        }

        /// <param name="drop">Whether to let the sound go rather than play it: live, and paused.</param>
        /// <param name="queued">Whether a frame of sound was had, to play or to let go of: none is ready where it was not.</param>
        private bool DecodeAudio(IAudioSource audioSource, bool drop, out bool queued)
        {
            queued = false;
            var sample = audioSource.GetAudioSample(out long timestamp);
            if (sample != null)
            {
                if (sample.Length > 0)
                {
                    queued = true;
                    var audioInfo = audioSource.AudioInfo;
                    long bytesPerSecond = audioInfo == null ? 0 : (long)audioInfo.SampleRate * audioInfo.ChannelCount * audioInfo.BitsPerSample / 8;
                    if (bytesPerSecond > 0)
                        _audioFrameTime = sample.Length * TimeSpan.TicksPerSecond / bytesPerSecond;

                    if (!drop)
                    {
                        if (_isMute)
                        {
                            Array.Fill<byte>(sample, 0);
                        }
                        else
                        {
                            ScaleVolume(sample, (int)(audioInfo?.BitsPerSample ?? 16));
                        }

                        byte[] played = sample;
                        int playedLength = sample.Length;
                        var ambisonics = _ambisonics;
                        if (ambisonics != null)
                        {
                            // the sound field as the listener looks now: the device copies it, so the one buffer does
                            int length = ambisonics.OutputLength(sample.Length);
                            if (_speakerBuffer == null || _speakerBuffer.Length < length)
                                _speakerBuffer = new byte[length];
                            ambisonics.Turn(Volatile.Read(ref _listenerYaw), Volatile.Read(ref _listenerPitch));
                            playedLength = ambisonics.Render(sample, _speakerBuffer);
                            played = _speakerBuffer;
                        }
                        else if (_monoToStereo)
                        {
                            // each sample twice: the left's and the right's
                            int bytes = (int)(audioInfo?.BitsPerSample ?? 16) / 8;
                            int length = sample.Length * 2;
                            if (_speakerBuffer == null || _speakerBuffer.Length < length)
                                _speakerBuffer = new byte[length];
                            for (int i = 0, j = 0; i + bytes <= sample.Length; i += bytes, j += 2 * bytes)
                            {
                                Buffer.BlockCopy(sample, i, _speakerBuffer, j, bytes);
                                Buffer.BlockCopy(sample, i, _speakerBuffer, j + bytes, bytes);
                            }
                            playedLength = length;
                            played = _speakerBuffer;
                        }

                        lock (_waveSync)
                        {
                            if (_waveOut != null)
                            {
                                // the first frame of a time since the device was reset, after what was queued before it
                                // and of a live source, a frame whose time is not where the bytes queued have got to: sound
                                // was let go of, or lost, and the clock goes on from this frame's time
                                if (timestamp >= 0 && _audioBytesPerSecond > 0)
                                {
                                    long start = timestamp - _audioBytesQueued * TimeSpan.TicksPerSecond / _audioBytesPerSecond;
                                    if (_audioClockStart < 0 || (SeekableSource == null && Math.Abs(start - _audioClockStart) > AudioClockGap))
                                        _audioClockStart = start;
                                }
                                if (SeekableSource == null)
                                    BatchAudio(played, playedLength);
                                else
                                    _waveOut.Enqueue(played, (uint)playedLength);
                                _audioBytesQueued += playedLength;
                            }
                        }
                        Interlocked.Increment(ref _audioFrames);
                    }
                    ((IAudioSource)_source).ReturnAudioSample(sample);
                }

                return true;
            }

            return false;
        }

        /// <summary>The decoded sound, integer PCM of 16 or 32 bits, made as loud as <see cref="Volume"/> says, in place.</summary>
        private void ScaleVolume(byte[] sample, int bitsPerSample)
        {
            float gain = Volatile.Read(ref _gain);
            if (gain >= 1)
                return;

            if (bitsPerSample == 32)
            {
                foreach (ref int value in MemoryMarshal.Cast<byte, int>(sample.AsSpan()))
                    value = (int)(value * gain);
            }
            else if (bitsPerSample == 16)
            {
                foreach (ref short value in MemoryMarshal.Cast<byte, short>(sample.AsSpan()))
                    value = (short)(value * gain);
            }
        }

        private void StartPlaying()
        {
            // cleanup all samples from previous playback session
            while (_videoOut.TryDequeue(out var sample))
                _source.ReturnVideoFrame(sample.Frame);

            _videoFrames = 0;
            _audioFrames = 0;
            _clockFrameTime = -1; // set again by the first frame shown
            Interlocked.Exchange(ref _lastShownTime, -1);
            _shownRequest = -1;
            _anchoredRequest = -1;
            _seekTime = -1;
            Interlocked.Exchange(ref _endedRequest, -1);
            Interlocked.Exchange(ref _request, _source is ISeekableVideoSource seekable ? seekable.Request : 0);
            _rate = 1;
            PlaybackRate = 1;

            // The sound waits for the first frame shown, as after a seek: what comes before it - the decoder made, the
            // first frames decoded - holds the decode thread up longer than the sound queued plays.
            _audioHold = true;
            if (!IsHalted)
                _stopwatch.Restart();
            else
                _stopwatch.Reset();
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposedValue)
            {
                if (disposing)
                {
                    // back where it was before it goes: the window over the screen closed with it
                    if (IsFullScreen && Dispatcher.CheckAccess())
                        IsFullScreen = false;

                    // The window's Closing handler and the list of controls drawn at each frame would keep the control,
                    // its source and its decoders alive for as long as the window is open. Both belong to the UI thread.
                    if (Dispatcher.CheckAccess())
                        Detach();
                    else
                        Dispatcher.BeginInvoke(new Action(Detach));
                }

                StopThreads();

                // under the lock the sound's thread makes the output under: not let go of as it is being made
                lock (_waveSync)
                {
                    if (_waveOut != null)
                    {
                        _waveOut.Dispose();
                        _waveOut = null;
                    }
                }

                _disposedValue = true;
            }
        }

        ~MediaControlBase()
        {
            Dispose(disposing: false);
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }
}
