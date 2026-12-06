using System;
using System.Globalization;
using System.Runtime.Versioning;
using SharpMediaFoundationInterop.Codecs;
using SharpMediaFoundationInterop.Input;
using SharpMediaFoundationInterop.Output;
using SharpMediaFoundationInterop.Utils;

namespace SharpMediaFoundationInterop
{
    /// <summary>A device of <see cref="MediaDevices"/>: a speaker, a microphone, a camera or a screen.</summary>
    public sealed class MediaDevice
    {
        /// <summary>What the system knows the device by, which <see cref="MediaDevices"/> opens it by; not for showing.</summary>
        public string Id { get; }

        /// <summary>The device's name, for showing.</summary>
        public string Name { get; }

        public MediaDevice(string id, string name)
        {
            Id = id;
            Name = name;
        }

        public override string ToString() => Name;
    }

    /// <summary>
    /// The sound and picture devices of the system it runs on: what plays and records sound, behind <see cref="IAudioOutput"/>
    /// and <see cref="IAudioInput"/>, and what captures a camera or the screen, behind <see cref="IMediaVideoSource"/>. On
    /// Windows 10 1809 or later, waveOut's, waveIn's, Media Foundation's and DXGI's; on macOS 11 or later AudioQueue's,
    /// AVFoundation's and - of macOS 12.3 - ScreenCaptureKit's; on iOS 14 or later AudioQueue's of the app's audio session,
    /// AVFoundation's and - of iOS 16 - ReplayKit's, of the app's own screen; on Android 8 or later AAudio's, of the default
    /// devices, and Camera2's, through the NDK, and no screen; on Linux GStreamer's, the screen of the desktop portal's,
    /// under Wayland. Elsewhere there are none: the lists are empty, and creating one throws
    /// <see cref="PlatformNotSupportedException"/>. Each is to be initialized; a device left null is the system's default.
    /// On macOS the user is asked, the first time, whether the app may use the microphone, the camera or the screen; on
    /// Linux, each time a screen is captured, which screen to share.
    /// </summary>
    public static class MediaDevices
    {
        [SupportedOSPlatformGuard("windows10.0.17763.0")]
        private static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763);

#if NETCOREAPP // of .NET Framework and .NET Standard, Windows' alone
        [SupportedOSPlatformGuard("macos11.0")]
        private static bool IsMacOS => OperatingSystem.IsMacOSVersionAtLeast(11);

        [SupportedOSPlatformGuard("macos12.3")]
        private static bool IsMacOSScreenCapture => OperatingSystem.IsMacOSVersionAtLeast(12, 3);

        [SupportedOSPlatformGuard("linux")]
        private static bool IsLinux => OperatingSystem.IsLinux();

        [SupportedOSPlatformGuard("ios14.0")]
        private static bool IsIOS => OperatingSystem.IsIOSVersionAtLeast(14);

        /// <summary>Android 8 or later: of AAudio and Camera2, through the NDK. Asked before Linux, which an Android process counts as.</summary>
        [SupportedOSPlatformGuard("android26.0")]
        private static bool IsAndroid => OperatingSystem.IsAndroidVersionAtLeast(26);

        /// <summary>Android's sound devices: its default ones alone, as Android lists its devices to Java alone.</summary>
        private const string DefaultId = "default";

        [SupportedOSPlatformGuard("ios16.0")]
        private static bool IsIOSScreenCapture => OperatingSystem.IsIOSVersionAtLeast(16);

        /// <summary>The one screen of iOS's: the app's own, which is all ReplayKit lets an app record.</summary>
        private const string AppScreenId = "app";

        /// <summary>
        /// The one screen of Linux's: under Wayland a client cannot list the screens, so the user picks one in the desktop
        /// portal's dialog as the capture starts.
        /// </summary>
        private const string PortalScreenId = "portal";
#endif

        /// <summary>What can play sound.</summary>
        public static MediaDevice[] GetAudioOutputs()
        {
#if NETCOREAPP
            if (IsMacOS)
                return ToDevices(CoreAudio.Enumerate(CoreAudio.kAudioObjectPropertyScopeOutput));
            if (IsIOS)
                return ToDevices(AudioSession.Outputs());
            if (IsAndroid)
                return AAudio.IsAvailable ? [new MediaDevice(DefaultId, "Default output")] : Array.Empty<MediaDevice>();
            if (IsLinux)
                return ToDevices(GstDevices.List("Audio/Sink"));
#endif
            if (!IsSupported)
                return Array.Empty<MediaDevice>();
            var devices = WaveOut.Enumerate();
            var result = new MediaDevice[devices.Length];
            for (int i = 0; i < devices.Length; i++)
                result[i] = new MediaDevice(devices[i].DeviceID.ToString(), devices[i].Name);
            return result;
        }

        /// <summary>What can record sound.</summary>
        public static MediaDevice[] GetAudioInputs()
        {
#if NETCOREAPP
            if (IsMacOS)
                return ToDevices(CoreAudio.Enumerate(CoreAudio.kAudioObjectPropertyScopeInput));
            if (IsIOS)
                return ToDevices(AudioSession.Inputs());
            if (IsAndroid)
                return AAudio.IsAvailable ? [new MediaDevice(DefaultId, "Default input")] : Array.Empty<MediaDevice>();
            if (IsLinux)
                return ToDevices(GstDevices.List("Audio/Source"));
#endif
            if (!IsSupported)
                return Array.Empty<MediaDevice>();
            var devices = WaveIn.Enumerate();
            var result = new MediaDevice[devices.Length];
            for (int i = 0; i < devices.Length; i++)
                result[i] = new MediaDevice(devices[i].DeviceID.ToString(), devices[i].Name);
            return result;
        }

        /// <summary>The cameras.</summary>
        public static MediaDevice[] GetCameras()
        {
#if NETCOREAPP
            if (IsMacOS || IsIOS)
            {
                var cameras = AVFoundationCapture.Enumerate();
                return Array.ConvertAll(cameras, c => new MediaDevice(c.UniqueID, c.Name));
            }
            if (IsAndroid)
                return ToDevices(CameraNdk.List());
            if (IsLinux)
                return ToDevices(GstDevices.List("Video/Source"));
#endif
            if (!IsSupported)
                return Array.Empty<MediaDevice>();
            var devices = DeviceCapture.Enumerate();
            var result = new MediaDevice[devices.Length];
            for (int i = 0; i < devices.Length; i++)
                result[i] = new MediaDevice(devices[i].ID, devices[i].Name);
            return result;
        }

        /// <summary>The screens, the primary first.</summary>
        public static MediaDevice[] GetScreens()
        {
#if NETCOREAPP
            if (IsMacOSScreenCapture)
            {
                var screens = ScreenCaptureKitCapture.Enumerate();
                return Array.ConvertAll(screens, s => new MediaDevice(s.DisplayID.ToString(CultureInfo.InvariantCulture), s.Name));
            }
            if (IsIOSScreenCapture)
                return [new MediaDevice(AppScreenId, "This app's screen")];
            if (IsAndroid)
                return Array.Empty<MediaDevice>();
            if (IsLinux)
                return Gst.IsAvailable ? [new MediaDevice(PortalScreenId, "Screen chosen in the desktop portal")] : Array.Empty<MediaDevice>();
#endif
            if (!IsSupported)
                return Array.Empty<MediaDevice>();
            var devices = ScreenCapture.Enumerate();
            var result = new MediaDevice[devices.Length];
            for (int i = 0; i < devices.Length; i++)
                result[i] = new MediaDevice($"{devices[i].AdapterID}:{devices[i].OutputID}", devices[i].DeviceName);
            return result;
        }

        /// <summary>
        /// The channels of the system's default sound output's speakers, as <see cref="SpeakerLayout.ChannelMask"/> orders
        /// them: on Windows of its mix format, as its speaker configuration says; elsewhere 2.
        /// </summary>
        public static uint GetSpeakerChannels() => IsSupported ? WaveOut.DefaultChannels() : 2;

        /// <summary>
        /// Whether the system's default sound output is headphones: on Windows of its form factor, headphones or a headset;
        /// elsewhere not known, false.
        /// </summary>
        public static bool AreHeadphones() => IsSupported && WaveOut.DefaultIsHeadphones();

        /// <summary>
        /// Plays PCM of the format given, on the device given: the system's default where it is null. Its channels are for the
        /// speakers of <paramref name="channelMask"/>, as WAVEFORMATEXTENSIBLE's dwChannelMask has them - on Windows; of 0,
        /// those <see cref="SpeakerLayout.ChannelMask"/> says of their count.
        /// </summary>
        public static IAudioOutput CreateAudioOutput(uint sampleRate, uint channels, uint bitsPerSample, MediaDevice device = null, uint channelMask = 0)
        {
            if (IsSupported)
            {
                // of the default output, WASAPI's: waveOut's calls, of many outputs, wait for one another
                if (device == null && WasapiOutput.TryCreate(sampleRate, channels, bitsPerSample, channelMask) is { } wasapi)
                    return wasapi;
                return new WaveOut(device == null ? WaveOut.WAVE_MAPPER : uint.Parse(device.Id), sampleRate, channels, bitsPerSample, channelMask);
            }
#if NETCOREAPP
            if (IsMacOS || IsIOS)
                return new AudioQueueOutput(device?.Id, sampleRate, channels, bitsPerSample);
            if (IsAndroid)
                return new AAudioOutput(sampleRate, channels, bitsPerSample);
            if (IsLinux)
                return new GStreamerAudioOutput(device?.Id, sampleRate, channels, bitsPerSample);
#endif

            throw new PlatformNotSupportedException(NoDevice("sound output"));
        }

        /// <summary>Records PCM of the format given, from the device given: the system's default where it is null.</summary>
        public static IAudioInput CreateAudioInput(uint sampleRate, uint channels, uint bitsPerSample, MediaDevice device = null)
        {
            if (IsSupported)
                return new WaveIn(device == null ? WaveIn.WAVE_MAPPER : uint.Parse(device.Id), sampleRate, channels, bitsPerSample);
#if NETCOREAPP
            if (IsMacOS || IsIOS)
                return new AudioQueueInput(device?.Id, sampleRate, channels, bitsPerSample);
            if (IsAndroid)
                return new AAudioInput(sampleRate, channels, bitsPerSample);
            if (IsLinux)
                return new GStreamerAudioInput(device?.Id, sampleRate, channels, bitsPerSample);
#endif

            throw new PlatformNotSupportedException(NoDevice("sound input"));
        }

        /// <summary>
        /// Captures the camera given - the first where it is null - in the format it gives best, which
        /// <see cref="IMediaOutput.OutputFormat"/> tells once it is initialized; each frame with the time it was taken.
        /// </summary>
        public static IMediaVideoSource CreateCameraCapture(MediaDevice device = null)
        {
            return CreateCameraCapture(device, 0, 0);
        }

        /// <summary>
        /// Captures the camera given in the largest of its sizes no larger than <paramref name="maxWidth"/> by
        /// <paramref name="maxHeight"/> - of none, its smallest; of 0, its largest - on Windows; elsewhere in the format it gives
        /// best. It is an <see cref="ICameraControl"/> too.
        /// </summary>
        public static IMediaVideoSource CreateCameraCapture(MediaDevice device, uint maxWidth, uint maxHeight)
        {
            if (IsSupported)
                return new DeviceCapture(device?.Id, maxWidth, maxHeight);
#if NETCOREAPP
            if (IsMacOS || IsIOS)
                return new AVFoundationCapture(device?.Id);
            if (IsAndroid)
                return new AndroidCameraCapture(device?.Id);
            if (IsLinux)
                return new GStreamerCameraCapture(device?.Id);
#endif

            throw new PlatformNotSupportedException(NoDevice("camera capture"));
        }

        /// <summary>
        /// Captures the screen given - the primary where it is null - as 32 bit BGRA: bottom-up, the first row the bottom
        /// one, as a video transform takes RGB; or top-down, as a bitmap is. A frame is handed out only where the screen
        /// changed.
        /// </summary>
        public static IMediaVideoSource CreateScreenCapture(MediaDevice device = null, bool topDown = false)
        {
            if (IsSupported)
            {
                uint adapter = 0, output = 0;
                if (device != null)
                {
                    var ids = device.Id.Split(':');
                    adapter = uint.Parse(ids[0]);
                    output = uint.Parse(ids[1]);
                }
                return new ScreenCapture(adapter, output) { BottomUp = !topDown };
            }
#if NETCOREAPP
            if (IsMacOSScreenCapture)
                return new ScreenCaptureKitCapture(device == null ? 0 : uint.Parse(device.Id, CultureInfo.InvariantCulture)) { BottomUp = !topDown };
            if (IsIOSScreenCapture)
                return new ReplayKitScreenCapture { BottomUp = !topDown };
            if (IsAndroid)
                throw new PlatformNotSupportedException("No screen capture on Android: it is of Java's MediaProjection alone, whose consent only the app's activity can ask for");
            if (IsLinux)
                return new PortalScreenCapture { BottomUp = !topDown };
#endif

            throw new PlatformNotSupportedException(NoDevice("screen capture"));
        }

#if NETCOREAPP
        [SupportedOSPlatform("macos11.0")]
        private static MediaDevice[] ToDevices(CoreAudioDevice[] devices) => Array.ConvertAll(devices, d => new MediaDevice(d.Uid, d.Name));
#endif

        private static MediaDevice[] ToDevices((string Id, string Name)[] devices) => Array.ConvertAll(devices, d => new MediaDevice(d.Id, d.Name));

        private static string NoDevice(string what) =>
            $"No {what} on this system: there are devices on Windows 10 1809 or later, on macOS 11 or later - of screen capture, 12.3 - on iOS 14 or later - of screen capture, 16 - on Android 8 or later, and on Linux of GStreamer";
    }
}
