using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using SharpMediaFoundationInterop.Codecs;
using SharpMediaFoundationInterop.Utils;
using System.Threading;

namespace SharpMediaFoundationInterop.WPF
{
    public abstract class MediaSourceBase : ISeekableVideoSource, IAudioSource
    {
        /// <summary>The video's format - and, of the frames handed out, as asked for: see <see cref="TrySetOutputFormat"/>.</summary>
        public VideoInfo VideoInfo
        {
            get => _videoInfo;
            protected set
            {
                if (value != null)
                    value.PixelFormat = PixelFormatOf(value);
                _videoInfo = value;
            }
        }
        private VideoInfo _videoInfo;

        private PixelFormat _outputFormat = PixelFormat.BGR24;

        /// <summary>
        /// Whether frames are handed out as the decoder makes them, for a control that converts them on the GPU: NV12, or of
        /// another <see cref="VideoInfo.FrameFormat"/>, <see cref="PixelFormat.Yuv"/>.
        /// </summary>
        private bool HandsOutDecoded => _outputFormat == PixelFormat.NV12 || _outputFormat == PixelFormat.Yuv;

        /// <summary>The format of the frames handed out of a video: as decoded, of its frame format, or as converted.</summary>
        private PixelFormat PixelFormatOf(VideoInfo info) =>
            !HandsOutDecoded ? _outputFormat
            : info.FrameFormat == VideoFrameFormat.NV12 ? PixelFormat.NV12 : PixelFormat.Yuv;

        // a video, not a picture; nothing to let go of out of sight: a file waits where it was
        bool IVideoSource.IsStill => false;
        void IVideoSource.SetSuspended(bool suspended) { }

        /// <summary>
        /// NV12, or <see cref="PixelFormat.Yuv"/>, hands frames out as the decoder makes them - NV12, or of the stream's
        /// <see cref="VideoInfo.FrameFormat"/> - not converted on the CPU: for a control that converts them on the GPU.
        /// BGR24, as by default, and BGRA32 convert them on the CPU, of the stream's color. Asked for before the source is
        /// initialized.
        /// </summary>
        public bool TrySetOutputFormat(PixelFormat format)
        {
            if (format != PixelFormat.NV12 && format != PixelFormat.Yuv && format != PixelFormat.BGR24 && format != PixelFormat.BGRA32)
                return false;
            _outputFormat = format;
            if (_videoInfo != null)
                _videoInfo.PixelFormat = PixelFormatOf(_videoInfo);
            return true;
        }
        public AudioInfo AudioInfo { get; protected set; }

        protected virtual bool IsStreaming { get; }
        public byte[] Empty { get; private set; } = new byte[0];

        protected IMediaVideoTransform _videoDecoder;
        protected IMediaAudioTransform _audioDecoder;

        /// <summary>Decoded frames, each with the time it is shown at.</summary>
        protected ConcurrentQueue<(object Frame, long Timestamp)> _videoRenderQueue = new ConcurrentQueue<(object Frame, long Timestamp)>();
        /// <summary>Decoded frames of sound, each with the time it starts at; -1 where the source gives none.</summary>
        protected ConcurrentQueue<(byte[] Pcm, long Timestamp)> _audioRenderQueue = new ConcurrentQueue<(byte[] Pcm, long Timestamp)>();

        /// <summary>The decoder's frame, of its <see cref="VideoInfo.FrameFormat"/>: NV12 of most streams.</summary>
        protected byte[] _nv12Buffer;
        private byte[] _pcmBuffer;
        private int _bytesPerPixel;
        private int _imageBufferLen;

        /// <summary>How the frames' samples become sRGB, converted on the CPU: of the stream's color.</summary>
        private VideoColor _color;
        protected long _videoFrames = 0;
        protected long _audioFrames = 0;
        protected bool _isLowLatency = false;
        private bool _disposedValue;

        public abstract Task InitializeAsync();

        public byte[] GetAudioSample() => GetAudioSample(out _);

        /// <summary>
        /// The time of the next frame of sound decoded: that of the first frame read since a seek, then on by each frame's
        /// length - the decoder's own delay, of a frame or two, is the same for every frame, and its outputs are not timed.
        /// -1 until a frame of a time is read.
        /// </summary>
        private long _audioOutTime = -1;
        private static readonly long AudioTimeGap = TimeSpan.FromMilliseconds(250).Ticks;

        public virtual byte[] GetAudioSample(out long timestamp)
        {
            // Dispose waits for a frame being decoded, and a disposed source makes no decoder again
            lock (_audioSync)
            {
                if (_disposedValue)
                {
                    timestamp = -1;
                    return Empty;
                }
                return DecodeAudioSample(out timestamp);
            }
        }

        // decoding of sound and video, each with its own lock, which Dispose takes before it disposes that decoder
        private readonly object _audioSync = new object();
        private readonly object _videoSync = new object();

        private byte[] DecodeAudioSample(out long timestamp)
        {
            timestamp = -1;
            var audioInfo = AudioInfo;
            if (audioInfo == null || _audioUnavailable)
            {
                return null;
            }

            if (_audioDecoder == null)
            {
                try
                {
                    CreateAudioDecoder(audioInfo);
                }
                catch (Exception ex)
                {
                    // A sound no decoder here decodes - AAC of 4 channels, Opus of more than 2 - said once, not at every
                    // frame asked for, and the source of no sound from then on: a player opens no output for it again and
                    // again. The video plays on without it.
                    _audioUnavailable = true;
                    _audioDecoder?.Dispose();
                    _audioDecoder = null;
                    AudioInfo = null;
                    if (Log.ErrorEnabled) Log.Error($"No sound: {audioInfo.AudioCodec} of {audioInfo.ChannelCount} channels is not decoded here: {ex.Message}", ex);
                    return null;
                }
            }

            // of sound alone there is no video's thread to do a seek: the sound's does it
            if (IsSoundOnly)
                ApplyPendingSeek();
            ApplyPendingAudioSeek();

            // no sound in trick play: faster or backwards, it is noise; at 1x again, the seek to where the video is brings
            // it back in step
            if (Rate != 1 || _audioEnded)
                return Empty;

            if (_audioRenderQueue.TryDequeue(out var sample))
            {
                timestamp = sample.Timestamp;
                return sample.Pcm;
            }

            IList<ArraySegment<byte>> frame;
            while (_audioRenderQueue.Count == 0 && (frame = ReadNextAudio(out long frameTime)) != null)
            {
                // A time far from where the frames' lengths have got to is a gap in the sound - a live source let go of what
                // waited too long - and the times go on from it: the decoder's delay, of a frame or two, is well within.
                if (frameTime >= 0 && (_audioOutTime < 0 || Math.Abs(frameTime - _audioOutTime) > AudioTimeGap))
                    _audioOutTime = frameTime;

                if (_audioDecoder.ProcessInput(frame[0], 0))
                    TakeDecodedAudio();
            }

            // the end of the file's sound: what the decoder still holds - FLAC's last frame, which it hands out only as
            // the next goes in - drained into the queue once, before the end is said
            if (_audioRenderQueue.IsEmpty && !IsStreaming && !_audioDrained)
            {
                _audioDrained = true;
                _audioDecoder.BeginDrain();
                TakeDecodedAudio();
                _audioDecoder.EndDrain();
            }

            if (_audioRenderQueue.TryDequeue(out sample))
            {
                timestamp = sample.Timestamp;
                return sample.Pcm;
            }
            else
            {
                if (IsStreaming)
                {
                    return Empty;
                }
                else if (CanSeek)
                {
                    // the end of the sound need not be the end of the video, and a seek brings it back
                    CompletedAudio();
                    _audioEnded = true;
                    return Empty;
                }
                else
                {
                    CompletedAudio();
                    return null;
                }
            }
        }

        /// <summary>Whether the sound has no decoder here: none is made again, and there is none to play.</summary>
        private bool _audioUnavailable;

        /// <summary>Whether it is sound alone: of no picture, a file of audio.</summary>
        public bool IsSoundOnly => VideoInfo is not { OriginalWidth: > 0, OriginalHeight: > 0 } && AudioInfo != null;

        /// <summary>
        /// Whether all the sound has been handed out, of a source that can seek - which then hands out none, until a seek
        /// brings it back. On the thread that reads the sound.
        /// </summary>
        public bool IsAudioEnded => _audioEnded;

        /// <summary>Whether the audio has come to its end, with the video still going on: see <see cref="Seek"/>.</summary>
        private bool _audioEnded;

        /// <summary>Whether the decoder has been drained at the end of the sound: once, until a seek.</summary>
        private bool _audioDrained;

        /// <summary>
        /// Where the source's sound starts, on the clock of the video's frames: what the decoder hands out before it is not
        /// played - of a file's edit list, its encoder's priming. long.MinValue, of the base, where the source says none.
        /// </summary>
        protected virtual long AudioStart => long.MinValue;

        /// <summary>The time before which decoded sound is let go of: <see cref="AudioStart"/>, or the time sought; long.MinValue of none.</summary>
        private long _audioTrimBefore = long.MinValue;

        /// <summary>Each frame the audio decoder hands out, as it is to be played, into the queue, timed as it goes.</summary>
        private void TakeDecodedAudio()
        {
            while (_audioDecoder.ProcessOutput(ref _pcmBuffer, out var pcmSize))
            {
                // timed by the bytes the decoder handed out, of its own format: of 24 bit PCM, played as 32
                long pcmTime = _audioOutTime;
                if (_audioOutTime >= 0 && _decodedBytesPerSecond > 0)
                    _audioOutTime += pcmSize * TimeSpan.TicksPerSecond / _decodedBytesPerSecond;

                // what is before the sound's start, or the time sought, let go of, to the frame: of a frame partly before it,
                // its samples before it
                if (_audioTrimBefore != long.MinValue && pcmTime >= 0 && _decodedBytesPerSecond > 0)
                {
                    if (_audioOutTime <= _audioTrimBefore)
                        continue;
                    if (pcmTime < _audioTrimBefore)
                    {
                        int block = (int)Math.Max(1, _audioDecoder.Channels * _audioDecoder.BitsPerSample / 8);
                        // of the samples nearest the time: a time of ticks is of no whole sample - of AAC's 1024 at 44.1 kHz
                        long skip = (long)Math.Round((double)(_audioTrimBefore - pcmTime) * _decodedBytesPerSecond / TimeSpan.TicksPerSecond / block) * block;
                        skip = Math.Min(skip, pcmSize);
                        Buffer.BlockCopy(_pcmBuffer, (int)skip, _pcmBuffer, 0, (int)(pcmSize - skip));
                        pcmSize -= (uint)skip;
                        pcmTime += skip * TimeSpan.TicksPerSecond / _decodedBytesPerSecond;
                    }
                    _audioTrimBefore = long.MinValue;
                    if (pcmSize == 0)
                        continue;
                }

                if (_audioConversion == AudioConversion.Int24ToInt32)
                {
                    byte[] widened = RentAudio((int)(pcmSize / 3 * 4));
                    for (int i = 0, j = 0; i + 2 < pcmSize; i += 3, j += 4)
                    {
                        widened[j] = 0;
                        widened[j + 1] = _pcmBuffer[i];
                        widened[j + 2] = _pcmBuffer[i + 1];
                        widened[j + 3] = _pcmBuffer[i + 2];
                    }
                    _audioRenderQueue.Enqueue((widened, pcmTime));
                    Interlocked.Increment(ref _audioFrames);
                }
                else if (_audioConversion == AudioConversion.FloatToInt32)
                {
                    byte[] decoded = RentAudio((int)pcmSize);
                    for (int i = 0; i < pcmSize / 4; i++)
                    {
                        float ieeeFloat = BitConverter.ToSingle(_pcmBuffer, i * 4);
                        ieeeFloat = Math.Clamp(ieeeFloat, -1.0f, 1.0f);                                
                        int pcm = (int)(ieeeFloat * int.MaxValue);
                        decoded[i * 4 + 0] = (byte)((pcm & 0x000000FF) >> 0);
                        decoded[i * 4 + 1] = (byte)((pcm & 0x0000FF00) >> 8);
                        decoded[i * 4 + 2] = (byte)((pcm & 0x00FF0000) >> 16);
                        decoded[i * 4 + 3] = (byte)((pcm & 0xFF000000) >> 24);
                    }
                    _audioRenderQueue.Enqueue((decoded, pcmTime));
                    Interlocked.Increment(ref _audioFrames);
                }
                else
                {
                    byte[] decoded = RentAudio((int)pcmSize);
                    Buffer.BlockCopy(_pcmBuffer, 0, decoded, 0, (int)pcmSize);
                    _audioRenderQueue.Enqueue((decoded, pcmTime));
                    Interlocked.Increment(ref _audioFrames);
                }
            }
        }

        /// <summary>What the decoded sound is made into to be played, of the PCM the decoder hands out.</summary>
        private enum AudioConversion
        {
            /// <summary>16 bit integer PCM, as AAC's, MP3's and of 16 bits FLAC's and ALAC's decoders hand out: played as it is.</summary>
            None,

            /// <summary>32 bit float, as Opus's decoder hands out: played as 32 bit integer PCM.</summary>
            FloatToInt32,

            /// <summary>24 bit integer PCM, as FLAC's and ALAC's decoders hand out of a stream of 24 bits: played as 32 bit.</summary>
            Int24ToInt32,
        }

        private AudioConversion _audioConversion;

        /// <summary>The bytes a second of the PCM the decoder hands out, which the sound is timed by.</summary>
        private long _decodedBytesPerSecond;

        /// <summary>The time a seek done on the video's thread is to, for the sound to follow on its own; -1 where there is none.</summary>
        private long _pendingAudioSeek = -1;

        /// <summary>
        /// A seek's part of the sound, on the thread that reads the sound, which its decoder and its reading belong to: what
        /// is decoded is let go of, and reading goes on from the time sought - at 1x; at another rate there is no sound.
        /// </summary>
        private void ApplyPendingAudioSeek()
        {
            long seek = Interlocked.Exchange(ref _pendingAudioSeek, -1);
            if (seek < 0)
                return;

            _audioDecoder.Flush();
            while (_audioRenderQueue.TryDequeue(out var audio))
                ReturnAudioSample(audio.Pcm);
            _audioOutTime = -1;
            // played from the time sought, to the sample: not from the frame before it, nor before the sound starts
            _audioTrimBefore = Math.Max(seek, AudioStart);
            _audioEnded = false;
            _audioDrained = false;
            if (Rate == 1)
                SeekAudio(seek);
        }

        /// <summary>
        /// The next audio frame, as views of the source's buffer, valid until this is called again: it is decoded before
        /// then, so the source need not copy it.
        /// </summary>
        protected abstract IList<ArraySegment<byte>> ReadNextAudio();

        /// <summary>
        /// The next audio frame, as <see cref="ReadNextAudio()"/>, and its time, on the clock of the video's frames; -1
        /// where the source does not know it.
        /// </summary>
        protected virtual IList<ArraySegment<byte>> ReadNextAudio(out long timestamp)
        {
            timestamp = -1;
            return ReadNextAudio();
        }

        /// <summary>
        /// The decoded audio frames, of one size for a stream, kept for reuse: a frame handed out is the exact size of its
        /// PCM, which its consumer takes its length from, so ArrayPool's larger arrays would not do.
        /// </summary>
        private readonly FramePool _audioPool = new FramePool(16);

        private byte[] RentAudio(int size) => _audioPool.Rent(size);

        /// <summary>The time of the access unit decoded last: what one with no time of its own goes in at.</summary>
        private long _lastVideoTime;

        /// <summary>Whether the decoder has given up what it held at the end of the stream - see <see cref="GetVideoSample"/>.</summary>
        private bool _videoDrained;

        // Of a live stream: whether the decoder has been given a frame, has given one out, and when it was given the last.
        private bool _decoderFed;
        private bool _decoderOutput;
        private long _lastInputAt;

        /// <summary>
        /// The decoder drained mid-stream, for a live stream's first frame: a decoder may forget the stream's parameter sets
        /// with it, which a source that sent them once - out of band, of the session's description - sends again with the
        /// next frame.
        /// </summary>
        protected virtual void OnVideoDecoderDrained() { }

        /// <summary>How long a live stream's first frame may wait in the decoder for the frames after it before it is drained.</summary>
        private static readonly TimeSpan FirstFrameDrainDelay = TimeSpan.FromMilliseconds(150);

        /// <summary>The next frame, of the CPU's memory: see <see cref="GetVideoFrame"/> for frames of the GPU's.</summary>
        public virtual byte[] GetVideoSample(out long timestamp)
        {
            var frame = GetVideoFrame(out timestamp);
            if (frame is GpuVideoFrame gpu)
            {
                gpu.Release();
                throw new InvalidOperationException("Frames decoded on the GPU are read with GetVideoFrame.");
            }
            return (byte[])frame;
        }

        /// <summary>
        /// The next frame: an array - empty where none is ready yet - or, decoded on the GPU where
        /// <see cref="TryUseDirect3D"/> was asked for, a <see cref="GpuVideoFrame"/>; null where there are no more.
        /// </summary>
        public virtual object GetVideoFrame(out long timestamp)
        {
            lock (_videoSync)
            {
                if (_disposedValue)
                {
                    timestamp = -1;
                    return Empty;
                }
                return DecodeVideoFrame(out timestamp);
            }
        }

        private object DecodeVideoFrame(out long timestamp)
        {
            timestamp = -1;
            var videoInfo = VideoInfo;
            if (videoInfo == null)
            {
                return null;
            }

            if (_videoDecoder == null)
            {
                CreateVideoDecoder(videoInfo);
            }

            ApplyPendingSeek();

            if (!_videoRenderQueue.IsEmpty)
                return Dequeue(out timestamp);

            if (CanSeek && IsKeyFramesOnly)
            {
                // faster than the decoder keeps up with: the key frames alone, each decoded on its own
                if (!NextKeyFrame(videoInfo))
                {
                    CompletedVideo();
                    return null;
                }
                return _videoRenderQueue.IsEmpty ? Empty : Dequeue(out timestamp);
            }

            if (CanSeek && Rate < 0)
            {
                // backwards: a group of pictures decoded forwards, its frames handed out last first
                if (!NextFramesBackwards(videoInfo))
                {
                    // at the start: the end, the other way
                    CompletedVideo();
                    return null;
                }
                return _videoRenderQueue.IsEmpty ? Empty : Dequeue(out timestamp);
            }

            IList<ArraySegment<byte>> au;
            while (_videoRenderQueue.IsEmpty && (au = ReadNextVideo(out long auTime)) != null)
            {
                // The source's time of the access unit, which every unit of it carries in: the decoder hands it back with
                // the frame, in the order the frames are shown.
                long videoTime = auTime >= 0 ? auTime : _lastVideoTime;
                _lastVideoTime = videoTime;
                _lastInputAt = Stopwatch.GetTimestamp();
                // by index: an enumerator of the interface is an object made of every frame
                for (int i = 0; i < au.Count; i++)
                {
                    if (_videoDecoder.ProcessInput(au[i], videoTime))
                    {
                        _decoderFed = true;
                        CollectVideoFrames(videoInfo);
                    }
                }
            }

            // A live stream's first frame, held by the decoder for the frames after it to put it in order of showing,
            // while none come: as a server starting a client on the last key frame it kept sends nothing more until the next
            // one - seconds, of a group of pictures. Drained, it is shown. Only the first: drained later, on a pause in the
            // stream, a decoder may lose the pictures the frames after it refer to.
            if (_videoRenderQueue.IsEmpty && IsStreaming && _decoderFed && !_decoderOutput
                && Stopwatch.GetElapsedTime(_lastInputAt) > FirstFrameDrainDelay)
            {
                _decoderFed = false;
                _videoDecoder.BeginDrain();
                CollectVideoFrames(videoInfo);
                _videoDecoder.EndDrain();
                OnVideoDecoderDrained();
            }

            // At the end of a file the decoder still holds the frames it was keeping to put the next ones in order - a
            // whole group of pictures, some decoders: drained, they come out, and are shown before the end is.
            if (_videoRenderQueue.IsEmpty && !IsStreaming && !_videoDrained)
            {
                _videoDrained = true;
                _videoDecoder.BeginDrain();
                CollectVideoFrames(videoInfo);
                _videoDecoder.EndDrain();
            }

            if (!_videoRenderQueue.IsEmpty)
            {
                return Dequeue(out timestamp);
            }
            else
            {
                if (IsStreaming)
                {
                    return Empty;
                }
                else
                {
                    CompletedVideo();
                    return null;
                }
            }
        }

        private object Dequeue(out long timestamp)
        {
            timestamp = -1;
            if (!_videoRenderQueue.TryDequeue(out var sample))
                return Empty;
            timestamp = sample.Timestamp;
            if (timestamp >= 0)
                _position = timestamp;
            return sample.Frame;
        }

        /// <summary>
        /// The frames the decoder has ready, made into pictures and queued, each with its time - but those from before the
        /// time a seek is to, which were decoded only for the frames after them to be.
        /// </summary>
        private void CollectVideoFrames(VideoInfo videoInfo)
        {
            while (TakeOutput(out long frameTime))
            {
                _decoderOutput = true;
                if (frameTime < _discardBefore || !IsShown(frameTime))
                {
                    DropOutput();
                    continue;
                }
                EnqueueOutput(frameTime, videoInfo);
            }
        }

        /// <summary>A decoded frame made into the picture shown, in an array of the pool, and queued with its time.</summary>
        private void EnqueuePicture(byte[] decodedFrame, long frameTime, VideoInfo videoInfo)
        {
            var format = videoInfo.FrameFormat;
            if (HandsOutDecoded)
            {
                // as the decoder made it, of its coded size: the GPU converts it
                int size = (int)VideoFrameFormats.FrameSize(format, videoInfo.Width, videoInfo.Height);
                byte[] frame;
                if (ReferenceEquals(decodedFrame, _nv12Buffer) && decodedFrame.Length == size)
                {
                    // the decoder's own buffer, of the size shown: handed out as it is, and the decoder given another of
                    // the pool to fill next - a frame of megabytes is not copied
                    frame = decodedFrame;
                    _nv12Buffer = FramePool.Shared.Rent(size);
                }
                else
                {
                    frame = FramePool.Shared.Rent(size);
                    Buffer.BlockCopy(decodedFrame, 0, frame, 0, Math.Min(size, decodedFrame.Length));
                }
                _videoRenderQueue.Enqueue((frame, frameTime));
                Interlocked.Increment(ref _videoFrames);
                return;
            }

            // converted here, of the stream's color, top-down: the picture, the top left of the coded frame, turned as
            // it is shown
            byte[] picture = FramePool.Shared.Rent(_imageBufferLen);
            _color.Convert(decodedFrame, format, (int)VideoFrameFormats.Stride(format, videoInfo.Width), (int)videoInfo.Height,
                (int)videoInfo.OriginalWidth, (int)videoInfo.OriginalHeight, picture, (int)videoInfo.ShownWidth, _bytesPerPixel,
                FramePlacement.Whole((int)videoInfo.OriginalWidth, (int)videoInfo.OriginalHeight, videoInfo.Orientation));
            _videoRenderQueue.Enqueue((picture, frameTime));
            Interlocked.Increment(ref _videoFrames);
        }

        /// <summary>
        /// The next access unit's units, as views of the source's buffer, valid until this is called again: they are
        /// decoded before then, so the source need not copy them. Parameter sets go with the first access unit, at its
        /// time: a decoder gives a frame the time of the first input that went into it.
        /// </summary>
        /// <param name="timestamp">
        /// When the access unit is shown, in 100 ns units from wherever the source's clock starts - the times of one
        /// source are measured against each other, never against a wall clock - or -1 where it has none.
        /// </param>
        protected abstract IList<ArraySegment<byte>> ReadNextVideo(out long timestamp);

        protected virtual void CompletedVideo()
        {
            // drained already, with what it gave up shown
            _videoDrained = false;
            Interlocked.Exchange(ref _videoFrames, 0);
        }

        #region Seeking and trick play

        /// <summary>Whether frames can be had from anywhere, and at any rate: a file's can, a live stream's cannot.</summary>
        public virtual bool CanSeek => false;

        /// <summary>How long the video is, from <see cref="StartTime"/>, in 100 ns units; -1 where it is not known.</summary>
        public virtual long Duration => -1;

        /// <summary>The time of the first frame, which a position is counted from.</summary>
        public virtual long StartTime => 0;

        /// <summary>How many frames there are; -1 of a source that does not index them, as by default.</summary>
        public virtual long FrameCount => -1;

        /// <summary>The number of the frame shown at a time, from 0 - the last at or before it; -1 where frames are not indexed.</summary>
        public virtual long FrameAt(long time) => -1;

        /// <summary>The time a frame is shown at, of its number; -1 where frames are not indexed, or there is no such frame.</summary>
        public virtual long TimeOfFrame(long frame) => -1;

        /// <summary>The time of the frame handed out last; -1 before the first.</summary>
        public long Position => Interlocked.Read(ref _position);
        private long _position = -1;

        /// <summary>
        /// How fast, and which way, frames are handed out: 1 is forwards as recorded, 2, 4 and 8 that many times faster, and
        /// the same numbers below 0 backwards. They are handed out in the order shown at that rate; showing each when its
        /// time comes, at that rate, is the player's.
        /// </summary>
        public int Rate { get; private set; } = 1;

        /// <summary>The number of the seek done last: those before it have no frames handed out any more.</summary>
        public long Request => Interlocked.Read(ref _request);
        private long _request;

        /// <summary>
        /// Rates this fast, either way, are of key frames alone, each decoded on its own: for a machine that cannot decode
        /// every frame so fast. 0, as it is by default, for every rate to decode every frame.
        /// </summary>
        public int KeyFrameRate { get; set; }

        /// <summary>
        /// The most frames a second handed out, played fast: those between are decoded, for the frames after them, but not
        /// made into pictures - what a screen does not show is not worth the conversion, nor, backwards, the memory.
        /// </summary>
        public const int ShownPerSecond = 60;

        /// <summary>
        /// How far apart the frames handed out are at the rate played, in 100 ns units: the frames shown a second, at that
        /// rate. 0 at 1x and 2x, where every frame is handed out.
        /// </summary>
        public long FrameSpacing => Math.Abs(Rate) > 2 ? Math.Abs(Rate) * TimeSpan.TicksPerSecond / ShownPerSecond : 0;

        // The span of FrameSpacing the frame handed out last is of: one frame is handed out of each.
        private long _lastSpan = long.MinValue;

        /// <summary>Whether a frame is handed out, forwards: the first of its span of <see cref="FrameSpacing"/>.</summary>
        private bool IsShown(long frameTime)
        {
            long spacing = FrameSpacing;
            if (spacing <= 0 || frameTime < 0)
                return true;

            long span = frameTime / spacing;
            if (span == _lastSpan)
                return false;
            _lastSpan = span;
            return true;
        }

        private bool IsKeyFramesOnly => KeyFrameRate > 0 && Math.Abs(Rate) >= KeyFrameRate;

        // The seek asked for and not yet done, and its number: taken together, under the lock, so that the number done is
        // always that of the time and rate done.
        private readonly object _pendingLock = new object();
        private long _pendingSeek = -1;
        private int _pendingRate = 1;
        private long _requested;

        public long Seek(long time, int rate)
        {
            if (rate != 1 && rate != 2 && rate != 4 && rate != 8 && rate != -1 && rate != -2 && rate != -4 && rate != -8)
                throw new ArgumentOutOfRangeException(nameof(rate), rate, "1, 2, 4 or 8, forwards or backwards");
            lock (_pendingLock)
            {
                _pendingSeek = Math.Max(0, time);
                _pendingRate = rate;
                return ++_requested;
            }
        }

        /// <summary>
        /// Moves the video to a key frame, the next access unit read being it, parameter sets and all: the last at or before
        /// <paramref name="time"/>, or with <paramref name="after"/>, the first after it.
        /// </summary>
        /// <returns>The time of the key frame; -1 where there is none.</returns>
        protected virtual long SeekVideoToSync(long time, bool after) => -1;

        /// <summary>Moves the audio to the frame at or before a time.</summary>
        protected virtual void SeekAudio(long time) { }

        // Forwards, after a seek: the frames before the time sought are decoded, for those after them, but not shown.
        private long _discardBefore = -1;

        // Key frames alone: the time of the one handed out last, and whether that was the one sought to.
        private long _keyCursor = -1;
        private bool _keyFirst;

        // Backwards: the frames from before this time are the ones handed out next.
        private long _reverseBefore = -1;

        // The frames of a group of pictures being decoded to be handed out backwards: copies of the decoder's, the latest
        // before the time handed out down to, as many as the memory set aside holds.
        private readonly List<(object Frame, long Time)> _reverseWindow = new List<(object Frame, long Time)>();
        private const long ReverseWindowBytes = 256L * 1024 * 1024;

        /// <summary>A seek, or a new rate, asked for: done on the thread that decodes, which the decoders belong to.</summary>
        private void ApplyPendingSeek()
        {
            long seek;
            lock (_pendingLock)
            {
                seek = _pendingSeek;
                if (seek < 0)
                    return;
                _pendingSeek = -1;
                Rate = _pendingRate;
                Interlocked.Exchange(ref _request, _requested);
            }

            if (!CanSeek)
                return;

            while (_videoRenderQueue.TryDequeue(out var queued))
                ReleaseFrame(queued.Frame);
            ClearReverseWindow();
            _videoDecoder?.Flush();
            _videoDrained = false;

            // the sound's part of it is done by the thread that reads the sound, before the next frame of it
            Interlocked.Exchange(ref _pendingAudioSeek, seek);

            Interlocked.Exchange(ref _position, seek);
            _discardBefore = -1;
            _keyCursor = -1;
            _reverseBefore = -1;

            _lastSpan = long.MinValue;
            if (IsKeyFramesOnly)
            {
                _keyCursor = seek;
                _keyFirst = true;
            }
            else if (Rate < 0)
            {
                // the frame at the time sought, and those before it
                _reverseBefore = seek + 1;
            }
            else
            {
                // from before the first key frame: from it
                if (SeekVideoToSync(seek, after: false) < 0)
                    SeekVideoToSync(seek, after: true);
                _discardBefore = seek;
            }
        }

        /// <summary>
        /// The next key frame, forwards or backwards, decoded on its own and queued.
        /// </summary>
        /// <returns>False where there is none: the end, or the start.</returns>
        private bool NextKeyFrame(VideoInfo videoInfo)
        {
            // the first the way played, from the time sought - at or after it forwards, at or before it backwards - then the
            // next
            long sync = _keyFirst
                ? Rate > 0 ? SeekVideoToSync(_keyCursor - 1, after: true) : SeekVideoToSync(_keyCursor, after: false)
                : Rate > 0 ? SeekVideoToSync(_keyCursor, after: true) : SeekVideoToSync(_keyCursor - 1, after: false);
            if (sync < 0)
                return false;

            _keyFirst = false;
            _keyCursor = sync;

            _videoDecoder.Flush();
            var au = ReadNextVideo(out long auTime);
            if (au == null)
                return false;
            foreach (var unit in au)
                _videoDecoder.ProcessInput(unit, auTime >= 0 ? auTime : sync);

            // a key frame is all there is to decode: drained, it comes out without the frames after it going in
            _videoDecoder.BeginDrain();
            while (TakeOutput(out long frameTime))
                EnqueueOutput(frameTime, videoInfo);
            _videoDecoder.EndDrain();
            return true;
        }

        /// <summary>
        /// The frames before those handed out last, queued last first: the group of pictures they are of decoded from its
        /// key frame, those at or after the frame handed out last let go of, and the latest of the rest kept - as many as
        /// the memory set aside holds; the ones before them are decoded again, for the next lot.
        /// </summary>
        /// <returns>False at the start: there is nothing before it.</returns>
        private bool NextFramesBackwards(VideoInfo videoInfo)
        {
            long sync = SeekVideoToSync(_reverseBefore - 1, after: false);
            if (sync < 0)
                return false;

            int capacity = (int)Math.Clamp(ReverseWindowBytes / Math.Max(1, _nv12Buffer.Length), 4, 120);
            _videoDecoder.Flush();

            bool past = false;
            IList<ArraySegment<byte>> au;
            while (!past && (au = ReadNextVideo(out long auTime)) != null)
            {
                long time = auTime >= 0 ? auTime : sync;
                foreach (var unit in au)
                {
                    if (_videoDecoder.ProcessInput(unit, time))
                        past |= KeepForBackwards(capacity);
                }
            }
            if (!past)
            {
                // the end of the file: what the decoder holds
                _videoDecoder.BeginDrain();
                KeepForBackwards(capacity);
                _videoDecoder.EndDrain();
            }

            for (int i = _reverseWindow.Count - 1; i >= 0; i--)
            {
                var kept = _reverseWindow[i];
                if (kept.Frame is byte[] nv12)
                {
                    EnqueuePicture(nv12, kept.Time, videoInfo);
                }
                else
                {
                    // of the GPU's: handed out as it is, the window letting go of it
                    _videoRenderQueue.Enqueue((kept.Frame, kept.Time));
                    Interlocked.Increment(ref _videoFrames);
                    _reverseWindow[i] = (null, kept.Time);
                }
            }

            // on from the earliest of them - from the start of its span, played fast, whose frame has been handed out - and
            // from before the key frame where there were none
            long spacing = FrameSpacing;
            long earliest = _reverseWindow.Count > 0 ? _reverseWindow[0].Time : sync;
            _reverseBefore = _reverseWindow.Count > 0 && spacing > 0 ? earliest / spacing * spacing : earliest;
            ClearReverseWindow();
            return true;
        }

        /// <summary>
        /// The frames the decoder has ready, kept for <see cref="NextFramesBackwards"/>: the latest from before the frame
        /// handed out last.
        /// </summary>
        /// <returns>Whether a frame from at or after it has come out: the decoder hands frames out in the order shown, so
        /// everything after is too.</returns>
        private bool KeepForBackwards(int capacity)
        {
            bool past = false;
            while (TakeOutput(out long frameTime))
            {
                if (frameTime >= _reverseBefore)
                {
                    past = true;
                    DropOutput();
                    continue;
                }
                // Played fast, one frame a span is handed out: backwards, the last of it, the first played - a frame of the
                // span of the one kept before it takes its place.
                long spacing = FrameSpacing;
                int count = _reverseWindow.Count;
                if (spacing > 0 && count > 0 && _reverseWindow[count - 1].Time / spacing == frameTime / spacing)
                {
                    var same = _reverseWindow[count - 1];
                    ReleaseFrame(same.Frame);
                    _reverseWindow[count - 1] = (KeepOutput(), frameTime);
                    continue;
                }

                _reverseWindow.Add((KeepOutput(), frameTime));
                if (_reverseWindow.Count > capacity)
                {
                    ReleaseFrame(_reverseWindow[0].Frame);
                    _reverseWindow.RemoveAt(0);
                }
            }
            return past;
        }

        private void ClearReverseWindow()
        {
            foreach (var frame in _reverseWindow)
                ReleaseFrame(frame.Frame);
            _reverseWindow.Clear();
        }

        #endregion

        #region Decoding on the GPU

        private Direct3DDevice _direct3D;
        private GpuFramePool _gpuPool;

        // The decoder's output in hand, decoded on the GPU: a texture of its own, copied out into one of the pool before the
        // next is asked for. Null where the output is in the NV12 buffer, of the CPU's memory.
        private DecodedFrame _gpuOutput;

        /// <summary>Frames decoded on the GPU, where the decoder can: see <see cref="IVideoSource.TryUseDirect3D"/>.</summary>
        public bool TryUseDirect3D(Direct3DDevice device)
        {
            _direct3D = device;
            return device != null;
        }

        /// <summary>The decoder, where it can decode on the GPU.</summary>
        private IGpuVideoTransform GpuDecoder => _videoDecoder as IGpuVideoTransform;

        /// <summary>
        /// Whether the frames are decoded on the GPU, of the device given: NV12, handed out to a control that converts them,
        /// of a color the GPU's video processor shows as well as a shader would, and turned - not mirrored - as it can.
        /// Others are decoded into the CPU's memory, which the control's shader converts, or this does.
        /// </summary>
        private bool DecodesOnGpu(VideoInfo info) =>
            _direct3D != null && HandsOutDecoded && info.FrameFormat == VideoFrameFormat.NV12 && info.ColorOrDefault.IsVideoProcessorColor
            && !info.Orientation.IsMirrored;

        /// <summary>The decoder made, given the device first where there is one and it can take it.</summary>
        private void InitializeVideoDecoder(VideoInfo info)
        {
            var gpu = GpuDecoder;
            if (DecodesOnGpu(info) && gpu != null)
                gpu.GpuDevice = _direct3D.NativeDevice;
            _videoDecoder.Initialize();
            if (DecodesOnGpu(info) && gpu != null && gpu.UsesDevice && gpu.ProvidesSamples && _gpuPool == null)
                _gpuPool = new GpuFramePool(_direct3D, info.Width, info.Height);
            if (_direct3D != null && Log.InfoEnabled)
                Log.Info($"{info.VideoCodec} {info.FrameFormat} decoded on the {(gpu?.UsesDevice == true ? "GPU" : "CPU")}");
        }

        /// <summary>
        /// The decoder's next frame, if it has one: of the GPU's memory, held in hand, or of the CPU's, in the NV12 buffer - a
        /// decoder on a device may hand out either.
        /// </summary>
        private bool TakeOutput(out long frameTime)
        {
            var gpu = GpuDecoder;
            if (gpu == null || !gpu.ProvidesSamples)
                return _videoDecoder.ProcessOutput(ref _nv12Buffer, out _, out frameTime);

            if (!gpu.ProcessOutput(out DecodedFrame frame, out frameTime))
                return false;

            if (_gpuPool != null && frame.IsOnGpu)
            {
                _gpuOutput = frame;
                return true;
            }

            // of the CPU's memory after all: into the buffer, as a decoder filling ours does
            using (frame)
                frame.CopyTo(_nv12Buffer, out _);
            return true;
        }

        /// <summary>Lets go of the output in hand, not shown.</summary>
        private void DropOutput()
        {
            if (_gpuOutput != null)
            {
                _gpuOutput.Dispose();
                _gpuOutput = null;
            }
        }

        /// <summary>The output in hand as a frame of its own: a texture of the pool, or an NV12 array.</summary>
        private object KeepOutput()
        {
            if (_gpuOutput != null)
            {
                var frame = _gpuPool.CopyOf(_gpuOutput);
                DropOutput();
                return frame;
            }

            byte[] copy = FramePool.Shared.Rent(_nv12Buffer.Length);
            Buffer.BlockCopy(_nv12Buffer, 0, copy, 0, _nv12Buffer.Length);
            return copy;
        }

        /// <summary>The output in hand queued to be shown: of the GPU's memory as it is, of the CPU's made into a picture.</summary>
        private void EnqueueOutput(long frameTime, VideoInfo videoInfo)
        {
            if (_gpuOutput != null)
            {
                _videoRenderQueue.Enqueue((KeepOutput(), frameTime));
                Interlocked.Increment(ref _videoFrames);
                return;
            }
            EnqueuePicture(_nv12Buffer, frameTime, videoInfo);
        }

        private static void ReleaseFrame(object frame)
        {
            if (frame is GpuVideoFrame gpu)
                gpu.Release();
            else if (frame is byte[] bytes)
                FramePool.Shared.Return(bytes);
        }

        /// <summary>Gives a frame of <see cref="GetVideoFrame"/> back.</summary>
        public void ReturnVideoFrame(object frame)
        {
            ReleaseFrame(frame);
        }

        #endregion

        protected virtual void CompletedAudio() 
        {
            _audioOutTime = -1;
            _audioDecoder.Drain();
            Interlocked.Exchange(ref _audioFrames, 0);
        }

        /// <summary>
        /// A decoder of the source's own, where it needs one the codec alone does not say: one that hands out only some of
        /// the pictures it decodes, say. Null, as it is by default, for the codec's. Made on the thread the samples are
        /// decoded on, and initialized by the source.
        /// </summary>
        protected virtual IMediaVideoTransform CreateCustomVideoDecoder(VideoInfo info) => null;

        /// <summary>
        /// The threads a decoder of the CPU decodes on: of a small picture one, of one up to 1280 by 720 two, else 0 - as
        /// many as the decoder takes, one of each core. A small picture is decoded in time by one, and a wall of them
        /// - each decoder with a thread of every core, hundreds for the cores to go round - falls behind for it.
        /// </summary>
        private static uint DecoderThreads(VideoInfo info)
        {
            long pixels = (long)info.OriginalWidth * info.OriginalHeight;
            return pixels <= 640 * 480 ? 1u : pixels <= 1280 * 720 ? 2u : 0u;
        }

        protected virtual void CreateVideoDecoder(VideoInfo info)
        {
            // decoders must be created on the same thread as the samples
            var custom = CreateCustomVideoDecoder(info);
            if (custom != null)
            {
                _videoDecoder = custom;
                InitializeVideoDecoder(info);
            }
            else
            {
                _videoDecoder = MediaCodecs.CreateVideoDecoder(VideoCodecOf(info.VideoCodec), new VideoDecoderOptions
                {
                    Width = info.OriginalWidth,
                    Height = info.OriginalHeight,
                    FpsNom = info.FpsNom,
                    FpsDenom = info.FpsDenom,
                    LowLatency = _isLowLatency,
                    OutputFormat = info.FrameFormat,
                    Threads = DecoderThreads(info),
                });
                InitializeVideoDecoder(info);
            }

            // converted on the CPU, where it is not handed out as decoded: of the stream's color, BGR or BGRA
            _color = info.ColorOrDefault;
            _bytesPerPixel = _outputFormat == PixelFormat.BGRA32 ? 4 : 3;
            _imageBufferLen = (int)(info.OriginalWidth * info.OriginalHeight) * _bytesPerPixel;

            _nv12Buffer = new byte[_videoDecoder.OutputSize];
        }

        /// <summary>The codec of a <see cref="VideoInfo.VideoCodec"/>.</summary>
        private static VideoCodec VideoCodecOf(string codec) => codec switch
        {
            "H264" => VideoCodec.H264,
            "H265" => VideoCodec.H265,
            "AV1" => VideoCodec.AV1,
            "VP8" => VideoCodec.VP8,
            "VP9" => VideoCodec.VP9,
            "H262" => VideoCodec.H262, // MPEG-1 as well: MPEG-2's decoder decodes both
            "H263" => VideoCodec.H263,
            "MPEG4" => VideoCodec.Mpeg4,
            "MJPEG" => VideoCodec.Mjpeg,
            // H266 is as of 8/3/2025 not supported by Media Foundation
            _ => throw new NotSupportedException($"Video codec {codec}")
        };

        private void CreateAudioDecoder(AudioInfo info)
        {
            // decoders must be created on the same thread as the samples
            var codec = info.AudioCodec switch
            {
                "AAC" => AudioCodec.AAC,
                "OPUS" => AudioCodec.Opus,
                "MP3" => AudioCodec.Mp3,
                "MP2" => AudioCodec.Mp2,
                "FLAC" => AudioCodec.Flac,
                "ALAC" => AudioCodec.Alac,
                "PCM" => AudioCodec.Pcm,
                _ => throw new NotSupportedException($"Audio codec {info.AudioCodec}")
            };
            _audioDecoder = MediaCodecs.CreateAudioDecoder(codec, new AudioDecoderOptions
            {
                Channels = info.ChannelCount,
                SampleRate = info.SampleRate,
                Config = info.UserData,
                SkipSamples = info.SkipSamples,
                Pcm = info.PcmFormat,
            });
            _audioDecoder.Initialize();
            _audioConversion = _audioDecoder.OutputFormat == MediaFormats.Float ? AudioConversion.FloatToInt32
                : _audioDecoder.BitsPerSample == 24 ? AudioConversion.Int24ToInt32 : AudioConversion.None;
            _decodedBytesPerSecond = (long)_audioDecoder.SampleRate * _audioDecoder.Channels * _audioDecoder.BitsPerSample / 8;
            _audioTrimBefore = AudioStart;

            _pcmBuffer = new byte[_audioDecoder.OutputSize];
        }

        public void ReturnVideoSample(byte[] decoded)
        {
            FramePool.Shared.Return(decoded);
        }

        public void ReturnAudioSample(byte[] decoded)
        {
            _audioPool.Return(decoded);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposedValue && disposing)
            {
                // the player's threads may still be decoding: each decoder goes once its frame is done, and none is made again
                lock (_videoSync)
                {
                    _disposedValue = true;
                    _videoDecoder?.Dispose();
                    _videoDecoder = null;
                }

                lock (_audioSync)
                {
                    _audioDecoder?.Dispose();
                    _audioDecoder = null;
                }
            }
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }
}
