using NAudio.CoreAudioApi.Interfaces;
using NAudio.MediaFoundation;
using NAudio.Wave;
using System.Runtime.InteropServices;

namespace reactivo.Classes;

/// <summary>
/// Decodes a TIDAL stream to mono from any position, fetching only what that position needs.
/// Positions are in samples and come from the decoder's own timestamps. Not thread-safe.
/// </summary>
internal sealed class TrackAudio : IDisposable
{
    private const long MaxStreamBytes = 400L * 1024 * 1024;
    // Consecutive groups share one segment, which gives the decoder time to settle before new audio starts
    private const int SegmentsPerGroup = 3;

    private readonly HttpClient _http;
    private readonly Uri[] _urls;
    private readonly double _durationSec;
    private readonly bool _isSegmented;
    private readonly bool _canSeekExactly = true;

    private readonly Dictionary<int, byte[]> _segments = new();
    private int _group;

    private Stream _stream = null!;
    private PacketReader _reader = null!;
    private float[] _packet = [];
    private int _packetOffset;
    private long _position;

    public int SampleRate { get; private set; }

    /// <param name="urls">One complete file, or a DASH init segment followed by its media segments.</param>
    public TrackAudio(HttpClient http, Uri[] urls, double durationSec)
    {
        _http = http;
        _urls = urls;
        _durationSec = durationSec;
        _isSegmented = urls.Length > 1;

        if (_isSegmented)
        {
            OpenGroup(0);
        }
        else
        {
            var stream = new HttpRangeStream(http, urls[0], MaxStreamBytes);
            // Media Foundation reports the requested time, not the real one, after seeking in a FLAC file
            Span<byte> magic = stackalloc byte[4];
            stream.ReadExactly(magic);
            stream.Position = 0;
            _canSeekExactly = !magic.SequenceEqual("fLaC"u8);
            Open(stream);
        }
    }

    /// <summary>Moves to a sample. Returns false when the track ends before it.</summary>
    public bool Seek(long sample)
    {
        if (_isSegmented)
        {
            int mediaCount = _urls.Length - 1;
            double guess = _durationSec > 0 ? sample / (double)SampleRate / _durationSec * mediaCount : 0;
            OpenGroup(Math.Clamp((int)guess - 1, 0, mediaCount - 1));
            while (_position > sample && _group > 0) OpenGroup(_group - 1);
        }
        else if (_canSeekExactly)
        {
            _reader.SeekTo(sample / (double)SampleRate);
            StartPackets();
        }
        else if (sample < _position)
        {
            _reader.SeekTo(0);
            StartPackets();
        }
        return SkipTo(sample);
    }

    /// <summary>Fills the buffer from the current position. Returns less than asked only at the end of the track.</summary>
    public int Read(Span<float> destination)
    {
        int written = 0;
        while (written < destination.Length)
        {
            if (_packetOffset >= _packet.Length && !Advance()) break;
            int take = Math.Min(destination.Length - written, _packet.Length - _packetOffset);
            _packet.AsSpan(_packetOffset, take).CopyTo(destination[written..]);
            _packetOffset += take;
            _position += take;
            written += take;
        }
        return written;
    }

    private bool SkipTo(long sample)
    {
        while (_position < sample)
        {
            if (_packetOffset >= _packet.Length && !Advance()) return false;
            int take = (int)Math.Min(sample - _position, _packet.Length - _packetOffset);
            _packetOffset += take;
            _position += take;
        }
        return true;
    }

    private bool Advance()
    {
        if (NextPacket(out _)) return true;
        if (!_isSegmented || _group + SegmentsPerGroup >= _urls.Length - 1) return false;

        long resumeAt = _position;
        OpenGroup(_group + SegmentsPerGroup - 1);
        return SkipTo(resumeAt) && (_packetOffset < _packet.Length || Advance());
    }

    private bool NextPacket(out double timeSec)
    {
        _packetOffset = 0;
        do
        {
            float[]? packet = _reader.ReadPacket(out timeSec);
            _packet = packet ?? [];
            if (packet == null) return false;
        }
        while (_packet.Length == 0);
        return true;
    }

    // Only the first timestamp is used; counting samples from there avoids rounding drift
    private void StartPackets()
    {
        _position = NextPacket(out double timeSec) ? (long)Math.Round(timeSec * SampleRate) : long.MaxValue;
    }

    private void OpenGroup(int first)
    {
        _group = first;
        int last = Math.Min(first + SegmentsPerGroup, _urls.Length - 1);
        foreach (int stale in _segments.Keys.Where(i => i != 0 && (i <= first || i > last)).ToArray())
        {
            _segments.Remove(stale);
        }

        // Index 0 is the init segment, so media segment n lives at n + 1
        int[] missing = Enumerable.Range(first + 1, last - first).Prepend(0).Where(i => !_segments.ContainsKey(i)).ToArray();
        byte[][] downloaded = Task.WhenAll(missing.Select(i => _http.GetByteArrayAsync(_urls[i]))).GetAwaiter().GetResult();
        for (int i = 0; i < missing.Length; i++) _segments[missing[i]] = downloaded[i];

        var stream = new MemoryStream();
        stream.Write(_segments[0]);
        for (int i = first + 1; i <= last; i++) stream.Write(_segments[i]);
        stream.Position = 0;
        Open(stream);
    }

    private void Open(Stream stream)
    {
        Dispose();
        _stream = stream;
        _reader = new PacketReader(stream);
        SampleRate = _reader.WaveFormat.SampleRate;
        if (SampleRate <= 0) throw new InvalidDataException("Unsupported audio format.");
        StartPackets();
    }

    public void Dispose()
    {
        _reader?.Dispose();
        _stream?.Dispose();
    }

    /// <summary>NAudio's reader discards the decoder timestamps, which are the only reliable position after a seek.</summary>
    private sealed class PacketReader : StreamMediaFoundationReader
    {
        private IMFSourceReader? _source;

        public PacketReader(Stream stream) : base(stream, new MediaFoundationReaderSettings { SingleReaderObject = true })
        {
        }

        protected override IMFSourceReader CreateReader(MediaFoundationReaderSettings settings) =>
            _source = base.CreateReader(settings);

        public void SeekTo(double seconds)
        {
            PropVariant time = PropVariant.FromLong((long)(seconds * 1e7));
            IntPtr pointer = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariant>());
            try
            {
                Marshal.StructureToPtr(time, pointer, false);
                _source!.SetCurrentPosition(Guid.Empty, pointer);
            }
            finally
            {
                Marshal.FreeHGlobal(pointer);
            }
        }

        /// <summary>Next decoded packet as mono, or null at the end of the stream.</summary>
        public float[]? ReadPacket(out double timeSec)
        {
            _source!.ReadSample(MediaFoundationInterop.MF_SOURCE_READER_FIRST_AUDIO_STREAM, 0,
                out _, out MF_SOURCE_READER_FLAG flags, out ulong timestamp, out IMFSample sample);
            timeSec = timestamp * 1e-7;
            if (sample == null)
            {
                return (flags & MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_ENDOFSTREAM) != 0 ? null : [];
            }

            try
            {
                sample.ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
                try
                {
                    buffer.Lock(out IntPtr data, out _, out int length);
                    try
                    {
                        var bytes = new byte[length];
                        Marshal.Copy(data, bytes, 0, length);
                        return ToMono(bytes);
                    }
                    finally
                    {
                        buffer.Unlock();
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(buffer);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(sample);
            }
        }

        // Same downmix as the live capture: average of the front pair
        private float[] ToMono(byte[] pcm)
        {
            int channels = WaveFormat.Channels;
            int bytesPerSample = WaveFormat.BitsPerSample / 8;
            int blockAlign = channels * bytesPerSample;
            var mono = new float[pcm.Length / blockAlign];
            for (int i = 0; i < mono.Length; i++)
            {
                int offset = i * blockAlign;
                float left = ToFloat(pcm, offset);
                mono[i] = channels >= 2 ? (left + ToFloat(pcm, offset + bytesPerSample)) * 0.5f : left;
            }
            return mono;
        }

        private float ToFloat(byte[] pcm, int offset) => WaveFormat.BitsPerSample switch
        {
            16 => BitConverter.ToInt16(pcm, offset) / 32768f,
            24 => (pcm[offset] | (pcm[offset + 1] << 8) | ((sbyte)pcm[offset + 2] << 16)) / 8388608f,
            32 when WaveFormat.Encoding == WaveFormatEncoding.Pcm => BitConverter.ToInt32(pcm, offset) / 2147483648f,
            32 => BitConverter.ToSingle(pcm, offset),
            _ => throw new InvalidDataException("Unsupported sample format."),
        };
    }
}
