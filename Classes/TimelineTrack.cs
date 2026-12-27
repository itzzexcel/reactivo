using System.Runtime.InteropServices;
using System.Text.Json;

namespace reactivo.Classes;

/// <summary>
/// Runs the live analysis over requested stretches of a track ahead of playback.
/// Frame i covers samples [i * hop, i * hop + window). Stretches that follow each other continue seamlessly;
/// any other start is a jump, and the audio in between is never analysed.
/// </summary>
internal sealed class TimelineTrack : IDisposable
{
    /// <summary>energy, bassAverage, bassMagnitude, bassFrequency, trebleAverage, trebleMagnitude, bpm, kick</summary>
    public const int FieldsPerFrame = 8;
    private const int BpmField = 6;
    // Frames discarded after a jump, while the decoder and the frame-to-frame differences settle
    private const int PrerollFrames = 8;

    private readonly string _trackId;
    private readonly TrackAudio _audio;
    private readonly SpectrumAnalyzer _analyzer = new();
    private readonly float[] _window = new float[SpectrumAnalyzer.WindowSize];
    private bool _windowPrimed;
    private long _nextFrame = -1;

    public TimelineTrack(string trackId, TrackAudio audio)
    {
        _trackId = trackId;
        _audio = audio;
    }

    /// <summary>
    /// Returns a WebSocket binary message: uint32 LE header length, UTF-8 JSON header (space padded to
    /// 4 bytes), then frames * fields little-endian float32 values.
    /// </summary>
    public byte[] Analyze(double fromSec, double seconds, CancellationToken ct)
    {
        double framesPerSec = _audio.SampleRate / (double)SpectrumAnalyzer.HopSize;
        // The epsilon keeps a start computed from a frame index on that same frame
        long start = (long)Math.Floor(Math.Max(0, fromSec) * framesPerSec + 0.001);
        int count = (int)Math.Ceiling(seconds * framesPerSec);

        var values = new List<float>(count * FieldsPerFrame);
        bool ended = false;
        try
        {
            if (start != _nextFrame) ended = !JumpTo(Math.Max(0, start - PrerollFrames));

            while (!ended && _nextFrame < start + count)
            {
                ct.ThrowIfCancellationRequested();
                if (!FillWindow())
                {
                    ended = true;
                    break;
                }
                SpectrumFrame frame = _analyzer.Analyze(_window, _audio.SampleRate);
                if (_nextFrame++ < start) continue;

                values.Add(frame.Energy);
                values.Add(frame.BassAverage);
                values.Add(frame.BassMagnitude);
                values.Add(frame.BassFrequency);
                values.Add(frame.TrebleAverage);
                values.Add(frame.TrebleMagnitude);
                values.Add(_analyzer.CurrentBpm);
                values.Add(frame.Kick);
            }
        }
        catch
        {
            _nextFrame = -1;
            throw;
        }
        if (ended) _nextFrame = -1;

        Span<float> data = CollectionsMarshal.AsSpan(values);
        BackfillLeadingBpm(data);
        return BuildMessage(start, ended, data);
    }

    private bool JumpTo(long frame)
    {
        _analyzer.Reset();
        _windowPrimed = false;
        _nextFrame = frame;
        return _audio.Seek(frame * SpectrumAnalyzer.HopSize);
    }

    private bool FillWindow()
    {
        int kept = _windowPrimed ? SpectrumAnalyzer.WindowSize - SpectrumAnalyzer.HopSize : 0;
        if (kept > 0) Array.Copy(_window, SpectrumAnalyzer.HopSize, _window, 0, kept);
        _windowPrimed = true;
        Span<float> rest = _window.AsSpan(kept);
        return _audio.Read(rest) == rest.Length;
    }

    // The tempo estimate needs a few seconds to lock; the result is known here, so the first frames can use it too
    private static void BackfillLeadingBpm(Span<float> data)
    {
        for (int i = BpmField; i < data.Length; i += FieldsPerFrame)
        {
            if (data[i] <= 0f) continue;
            for (int j = BpmField; j < i; j += FieldsPerFrame) data[j] = data[i];
            return;
        }
    }

    private byte[] BuildMessage(long start, bool ended, ReadOnlySpan<float> data)
    {
        byte[] header = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "timeline",
            trackId = _trackId,
            sampleRate = _audio.SampleRate,
            hop = SpectrumAnalyzer.HopSize,
            window = SpectrumAnalyzer.WindowSize,
            fields = FieldsPerFrame,
            start,
            frames = data.Length / FieldsPerFrame,
            ended,
        });
        int paddedLength = (header.Length + 3) & ~3;

        ReadOnlySpan<byte> payload = MemoryMarshal.AsBytes(data);
        var message = new byte[4 + paddedLength + payload.Length];
        BitConverter.TryWriteBytes(message.AsSpan(0, 4), paddedLength);
        header.CopyTo(message, 4);
        message.AsSpan(4 + header.Length, paddedLength - header.Length).Fill((byte)' ');
        payload.CopyTo(message.AsSpan(4 + paddedLength));
        return message;
    }

    public void Dispose() => _audio.Dispose();
}
