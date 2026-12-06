using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Media.Audio;
using Windows.Win32.System.Com;

namespace SharpMediaFoundationInterop.Output
{
    /// <summary>
    /// Sound played of WASAPI, shared, on the system's default output: written into the buffer the audio engine reads,
    /// in the process. Of waveOut, each call goes to the audio service, one at a time of all of a process's devices - of a
    /// wall of players, a call waits for the others' longer than a frame of sound lasts, and the sound breaks up.
    /// What the buffer has no room for is kept, and written as room is made by a thread all the outputs share, which
    /// also tells of the buffers played, and moves the sound to another default output as Windows' default changes.
    /// </summary>
    [SupportedOSPlatform("windows10.0.17763.0")]
    internal sealed class WasapiOutput : IAudioOutput
    {
        private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
        private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;

        /// <summary>The engine's buffer asked for, in 100 ns units: a second, more than a player keeps queued.</summary>
        private const long BufferDuration = TimeSpan.TicksPerSecond;

        public uint SampleRate { get; }
        public uint Channels { get; }
        public uint BitsPerSample { get; }
        private readonly uint _channelMask;
        private readonly int _frameBytes;

        public event EventHandler<EventArgs> OnPlaybackCompleted;

        private readonly object _sync = new object();
        private IAudioClient _client;
        private IAudioRenderClient _render;
        private IAudioClock _clock;
        private string _deviceId;
        private uint _bufferFrames;
        private ulong _clockFrequency;
        private bool _closed, _paused, _started, _failureLogged;
        private long _lastOpen;

        // In frames, since opened or reset: written into this client's buffer, and before it into those of outputs the
        // sound was moved from - all counted as played, what of it was not heard let go of. Of each buffer queued, the
        // frames there are once all of it has been written; and what waits for room.
        private long _written, _base;
        private long _enqueued;
        private readonly Queue<long> _ends = new Queue<long>();
        private readonly Queue<Pending> _pending = new Queue<Pending>();
        private int _queued, _completed, _completedTold;

        private sealed class Pending
        {
            public byte[] Data;
            public int Offset, Length;
        }

        private WasapiOutput(uint sampleRate, uint channels, uint bitsPerSample, uint channelMask)
        {
            SampleRate = sampleRate;
            Channels = channels;
            BitsPerSample = bitsPerSample;
            _channelMask = channelMask;
            _frameBytes = (int)(channels * (bitsPerSample / 8));
        }

        /// <summary>An output of the default device, open: null where WASAPI does not take the format, or there is no device.</summary>
        public static WasapiOutput TryCreate(uint sampleRate, uint channels, uint bitsPerSample, uint channelMask)
        {
            if (channels == 0 || bitsPerSample < 8 || bitsPerSample % 8 != 0 || sampleRate == 0)
                return null;
            var output = new WasapiOutput(sampleRate, channels, bitsPerSample, channelMask);

            // made in the multithreaded apartment, where the shared thread calls it
            bool opened = Thread.CurrentThread.GetApartmentState() == ApartmentState.STA
                ? Task.Run(output.TryOpen).GetAwaiter().GetResult()
                : output.TryOpen();
            if (!opened)
                return null;
            Register(output);
            return output;
        }

        private bool TryOpen()
        {
            lock (_sync)
            {
                try
                {
                    Open();
                    return true;
                }
                catch (Exception ex)
                {
                    if (Log.ErrorEnabled) Log.Error($"WASAPI refused {Channels} channels of {BitsPerSample} bits at {SampleRate} Hz: {ex.Message}", ex);
                    Release();
                    return false;
                }
            }
        }

        /// <summary>Under _sync: a client of the default output, of the format, ready to be written to.</summary>
        private unsafe void Open()
        {
            _lastOpen = Stopwatch.GetTimestamp();
            var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(typeof(MMDeviceEnumerator).GUID, true));
            try
            {
                enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out IMMDevice device);
                try
                {
                    _deviceId = IdOf(device);
                    device.Activate(typeof(IAudioClient).GUID, CLSCTX.CLSCTX_ALL, null, out object activated);
                    _client = (IAudioClient)activated;
                }
                finally
                {
                    Marshal.ReleaseComObject(device);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }

            // of a format the engine does not mix in, converted - the rate, and the channels to the speakers there are
            var format = WaveOut.Format(SampleRate, Channels, BitsPerSample, _channelMask);
            _client.Initialize(AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                BufferDuration, 0, (WAVEFORMATEX*)&format, null);
            _client.GetBufferSize(out _bufferFrames);
            _client.GetService(typeof(IAudioRenderClient).GUID, out object render);
            _render = (IAudioRenderClient)render;
            _client.GetService(typeof(IAudioClock).GUID, out object clock);
            _clock = (IAudioClock)clock;
            _clock.GetFrequency(out _clockFrequency);
            _started = false;
            _failureLogged = false;
        }

        private static unsafe string IdOf(IMMDevice device)
        {
            PWSTR id = default;
            device.GetId(&id);
            try
            {
                return id.ToString();
            }
            finally
            {
                PInvoke.CoTaskMemFree(id.Value);
            }
        }

        /// <summary>Under _sync: the client let go of.</summary>
        private void Release()
        {
            if (_client != null && _started)
            {
                try { _client.Stop(); } catch (Exception) { }
            }
            _started = false;
            if (_clock != null) Marshal.ReleaseComObject(_clock);
            if (_render != null) Marshal.ReleaseComObject(_render);
            if (_client != null) Marshal.ReleaseComObject(_client);
            _clock = null;
            _render = null;
            _client = null;
        }

        /// <summary>Under _sync: the device gone, or another the default - the sound moved to the default output.</summary>
        private void Reopen()
        {
            // of no device, or one that fails, tried again a second later
            if (_client == null && Stopwatch.GetTimestamp() - _lastOpen < Stopwatch.Frequency)
                return;
            _base += _written;
            _written = 0;
            Release();
            try
            {
                Open();
            }
            catch (Exception ex)
            {
                Fail(ex);
            }
        }

        /// <summary>
        /// Under _sync: the client given up on - the device gone - until <see cref="Reopen"/> finds another. Meanwhile, as
        /// of waveOut's device not open, what is queued is let go of, counted as played, rather than kept to no end.
        /// </summary>
        private void Fail(Exception ex)
        {
            if (!_failureLogged && Log.ErrorEnabled) Log.Error($"WASAPI: {ex.Message}", ex);
            _failureLogged = true;
            _base += _written;
            _written = 0;
            Release();
            while (_pending.Count > 0)
            {
                var pending = _pending.Dequeue();
                _base += pending.Length / _frameBytes;
                ArrayPool<byte>.Shared.Return(pending.Data);
            }
            Completed(_base);
        }

        /// <summary>Opens it again, where it was closed; open, lets go of what is queued.</summary>
        public void Initialize()
        {
            lock (_sync)
            {
                if (_client == null)
                {
                    _closed = false;
                    try
                    {
                        Open();
                    }
                    catch (Exception ex)
                    {
                        Fail(ex);
                    }
                    Register(this);
                }
            }
            Reset();
        }

        public int QueuedFrames => Volatile.Read(ref _queued);

        public uint GetPosition()
        {
            lock (_sync)
            {
                long frames = 0;
                if (_clock != null)
                {
                    try
                    {
                        _clock.GetPosition(out ulong position, out _);
                        frames = Math.Min(_written, (long)(position * SampleRate / _clockFrequency));
                    }
                    catch (Exception ex)
                    {
                        Fail(ex);
                    }
                }
                return unchecked((uint)((_base + frames) * _frameBytes));
            }
        }

        public void Enqueue(byte[] data, uint length)
        {
            int frames = (int)(length / (uint)_frameBytes);
            if (frames == 0)
                return;
            lock (_sync)
            {
                if (_closed)
                    return;
                _enqueued += frames;
                _ends.Enqueue(_enqueued);
                int offset = 0;
                try
                {
                    if (_client != null && _pending.Count == 0)
                    {
                        _client.GetCurrentPadding(out uint padding);
                        int written = (int)Math.Min(_bufferFrames - padding, (uint)frames);
                        if (written > 0)
                            Write(data, 0, written);
                        offset = written * _frameBytes;
                    }
                }
                catch (Exception ex)
                {
                    Fail(ex);
                }
                int rest = frames * _frameBytes - offset;
                if (_client == null)
                {
                    // no device: let go of, as Fail lets go of what waited
                    _base += rest / _frameBytes;
                    Completed(_base);
                }
                else if (rest > 0)
                {
                    var buffer = ArrayPool<byte>.Shared.Rent(rest);
                    Buffer.BlockCopy(data, offset, buffer, 0, rest);
                    _pending.Enqueue(new Pending { Data = buffer, Length = rest });
                }
                Volatile.Write(ref _queued, _ends.Count);
            }
        }

        /// <summary>Under _sync: frames of <paramref name="data"/> into the engine's buffer, there being room; started, unless paused.</summary>
        private unsafe void Write(byte[] data, int offset, int frames)
        {
            byte* target;
            _render.GetBuffer((uint)frames, &target);
            Marshal.Copy(data, offset, (IntPtr)target, frames * _frameBytes);
            _render.ReleaseBuffer((uint)frames, 0);
            _written += frames;
            if (!_started && !_paused)
            {
                _client.Start();
                _started = true;
            }
        }

        /// <summary>Under _sync: of the buffers queued, those played; what waits written as there is room.</summary>
        private void Update()
        {
            _client.GetCurrentPadding(out uint padding);
            while (_pending.Count > 0 && padding < _bufferFrames)
            {
                var pending = _pending.Peek();
                int frames = (int)Math.Min(_bufferFrames - padding, (uint)(pending.Length / _frameBytes));
                if (frames > 0)
                {
                    Write(pending.Data, pending.Offset, frames);
                    padding += (uint)frames;
                }
                pending.Offset += frames * _frameBytes;
                pending.Length -= frames * _frameBytes;
                if (pending.Length < _frameBytes)
                {
                    _pending.Dequeue();
                    ArrayPool<byte>.Shared.Return(pending.Data);
                }
            }
            Completed(_base + _written - padding);
        }

        /// <summary>Under _sync: the buffers queued that end by <paramref name="played"/> frames, played.</summary>
        private void Completed(long played)
        {
            while (_ends.Count > 0 && _ends.Peek() <= played)
            {
                _ends.Dequeue();
                _completed++;
            }
            Volatile.Write(ref _queued, _ends.Count);
        }

        public void Reset()
        {
            lock (_sync)
            {
                try
                {
                    if (_client != null)
                    {
                        if (_started)
                            _client.Stop();
                        _started = false;
                        _client.Reset();
                    }
                }
                catch (Exception ex)
                {
                    Fail(ex);
                }
                _written = 0;
                _base = 0;
                _enqueued = 0;
                _ends.Clear();
                while (_pending.Count > 0)
                    ArrayPool<byte>.Shared.Return(_pending.Dequeue().Data);
                Volatile.Write(ref _queued, 0);
            }
        }

        public void Pause()
        {
            lock (_sync)
            {
                _paused = true;
                try
                {
                    if (_client != null && _started)
                        _client.Stop();
                }
                catch (Exception ex)
                {
                    Fail(ex);
                }
                _started = false;
            }
        }

        public void Resume()
        {
            lock (_sync)
            {
                _paused = false;
                try
                {
                    if (_client != null && !_started && _written > 0)
                    {
                        _client.Start();
                        _started = true;
                    }
                }
                catch (Exception ex)
                {
                    Fail(ex);
                }
            }
        }

        /// <summary>Of the shared thread: what waits written, the buffers played told of, and the sound moved where the default output is another.</summary>
        private void Pump(string defaultId)
        {
            bool tell;
            lock (_sync)
            {
                if (_closed)
                    return;
                if (_client == null || (defaultId != null && defaultId != _deviceId))
                    Reopen();
                if (_client != null)
                {
                    try
                    {
                        Update();
                    }
                    catch (Exception ex)
                    {
                        Fail(ex);
                    }
                }
                tell = _completed != _completedTold;
                _completedTold = _completed;
            }
            if (tell)
                OnPlaybackCompleted?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose()
        {
            Unregister(this);
            lock (_sync)
            {
                _closed = true;
                Release();
                _ends.Clear();
                while (_pending.Count > 0)
                    ArrayPool<byte>.Shared.Return(_pending.Dequeue().Data);
                Volatile.Write(ref _queued, 0);
            }
        }

        #region The thread all the outputs share

        private static readonly object s_sync = new object();
        private static WasapiOutput[] s_outputs = new WasapiOutput[0];
        private static Thread s_thread;

        /// <summary>How often the thread looks at the outputs: their buffers, a second's worth, have room long before.</summary>
        private const int PumpInterval = 10;

        /// <summary>How often it asks which output is the default, of the audio service.</summary>
        private static readonly long DefaultInterval = Stopwatch.Frequency / 2;

        private static void Register(WasapiOutput output)
        {
            lock (s_sync)
            {
                if (Array.IndexOf(s_outputs, output) >= 0)
                    return;
                var outputs = new WasapiOutput[s_outputs.Length + 1];
                s_outputs.CopyTo(outputs, 0);
                outputs[outputs.Length - 1] = output;
                s_outputs = outputs;
                if (s_thread == null)
                {
                    s_thread = new Thread(PumpLoop) { IsBackground = true, Name = "WASAPI output", Priority = ThreadPriority.AboveNormal };
                    s_thread.Start();
                }
                Monitor.PulseAll(s_sync);
            }
        }

        private static void Unregister(WasapiOutput output)
        {
            lock (s_sync)
            {
                int index = Array.IndexOf(s_outputs, output);
                if (index < 0)
                    return;
                var outputs = new WasapiOutput[s_outputs.Length - 1];
                Array.Copy(s_outputs, 0, outputs, 0, index);
                Array.Copy(s_outputs, index + 1, outputs, index, outputs.Length - index);
                s_outputs = outputs;
            }
        }

        private static void PumpLoop()
        {
            IMMDeviceEnumerator enumerator = null;
            string defaultId = null;
            long defaultAt = 0;
            while (true)
            {
                WasapiOutput[] outputs;
                lock (s_sync)
                {
                    while (s_outputs.Length == 0)
                    {
                        defaultId = null;
                        Monitor.Wait(s_sync);
                    }
                    outputs = s_outputs;
                }
                Thread.Sleep(PumpInterval);

                long now = Stopwatch.GetTimestamp();
                if (now - defaultAt > DefaultInterval)
                {
                    defaultAt = now;
                    try
                    {
                        enumerator ??= (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(typeof(MMDeviceEnumerator).GUID, true));
                        enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out IMMDevice device);
                        try
                        {
                            defaultId = IdOf(device);
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(device);
                        }
                    }
                    catch (Exception)
                    {
                        defaultId = null; // none: each output stays where it is, or is tried again
                    }
                }

                foreach (var output in outputs)
                {
                    try
                    {
                        output.Pump(defaultId);
                    }
                    catch (Exception ex)
                    {
                        if (Log.ErrorEnabled) Log.Error(ex.Message, ex);
                    }
                }
            }
        }

        #endregion
    }
}
