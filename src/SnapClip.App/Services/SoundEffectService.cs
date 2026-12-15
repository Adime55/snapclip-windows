using System.IO;
using System.Media;
using SnapClip.Core.Settings;

namespace SnapClip.App.Services;

public enum SnapSoundEffect
{
    ScreenshotCopy,
    Copy,
    Paste,
    SaveOrOcr,
    Pin
}

/// <summary>
/// 零外部依赖内存合成清脆短音效（Apple 风格极轻 Pop / Tink / Glass / Shutter，0ms 响应）
/// </summary>
public sealed class SoundEffectService
{
    private readonly AppSettingsStore _settings;
    private readonly Dictionary<SnapSoundEffect, byte[]> _wavBuffers = new();

    public SoundEffectService(AppSettingsStore settings)
    {
        _settings = settings;
        _wavBuffers[SnapSoundEffect.ScreenshotCopy] = SynthesizeChime(new[] { (880.0, 0.045, 0.22), (1320.0, 0.065, 0.18) });
        _wavBuffers[SnapSoundEffect.Copy] = SynthesizeChime(new[] { (760.0, 0.05, 0.20) });
        _wavBuffers[SnapSoundEffect.Paste] = SynthesizeChime(new[] { (1046.0, 0.045, 0.16) });
        _wavBuffers[SnapSoundEffect.SaveOrOcr] = SynthesizeChime(new[] { (660.0, 0.05, 0.16), (990.0, 0.09, 0.18) });
        _wavBuffers[SnapSoundEffect.Pin] = SynthesizeChime(new[] { (620.0, 0.05, 0.18) });
    }

    public void Play(SnapSoundEffect effect)
    {
        if (!_settings.Current.SoundEffectsEnabled) return;
        if (!_wavBuffers.TryGetValue(effect, out var bytes)) return;
        Task.Run(() =>
        {
            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                using var player = new SoundPlayer(ms);
                player.PlaySync();
            }
            catch { }
        });
    }

    private static byte[] SynthesizeChime((double FreqHz, double DurationSec, double Amplitude)[] notes)
    {
        const int sampleRate = 22050;
        var samples = new List<short>();
        foreach (var (freq, dur, amp) in notes)
        {
            int count = (int)(sampleRate * dur);
            for (int i = 0; i < count; i++)
            {
                double t = (double)i / sampleRate;
                double env = Math.Sin(Math.PI * i / count) * Math.Exp(-3.5 * i / count);
                double wave = Math.Sin(2.0 * Math.PI * freq * t) * 0.78 + Math.Sin(4.0 * Math.PI * freq * t) * 0.22;
                short val = (short)Math.Clamp(wave * env * amp * short.MaxValue, short.MinValue, short.MaxValue);
                samples.Add(val);
            }
        }

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        int dataLen = samples.Count * 2;
        bw.Write("RIFF"u8);
        bw.Write(36 + dataLen);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataLen);
        foreach (var s in samples) bw.Write(s);
        bw.Flush();
        return ms.ToArray();
    }
}
