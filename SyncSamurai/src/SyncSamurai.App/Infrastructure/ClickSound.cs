using System.IO;
using System.Media;

namespace SyncSamurai.App.Infrastructure;

/// <summary>A short, soft "click" for the About / donation buttons. Made in memory, so there's no sound file to ship.</summary>
public static class ClickSound
{
    private static readonly byte[] Wav = Build();

    public static void Play()
    {
        try { new SoundPlayer(new MemoryStream(Wav)).Play(); } // asynchronous; never blocks the UI
        catch { /* no sound device: stay quiet */ }
    }

    private static byte[] Build()
    {
        const int rate = 44100;
        int samples = rate * 35 / 1000; // 35 ms
        var data = new short[samples];
        var rnd = new Random(7);
        for (int i = 0; i < samples; i++)
        {
            double t = (double)i / rate;
            double env = Math.Exp(-t * 180);                      // fast decay
            double tone = Math.Sin(2 * Math.PI * 1900 * t) * 0.6;  // the "tick"
            double noise = (rnd.NextDouble() * 2 - 1) * 0.4 * Math.Exp(-t * 400);
            data[i] = (short)(Math.Clamp((tone + noise) * env, -1, 1) * short.MaxValue * 0.35);
        }
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        int bytes = samples * 2;
        w.Write("RIFF"u8.ToArray()); w.Write(36 + bytes); w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8.ToArray()); w.Write(bytes);
        foreach (short s in data) w.Write(s);
        w.Flush();
        return ms.ToArray();
    }
}
