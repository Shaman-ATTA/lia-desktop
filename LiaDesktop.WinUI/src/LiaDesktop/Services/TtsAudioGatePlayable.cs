namespace LiaDesktop.Services;

/// <summary>Production playable check — decoded + RMS via <see cref="TtsAudioGate"/>.</summary>
public sealed class TtsAudioGatePlayable : ITtsPlayableCheck
{
    public bool IsPlayable(string? path) =>
        TtsAudioGate.TryValidate(path, out _, out _, out _);
}
