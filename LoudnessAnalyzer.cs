using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using System.Text.Json;
using NAudio.Wave;

namespace RadioBroadcaster;

/// <summary>
/// Pomiar głośności zintegrowanej (LUFS) wg ITU-R BS.1770 (K-weighting + bramkowanie -70 LUFS / -10 LU).
/// Dla szybkości mierzy najwyżej pierwsze 4 minuty utworu. Wyniki są cache'owane na dysku.
/// </summary>
public static class LoudnessAnalyzer
{
    private const int MaxSeconds = 240;
    private const string KeyVersion = "v1";

    private static readonly object Gate = new();
    private static Dictionary<string, double>? _cache;

    private static string CachePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RadioBroadcaster", "loudness.json");

    public static double? GetLoudness(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            string key = $"{KeyVersion}|{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";

            lock (Gate)
            {
                EnsureLoaded();
                if (_cache!.TryGetValue(key, out double cached)) return cached;
            }

            double? lufs = Measure(path);

            if (lufs != null)
            {
                lock (Gate)
                {
                    EnsureLoaded();
                    _cache![key] = lufs.Value;
                    SaveUnlocked();
                }
            }
            return lufs;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Po zmianie samych tagów (dźwięk bez zmian) zmienia się rozmiar / data pliku, więc klucz cache przestaje pasować.
    /// Przenosi zapamiętany wynik pod nowy klucz, żeby nie mierzyć utworu drugi raz.
    /// </summary>
    public static void CarryOver(string path, long oldLength, long oldWriteUtcTicks)
    {
        try
        {
            var fi = new FileInfo(path);
            string oldKey = $"{KeyVersion}|{path}|{oldLength}|{oldWriteUtcTicks}";
            string newKey = $"{KeyVersion}|{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            if (oldKey == newKey) return;

            lock (Gate)
            {
                EnsureLoaded();
                if (_cache!.TryGetValue(oldKey, out double v))
                {
                    _cache[newKey] = v;
                    SaveUnlocked();
                }
            }
        }
        catch { }
    }

    private static void EnsureLoaded()
    {
        if (_cache != null) return;
        try
        {
            if (File.Exists(CachePath))
                _cache = JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(CachePath));
        }
        catch { }
        _cache ??= new Dictionary<string, double>();
    }

    private static void SaveUnlocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            File.WriteAllText(CachePath, JsonSerializer.Serialize(_cache));
        }
        catch { }
    }

    // ------------------------------------------------------------------

    private sealed class Biquad
    {
        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _z1, _z2;

        public Biquad(double b0, double b1, double b2, double a1, double a2)
        {
            _b0 = b0; _b1 = b1; _b2 = b2; _a1 = a1; _a2 = a2;
        }

        public double Process(double x)
        {
            double y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            return y;
        }
    }

    private static Biquad HighShelf(double fs)
    {
        const double f0 = 1681.974450955533, g = 3.999843853973347, q = 0.7071752369554196;
        double k = Math.Tan(Math.PI * f0 / fs);
        double vh = Math.Pow(10.0, g / 20.0);
        double vb = Math.Pow(vh, 0.4996667741545416);
        double a0 = 1.0 + k / q + k * k;
        return new Biquad(
            (vh + vb * k / q + k * k) / a0,
            2.0 * (k * k - vh) / a0,
            (vh - vb * k / q + k * k) / a0,
            2.0 * (k * k - 1.0) / a0,
            (1.0 - k / q + k * k) / a0);
    }

    private static Biquad HighPass(double fs)
    {
        const double f0 = 38.13547087602444, q = 0.5003270373238773;
        double k = Math.Tan(Math.PI * f0 / fs);
        double a0 = 1.0 + k / q + k * k;
        return new Biquad(1.0, -2.0, 1.0, 2.0 * (k * k - 1.0) / a0, (1.0 - k / q + k * k) / a0);
    }

    private static double? Measure(string path)
    {
        const int fs = AudioSource.AnalysisRate;
        int stepFrames = fs / 10;                 // krok 100 ms
        long maxFrames = (long)fs * MaxSeconds;

        var shelfL = HighShelf(fs); var hpL = HighPass(fs);
        var shelfR = HighShelf(fs); var hpR = HighPass(fs);

        var steps = new List<double>();           // energia (L+R) w każdym kroku 100 ms
        var buf = new float[stepFrames * 2];

        double sumL = 0, sumR = 0;
        int framesInStep = 0;
        long totalFrames = 0;

        ISampleProvider sp = AudioSource.Open(path, out var reader, fs);
        using (reader)
        {
            while (totalFrames < maxFrames)
            {
                int n = sp.Read(buf, 0, buf.Length);
                if (n <= 1) break;

                for (int i = 0; i + 1 < n; i += 2)
                {
                    double l = hpL.Process(shelfL.Process(buf[i]));
                    double r = hpR.Process(shelfR.Process(buf[i + 1]));
                    sumL += l * l;
                    sumR += r * r;
                    framesInStep++;
                    totalFrames++;

                    if (framesInStep == stepFrames)
                    {
                        steps.Add((sumL + sumR) / stepFrames);
                        sumL = 0; sumR = 0; framesInStep = 0;
                    }
                }
            }
        }

        // bloki 400 ms (4 kroki, przesuwane co 100 ms)
        var blocks = new List<double>();
        for (int i = 3; i < steps.Count; i++)
            blocks.Add((steps[i] + steps[i - 1] + steps[i - 2] + steps[i - 3]) / 4.0);

        if (blocks.Count == 0)
        {
            if (steps.Count == 0) return null;
            blocks.Add(steps.Average());
        }

        // bramka bezwzględna: -70 LUFS
        double absThreshold = Math.Pow(10.0, (-70.0 + 0.691) / 10.0);
        var gated = blocks.Where(e => e > absThreshold).ToList();
        if (gated.Count == 0) return null;

        // bramka względna: -10 LU poniżej średniej
        double relThreshold = gated.Average() * 0.1;
        var gated2 = gated.Where(e => e > relThreshold).ToList();
        if (gated2.Count == 0) gated2 = gated;

        return -0.691 + 10.0 * Math.Log10(gated2.Average());
    }
}
