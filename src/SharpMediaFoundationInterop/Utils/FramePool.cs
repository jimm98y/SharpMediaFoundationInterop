using System;

namespace SharpMediaFoundationInterop.Utils
{
    /// <summary>
    /// Arrays of the exact size asked for, kept for reuse: frames of video, decoded sound. A frame's array is as long as
    /// its picture or its PCM, which a consumer may take its length from, and is never let go of under memory pressure,
    /// as <see cref="System.Buffers.ArrayPool{T}.Shared"/> lets go of what it holds at each gen2 collection. The frames of
    /// a video are megabytes each, of the large object heap; allocated again, each brings the next gen2 collection on.
    /// Safe to rent from and return to on any thread: one thread decodes, another shows and gives back.
    /// </summary>
    public sealed class FramePool
    {
        /// <summary>
        /// One pool for every source and consumer: a frame may be given back by whatever showed it. It keeps what a wall of
        /// players gives back at once - each has a few frames waiting to be shown, and lets go of them together - up to
        /// 384 MB of arrays: of fewer kept, the rest are allocated again, hundreds of megabytes a second of the large
        /// object heap, and the collections that brings stop every player.
        /// </summary>
        public static FramePool Shared { get; } = new FramePool(1024, 384L << 20);

        private readonly object _lock = new object();
        private readonly byte[][] _arrays;
        // the order each was given back in, the oldest first let go of
        private readonly long[] _returned;
        private int _count;
        private long _clock;
        private readonly long _maxBytes;
        private long _bytes;

        /// <param name="capacity">How many arrays are kept at most, of whatever sizes.</param>
        public FramePool(int capacity = 16) : this(capacity, long.MaxValue)
        {
        }

        /// <param name="capacity">How many arrays are kept at most, of whatever sizes.</param>
        /// <param name="maxBytes">How many bytes of arrays are kept at most: the oldest are let go of for one given back.</param>
        public FramePool(int capacity, long maxBytes)
        {
            if (capacity < 1)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            if (maxBytes < 1)
                throw new ArgumentOutOfRangeException(nameof(maxBytes));
            _maxBytes = maxBytes;
            _arrays = new byte[capacity][];
            _returned = new long[capacity];
        }

        /// <summary>
        /// An array of exactly <paramref name="size"/> bytes, of what was given back or new; its contents are whatever they
        /// were. Where none is of the size, the oldest of another size is let go of: what a stream no longer decodes to.
        /// </summary>
        public byte[] Rent(int size)
        {
            if (size <= 0)
                return Array.Empty<byte>();

            lock (_lock)
            {
                int oldestOther = -1;
                for (int i = _count - 1; i >= 0; i--)
                {
                    var array = _arrays[i];
                    if (array.Length == size)
                    {
                        RemoveAt(i);
                        return array;
                    }
                    if (oldestOther < 0 || _returned[i] < _returned[oldestOther])
                        oldestOther = i;
                }
                if (oldestOther >= 0)
                    RemoveAt(oldestOther);
            }
            return new byte[size];
        }

        /// <summary>Gives an array back, to be rented again; of a full pool, the oldest given back is let go of for it.</summary>
        public void Return(byte[] array)
        {
            if (array == null || array.Length == 0)
                return;

            lock (_lock)
            {
                // room made of the oldest: of the count, and of the bytes
                while (_count > 0 && (_count == _arrays.Length || _bytes + array.Length > _maxBytes))
                {
                    int oldest = 0;
                    for (int i = 1; i < _count; i++)
                        if (_returned[i] < _returned[oldest])
                            oldest = i;
                    RemoveAt(oldest);
                }
                if (array.Length > _maxBytes)
                    return;
                _arrays[_count] = array;
                _returned[_count] = ++_clock;
                _count++;
                _bytes += array.Length;
            }
        }

        /// <summary>Lets go of every array kept.</summary>
        public void Clear()
        {
            lock (_lock)
            {
                Array.Clear(_arrays, 0, _count);
                _count = 0;
                _bytes = 0;
            }
        }

        private void RemoveAt(int i)
        {
            _count--;
            _bytes -= _arrays[i].Length;
            _arrays[i] = _arrays[_count];
            _returned[i] = _returned[_count];
            _arrays[_count] = null;
        }
    }
}
