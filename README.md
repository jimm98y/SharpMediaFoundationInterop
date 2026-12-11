# Sharp Media Foundation Interop
Simple media interop written in C# for Windows, macOS, iOS, Android and Linux: video and audio codecs, cameras, screen capture, and sound input and output. No native dependencies, only managed code.

[![NuGet version](https://img.shields.io/nuget/v/SharpMediaFoundationInterop.svg?style=flat-square)](https://www.nuget.org/packages/SharpMediaFoundationInterop)

## Platforms and codecs
The library is a single `net10.0`/`net11.0` DLL with no native dependencies. It also builds for `net472` and `netstandard2.0`, but those are Windows-only: the other platforms' interop needs .NET 10. The WPF library targets `net472` too. `MediaCodecs` and `MediaDevices` pick whatever the current system has. On an unsupported system, `CanDecode`/`CanEncode` return false, the device lists are empty, and creating a codec or device throws `PlatformNotSupportedException`.

D = decode, E = encode, — = not available.

| | Windows | macOS | iOS ⁴ | Android ⁵ | Linux ⁶ |
|---|---|---|---|---|---|
| Minimum version | 10 1809 | 11 | 14 | 8 | any with GStreamer |
| Backend | Media Foundation, WASAPI, waveOut/waveIn, DXGI | VideoToolbox, AudioToolbox, AudioQueue, AVFoundation, ScreenCaptureKit | VideoToolbox, AudioToolbox, AudioQueue, AVFoundation, ReplayKit | MediaCodec, AAudio, Camera2 (NDK) | GStreamer, PipeWire portal |
| **Video** | | | | | | 
| H264 | D E | D E | D E | D E | D E |
| H265 | D E ¹ | D E | D E | D E | D E |
| AV1 | D E ¹ | D ² | D ² | D E | D E |
| VP9 | D E ¹ | D ² | D ² (26.2) | D E | D E |
| VP8 | D E ¹ | — | — | D E | D E |
| MPEG-1/2 | D ¹ | D | — | D ² | D |
| H263 | D | D | D ² | D ² | D |
| MPEG-4 Part 2 | D | D | D | D ² | D |
| Motion JPEG | D | — | — | — | — |
| ProRes | — | D E | D E ² | — | D E |
| **Audio** | | | | | |
| AAC | D E | D E | D E | D E | D E |
| MP3 | D E | D | D | D | D E |
| MP2 | D | — | — | — | — |
| FLAC | D E | D E | D E | D E | D E |
| ALAC | D E | D E | D E | D ² | D E |
| Opus | D | D E | D E | D E | D E |
| PCM | D | D | D | D | D |
| G.711 | D E ³ | D E ³ | D E ³ | D E ³ | D E ³ |
| **Devices** | | | | | |
| Screen capture | ✓ | ✓ (12.3) | own app only (16) | — | ✓ (Wayland portal) |
| Camera, audio in/out | ✓ | ✓ | ✓ | ✓ | ✓ |
| Camera control | ✓ | ✓ | ✓ | ✓ | ✓ (V4L2) |

¹ Requires the matching Microsoft Store extension (HEVC is paid). VP8 comes with the VP9 Video Extensions.
² Not on every device; `MediaCodecs.CanDecode`/`CanEncode` report it.
³ Decoded with `AudioCodec.Pcm`; encoded one sample at a time with `PcmDecoder.CompressALaw`/`CompressMuLaw`.
⁴ Checked on an iPhone 15 Pro Max with iOS 27.2.1, which decodes every codec marked D here and encodes H.264, H.265 and ProRes. The iOS Simulator (checked on iOS 18.3, 26.1 and 26.5) has only the software codecs: it decodes H.264, H.265 and MPEG-4 Part 2 and encodes H.264 and H.265. It has no VP9, AV1, ProRes or H.263 decoder and no ProRes encoder, so test those on a device. Audio is the same on both.
⁵ Checked in the Android Emulator on Android 15 and 17 (arm64), which has every codec marked here except the MPEG-1/2 and ALAC decoders.
⁶ Checked on Ubuntu 26.04 (arm64) with GStreamer 1.28 and its libav, good, bad and extra plugins, without the ugly ones: every codec marked here decodes and encodes.

## Video decoding
Create and initialize the decoder; every codec has the same API. The size is the coded one, as the stream's parameter sets give it:
```cs
var options = new VideoDecoderOptions
{
   Width = width,
   Height = height,
   FpsNom = timescale,               // a hint; 0 over 0 where the stream does not say
   FpsDenom = defaultSampleDuration,
};
using (var videoDecoder = MediaCodecs.CreateVideoDecoder(VideoCodec.AV1, options))
{
   videoDecoder.Initialize();
   ...
}
```
Frames come out as NV12, padded to the size the decoder works in: `videoDecoder.Width` by `videoDecoder.Height`, or `MediaCodecs.DecoderAlignment(codec)` before there is a decoder. Create a buffer to hold the decoded frame:
```cs
var nv12Buffer = new byte[videoDecoder.OutputSize];
```
Pass the frame to the decoder and get the output. A decoder hands frames out in display order, each with the timestamp of the input it came from. On macOS, where VideoToolbox hands them out in decode order, they are put in order by those timestamps, so give each frame its own:
```cs
IEnumerable<byte[]> units = ...; // get a list of NALU/OBU, or VP8/VP9 frames, from your video source
foreach (var unit in units)
{
   if (videoDecoder.ProcessInput(unit, timestamp))
   {
      while (videoDecoder.ProcessOutput(ref nv12Buffer, out _, out long frameTime))
      {
         // nv12Buffer holds the decoded nv12 frame
         ...
      }
   }
}
```
At the end of the stream, drain the frames the decoder still holds, and read them out before taking input again - audio decoders and encoders alike:
```cs
videoDecoder.BeginDrain();
while (videoDecoder.ProcessOutput(ref nv12Buffer, out _, out long frameTime))
{
   ...
}
videoDecoder.EndDrain();
```
## Color conversion
`MediaCodecs.CreateColorConverter` converts between NV12, YUY2, UYVY, RGB24, RGB32 and ARGB32. It uses the system's converter where there is one. Otherwise it uses `ManagedColorConverter`, which converts YUV to RGB and RGB to NV12.

RGB rows are bottom-up by default, as in Media Foundation; set `TopDown` for a bitmap's order. Convert a decoded frame to RGB for display:
```cs
var options = new ColorConverterOptions
{
   Width = width,
   Height = height,
   Matrix = ColorMatrix.Default, // BT.709 from 720 lines, else BT.601; or Bt601, Bt709, Bt2020
   FullRange = false,
   TopDown = true,
};
using (var converter = MediaCodecs.CreateColorConverter(MediaFormats.NV12, MediaFormats.RGB32, options))
{
   converter.Initialize();

   var rgbBuffer = new byte[converter.OutputSize];
   if (converter.ProcessInput(nv12Buffer, frameTime) && converter.ProcessOutput(ref rgbBuffer, out _))
   {
      // rgbBuffer holds the frame as B, G, R and alpha
      ...
   }
}
```
## Video encoding
Create and initialize the encoder; every codec has the same API:
```cs
var options = new VideoEncoderOptions
{
   Width = width,
   Height = height,
   FpsNom = timescale,
   FpsDenom = defaultSampleDuration,
   Bitrate = 8000000,
   RateControl = RateControlMode.ConstantQp, // or Default, ConstantBitrate, VariableBitrate, Quality
   Qp = 24,
   KeyFrameInterval = 60,                    // 0 leaves it to the encoder
};
using (var videoEncoder = MediaCodecs.CreateVideoEncoder(VideoCodec.H265, options))
{
   videoEncoder.Initialize();

   // support for each setting varies by codec and vendor: a setting the encoder did not take is reported, not thrown
   foreach (var setting in videoEncoder.UnappliedSettings)
      Console.WriteLine(setting);
   ...
}
```
The encoder takes NV12. Convert RGB to it with a color converter, as in [Color conversion](#color-conversion), from `MediaFormats.RGB32` to `MediaFormats.NV12`.

H.264 and H.265 come out one access unit at a time in Annex B, with start codes; a key frame has the parameter sets in front of it. VP8 and VP9 come out one frame at a time, and AV1 one temporal unit at a time.

For calls and other live streams, Windows' encoders take two more settings. `LowLatency` makes the encoder hand out each picture as soon as it is encoded, with no B pictures and no look-ahead. `TemporalLayers` turns on temporal scalable video coding: 2 for L1T2, 3 for L1T3, 0 or 1 for none. The stream marks each frame's layer (H.264 uses prefix NAL units), so a receiver can drop the upper layers to get a lower frame rate. Not every encoder supports temporal layers; if it doesn't, the setting is listed in `UnappliedSettings`. Other platforms ignore both settings:
```cs
var options = new VideoEncoderOptions
{
   Width = width,
   Height = height,
   FpsNom = 30,
   FpsDenom = 1,
   Bitrate = 2000000,
   RateControl = RateControlMode.ConstantBitrate,
   LowLatency = true,
   TemporalLayers = 3, // L1T3
};
```


Create a buffer to hold the encoded NALU/OBU:
```cs
var au = new byte[videoEncoder.OutputSize];
```
Read encoded NALU/OBU:
```cs
if (videoEncoder.ProcessInput(nv12Buffer, timestamp))
{
   while (videoEncoder.ProcessOutput(ref au, out var length))
   {
      // au buffer holds the encoded access unit
      var parsedAU = AnnexBUtils.ParseNalu(au, length);
      foreach (var unit in parsedAU)
      {
         // here you can access the individual NALU/OBU
      }
   }
}
```
## Audio decoding
Create and initialize the decoder. 
```cs
var options = new AudioDecoderOptions
{
   Channels = channelCount,
   SampleRate = samplingRate,
   Config = aacTrack.AudioSpecificConfig.ToBytes(), // AAC
   SkipSamples = opusTrack.PreSkip,                 // Opus
};
using (var audioDecoder = MediaCodecs.CreateAudioDecoder(AudioCodec.AAC, options))
{
   audioDecoder.Initialize();
   ...
}
```
AAC and MP3 decode to 16 bit PCM, Opus to 32 bit float, FLAC and ALAC to PCM at the stream's own bit depth. Create a buffer to hold the decoded frame:
```cs
var pcmBuffer = new byte[audioDecoder.OutputSize];
```
Pass the frame to the decoder and get the output:
```cs
IEnumerable<byte[]> audioFrames = ...; // get a list of frames from your audio source
foreach (var audioFrame in audioFrames)
{
   if (audioDecoder.ProcessInput(audioFrame, 0))
   {
      while (audioDecoder.ProcessOutput(ref pcmBuffer, out var length))
      {
         // pcmBuffer holds the decoded audio
         ...
      }
   }
}
```
## Audio encoding
Create and initialize the encoder. 
```cs
var options = new AudioEncoderOptions { Channels = channelCount, SampleRate = samplingRate };
using (var audioEncoder = MediaCodecs.CreateAudioEncoder(AudioCodec.AAC, options))
{
   audioEncoder.Initialize();

   // the AudioSpecificConfig, for the MP4 file's esds box
   byte[] audioSpecificConfig = audioEncoder.Config;
   ...
}
```
Create a buffer to hold the encoded frame:
```cs
var aacBuffer = new byte[audioEncoder.OutputSize];
```
Pass the frame to the encoder and get the output:
```cs
IEnumerable<byte[]> pcmFrames = ...; // get a list of frames from your audio source
foreach (var pcmFrame in pcmFrames)
{
   if (audioEncoder.ProcessInput(pcmFrame, 0))
   {
      while (audioEncoder.ProcessOutput(ref aacBuffer, out var length))
      {
         // aacBuffer holds the encoded AAC audio
         ...
      }
   }
}
```
## Devices
`MediaDevices` lists the system's devices with `GetScreens()`, `GetCameras()`, `GetAudioOutputs()` and `GetAudioInputs()`, each a `MediaDevice` with an `Id` and a `Name`, and creates them. Leave the device null for the system's default.

### Screen capture
Captures a screen as 32 bit BGRA (on Windows, with the [DuplicateOutput1](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_5/nf-dxgi1_5-idxgioutput5-duplicateoutput1) API; on macOS, with [ScreenCaptureKit](https://developer.apple.com/documentation/screencapturekit), at the display's size in pixels). Rows are bottom-up by default, as Media Foundation's RGB formats are, or top-down, as a bitmap is:
```cs
var screens = MediaDevices.GetScreens(); // the primary first
using (var screenCapture = MediaDevices.CreateScreenCapture(screens.First(), topDown: false))
{
   screenCapture.Initialize();
   ...
}
```
Create a buffer to hold the sample:
```cs
var buffer = new byte[screenCapture.OutputSize];
```
Read the sample. A frame is returned only when the screen has changed:
```cs
if (screenCapture.ReadSample(buffer, out var timestamp))
{
   // captured screen is in the buffer
}
```
### Camera capture
Captures a camera (on Windows, any Media Foundation video capture device such as a webcam; on macOS, with AVFoundation, as NV12) in the best format it offers, which `OutputFormat` reports:
```cs
var cameras = MediaDevices.GetCameras();
using (var camera = MediaDevices.CreateCameraCapture(cameras.First()))
{
   camera.Initialize();
   ...
}
```
Create a buffer to hold the sample:
```cs
var buffer = new byte[camera.OutputSize];
```
Read the sample:
```cs
if (camera.ReadSample(buffer, out var timestamp))
{
   // captured image is in the buffer
}
```
On Windows, you can ask for a smaller size. The camera then uses its largest size that fits within the limits, or its smallest size if none fits; 0 by 0 means its largest. Other platforms ignore the limits and use the best format:
```cs
var camera = MediaDevices.CreateCameraCapture(cameras.First(), maxWidth: 1280, maxHeight: 720);
```
If another app is already using the camera on Windows, `Initialize` opens it in shared mode through Windows' Frame Server instead of failing. The frames then come in the format the other app chose, and the camera can't be controlled.

#### Camera control
A camera capture is also an `ICameraControl` that sets the camera's pan, tilt, roll, zoom, exposure, focus and iris (`CameraProperty`), as far as the camera supports them:

| | Windows | macOS | iOS | Android | Linux |
|---|---|---|---|---|---|
| API | DirectShow's IAMCameraControl | AVFoundation; USB Video Class over IOKit for USB cameras | AVFoundation | Camera2 | V4L2 |
| Properties | all | zoom, exposure, focus; all on USB cameras | zoom, exposure, focus | zoom, exposure, focus | all but roll |

The values are in each platform's own units (see the comments on `CameraProperty`), so read the range first and work within it - a slider over the range works the same on every platform. `TryGetRange`, `TryGet` and `TrySet` return false for a property the camera doesn't have. Pass `auto: true` to let the camera set the property itself:
```cs
camera.Initialize();
if (camera is ICameraControl control && control.TryGetRange(CameraProperty.Zoom, out int min, out int max, out int step, out int defaultValue))
{
   control.TrySet(CameraProperty.Zoom, max);                 // zoom in all the way
   control.TrySet(CameraProperty.Focus, 0, auto: true);      // leave the focus to the camera
}
```
### Audio input
Records PCM (on Windows, with the [waveIn](https://learn.microsoft.com/en-us/windows/win32/api/mmeapi/nf-mmeapi-waveinopen) API; on macOS, with [AudioQueue](https://developer.apple.com/documentation/audiotoolbox/audio-queue-services)):
```cs
using (var audioInput = MediaDevices.CreateAudioInput(sampleRate, channelCount, bitsPerSample))
{
    ...
}
```
Subscribe the `FrameReceived` callback. On Windows, the sound arrives in 20 ms buffers as it is recorded. The input reuses `e` and `e.Data` for the next buffer, so they are valid only during the callback; copy the data if you keep it:
```cs
audioInput.FrameReceived += (sender, e) => 
{
    byte[] pcmData = (byte[])e.Data.Clone();
    ...
};
```
Recording starts right after you call `Initialize`, and stops with `Reset` or `Dispose`:
```cs
audioInput.Initialize();
```
### Audio output
Plays PCM (on Windows, with [WASAPI](https://learn.microsoft.com/en-us/windows/win32/coreaudio/wasapi) in shared mode on the default output, and with the [waveOut](https://learn.microsoft.com/en-us/windows/win32/api/mmeapi/nf-mmeapi-waveoutopen) API on any other device or where WASAPI fails; on macOS, with AudioQueue). WASAPI lets many outputs in one app play at once: with waveOut, each call waits for the calls of every other output, and with many streams the sound breaks up. A WASAPI output follows Windows when the default output device changes:
```cs
using (var audioOutput = MediaDevices.CreateAudioOutput(sampleRate, channelCount, bitsPerSample))
{
    audioOutput.Initialize();
    ...
}
```
To play audio, enqueue it. `QueuedFrames` is the number of buffers still to play, `GetPosition()` the bytes played so far, and `Pause`, `Resume` and `Reset` control playback:
```cs
byte[] pcmSample = ...
audioOutput.Enqueue(pcmSample, (uint)pcmSample.Length);
```
More than two channels are played on the speakers they are for, in WAVE's order (`SpeakerLayout.ChannelMask`); Windows mixes them down to fewer speakers. `MediaDevices.GetSpeakerChannels()` is how many speakers the default output has, as Windows' speaker configuration says.

## Video control
`MediaControl` (drawn into a bitmap) and `GpuMediaControl` (drawn with Direct3D) play a video source, with a bar of controls over the bottom of the video.

`PushVideoSource` shows frames that your app makes or decodes itself. Push top-down BGRA frames into it from any thread; the control shows the latest one:
```cs
var source = new PushVideoSource(width, height);
mediaControl.Source = source;
...
source.Push(bgraFrame, width * 4); // the frame and its stride in bytes
```
Many live streams can play side by side in one window:
- Live sound (from a source that can't seek) is handed to the output in batches of up to 100 ms. Playback starts once 120 ms is queued. Each time the output runs dry, the amount it waits for doubles, up to 480 ms, so a slow network or machine gets the delay it needs and a fast one keeps it short.
- `GpuMediaControl` draws pictures of up to `GpuMediaControl.SharedSurfaceMaxPixels` (1920x1080 by default) into one Direct3D surface shared by all controls on the same screen, which WPF shows in one go. A larger picture gets a surface of its own; set the limit to 0 to give every control its own surface.

## Samples
The samples target .NET 11, so they need the .NET 11 SDK. The console samples run on Windows, macOS and Linux; the WPF player runs only on Windows. The recorders take how long to record, in seconds, as their first argument - `dotnet run -- 10` - or record until a key is pressed.

### SharpMediaPlayer
Sample WPF video player that supports RTSP real-time video, MP4 files, AVIF/HEIC/HEIF images, screen capture and Media Foundation devices such as a webcam. Its WebRTC source (from any WHEP endpoint) is left out until SharpWebRTC is published on nuget.org. Its RTSP and WebRTC sources (`RtpSourceBase`) can show a wall of live streams: with `SkipFrames` on, a stream whose video falls more than 1.5 s behind skips ahead to the next key frame, and sound that has waited more than half a second is dropped, so the stream stays close to live.
![SharpMediaPlayer](SharpMediaPlayer.png)

### SharpMediaTranscoder
Demonstrates how to transcode H264 fragmented MP4 into H265 fragmented MP4.

### SharpScreenCapture
Demonstrates how to capture the screen and encode it into H265 MP4.

### SharpWavePlayer
Shows how to play AAC audio from a MP4 file.

### SharpWebcamRecorder
Shows how to capture video from a webcam and record it into H265 MP4.
