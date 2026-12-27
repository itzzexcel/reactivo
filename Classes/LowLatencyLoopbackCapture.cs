using NAudio.CoreAudioApi;

namespace reactivo.Classes;

/// <summary>
/// WasapiLoopbackCapture always uses a 100ms buffer, which NAudio polls every 50ms: analysis frames arrive
/// late and in bursts. A shorter buffer keeps the live fallback close to real time.
/// </summary>
public sealed class LowLatencyLoopbackCapture : WasapiCapture
{
    private const int BufferMs = 30;

    public LowLatencyLoopbackCapture(MMDevice device) : base(device, useEventSync: false, BufferMs)
    {
    }

    protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
        AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
}
