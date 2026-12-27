using NAudio.Dsp;

namespace reactivo.Classes;

/// <summary>Band levels of one FFT window. Magnitudes are already normalized by the FFT size.</summary>
public readonly record struct SpectrumFrame(
    float Energy,
    float BassAverage,
    float BassMagnitude,
    float BassFrequency,
    float TrebleAverage,
    float TrebleMagnitude,
    float TrebleFrequency,
    float Kick
);

/// <summary>
/// FFT band analysis shared by the live WASAPI path and the offline track timeline,
/// so both feed the visualiser with identical numbers. Not thread-safe: use one instance per stream.
/// </summary>
internal sealed class SpectrumAnalyzer
{
    public const int WindowSize = 2048;
    public const int HopSize = 1024; // 50% overlap: ~21.3ms update interval, pure 23.4Hz bass resolution

    // Thresholds & Frequency ranges (Hz)
    private const int BassMaxFreq = 220;
    private const int TrebleMinFreq = 4000;
    private const int KickMinFreq = 35;
    private const int KickMaxFreq = 150;

    private static readonly int FftLength = (int)Math.Log2(WindowSize);
    private static readonly float[] HammingWindow = BuildHammingWindow();

    private readonly Complex[] _fftBuffer = new Complex[WindowSize];
    private readonly BPMDetect _beatDetector = new();
    private readonly float[] _previousKickLevels = new float[WindowSize / 2];
    private bool _hasPreviousKick;

    public float CurrentBpm => _beatDetector.GetCurrentBPM();

    public void Reset()
    {
        _beatDetector.Reset();
        _hasPreviousKick = false;
    }

    // Precompute Hamming window coefficients once (eliminates 2048 Math.Cos calls per frame)
    private static float[] BuildHammingWindow()
    {
        var window = new float[WindowSize];
        for (int i = 0; i < WindowSize; i++)
        {
            window[i] = (float)(0.54 - 0.46 * Math.Cos(2.0 * Math.PI * i / (WindowSize - 1)));
        }
        return window;
    }

    public SpectrumFrame Analyze(float[] samples, int sampleRate)
    {
        float energySum = 0f;
        for (int i = 0; i < WindowSize; i++)
        {
            float s = samples[i];
            energySum += s * s;
            _fftBuffer[i].X = s * HammingWindow[i];
            _fftBuffer[i].Y = 0f;
        }
        float energy = (float)Math.Sqrt(energySum / WindowSize);
        if (!float.IsFinite(energy)) energy = 0f;

        // Perform FFT first so both spectral-flux BPM estimation and band analysis share the transformed buffer
        FastFourierTransform.FFT(true, FftLength, _fftBuffer);

        int safeRate = sampleRate > 0 ? sampleRate : 48000;

        // Spectral-flux autocorrelation BPM detection
        _beatDetector.ProcessFrame(_fftBuffer, safeRate, WindowSize, HopSize, energy);

        float binWidth = (float)safeRate / WindowSize;

        int minBassBin = Math.Max(1, (int)(20 / binWidth));
        int maxBassBin = Math.Min(WindowSize / 2 - 1, (int)(BassMaxFreq / binWidth));

        int minTrebleBin = Math.Max(1, (int)(TrebleMinFreq / binWidth));
        int maxTrebleBin = Math.Min(WindowSize / 2 - 1, (int)(20000 / binWidth));

        float bassSqSum = 0f;
        float trebleSum = 0f;
        int bassCount = 0;
        int trebleCount = 0;
        float maxBassFreq = 0f;
        float maxTrebleFreq = 0f;
        float maxBassMag = 0f;
        float maxTrebleMag = 0f;

        // NAudio.Dsp.FastFourierTransform.FFT(true, ...) already normalizes bins by 1/WindowSize
        for (int i = minBassBin; i <= maxBassBin; i++)
        {
            float mag = Magnitude(i);
            if (!float.IsFinite(mag)) continue;
            bassSqSum += mag * mag;
            bassCount++;
            if (mag > maxBassMag)
            {
                maxBassMag = mag;
                maxBassFreq = i * binWidth;
            }
        }

        for (int i = minTrebleBin; i <= maxTrebleBin; i++)
        {
            float mag = Magnitude(i);
            if (!float.IsFinite(mag)) continue;
            trebleSum += mag;
            trebleCount++;
            if (mag > maxTrebleMag)
            {
                maxTrebleMag = mag;
                maxTrebleFreq = i * binWidth;
            }
        }

        float bassAverage = bassCount > 0 ? (float)Math.Sqrt(bassSqSum / bassCount) : 0f;
        float trebleAverage = trebleCount > 0 ? trebleSum / trebleCount : 0f;

        return new SpectrumFrame(
            energy,
            float.IsFinite(bassAverage) ? bassAverage : 0f,
            maxBassMag,
            maxBassFreq,
            float.IsFinite(trebleAverage) ? trebleAverage : 0f,
            maxTrebleMag,
            maxTrebleFreq,
            MeasureKick(binWidth)
        );
    }

    /// <summary>
    /// How sharply the kick drum range rose since the previous frame. Held bass notes score near zero however
    /// loud they are, which tells a hit apart from a bassline.
    /// </summary>
    private float MeasureKick(float binWidth)
    {
        int first = Math.Max(1, (int)Math.Round(KickMinFreq / binWidth));
        int last = Math.Clamp((int)Math.Round(KickMaxFreq / binWidth), first, WindowSize / 2 - 1);
        float rise = 0f;
        for (int bin = first; bin <= last; bin++)
        {
            float magnitude = Magnitude(bin);
            float level = float.IsFinite(magnitude) ? MathF.Log(1f + 100f * magnitude) : 0f;
            rise += MathF.Max(0f, level - _previousKickLevels[bin]);
            _previousKickLevels[bin] = level;
        }
        bool comparable = _hasPreviousKick;
        _hasPreviousKick = true;
        return comparable ? rise / (last - first + 1) : 0f;
    }

    private float Magnitude(int bin)
    {
        float re = _fftBuffer[bin].X;
        float im = _fftBuffer[bin].Y;
        return (float)Math.Sqrt(re * re + im * im);
    }
}
