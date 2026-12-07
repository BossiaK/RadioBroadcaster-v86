using System;
using System.Linq;

namespace RadioBroadcaster;

/// <summary>
/// Pięciopasmowy korektor graficzny stereo (filtry biquad wg „Audio EQ Cookbook” R. Bristow-Johnsona):
/// 60 Hz (półka niskich), 250 Hz, 1 kHz, 4 kHz (dzwony, Q = 1) i 12 kHz (półka wysokich).
/// Zmiany wzmocnień można robić z dowolnego wątku (UI) – wątek silnika przelicza współczynniki przy
/// najbliższym kawałku audio, a stan filtrów zostaje zachowany (bez trzasków przy przesuwaniu suwaka).
/// </summary>
public sealed class Equalizer
{
    public const int Bands = 5;
    public const int MaxDb = 12;
    public static readonly double[] Frequencies = { 60, 250, 1000, 4000, 12000 };
    public static readonly string[] Labels = { "60 Hz", "250 Hz", "1 kHz", "4 kHz", "12 kHz" };

    private volatile double[] _gains = new double[Bands];   // wymiana całej tablicy = atomowa zmiana
    private volatile bool _active;
    private double[]? _applied;                              // tylko wątek silnika
    private volatile int _sampleRate = 44100;
    private int _appliedRate;                                // tylko wątek silnika
    private readonly Biquad[] _filters = new Biquad[Bands];
    private readonly bool[] _on = new bool[Bands];

    public Equalizer()
    {
        for (int i = 0; i < Bands; i++) _filters[i] = new Biquad();
    }

    /// <summary>Częstotliwość próbkowania sygnału (44100 / 48000) – od niej zależą współczynniki filtrów.</summary>
    public int SampleRate
    {
        get => _sampleRate;
        set => _sampleRate = value > 0 ? value : 44100;
    }

    /// <summary>Czy korektor cokolwiek zmienia w dźwięku (włączony i któreś pasmo ≠ 0 dB).</summary>
    public bool IsActive => _active;

    /// <summary>Ustawia korektor; przy enabled = false sygnał przechodzi bez zmian.</summary>
    public void Set(bool enabled, int[] gainsDb)
    {
        var g = new double[Bands];
        if (enabled)
        {
            for (int i = 0; i < Bands && i < gainsDb.Length; i++)
                g[i] = Math.Clamp(gainsDb[i], -MaxDb, MaxDb);
        }

        _active = g.Any(x => Math.Abs(x) > 0.01);
        _gains = g;
    }

    /// <summary>Przetwarza przeplecione próbki stereo (L, R, L, R…) w miejscu.</summary>
    public void Process(float[] buf, int count)
    {
        var g = _gains;
        int rate = _sampleRate;
        if (!ReferenceEquals(g, _applied) || rate != _appliedRate)
        {
            if (rate != _appliedRate)
                foreach (var f in _filters) f.Reset();   // inna częstotliwość = stary stan filtrów nie pasuje

            Recalculate(g, rate);
            _applied = g;
            _appliedRate = rate;
        }

        if (!_active) return;

        for (int b = 0; b < Bands; b++)
        {
            if (!_on[b]) continue;
            var f = _filters[b];
            for (int i = 0; i + 1 < count; i += 2)
            {
                buf[i] = f.Process(buf[i], 0);
                buf[i + 1] = f.Process(buf[i + 1], 1);
            }
        }
    }

    private void Recalculate(double[] g, int rate)
    {
        double fs = rate;
        for (int b = 0; b < Bands; b++)
        {
            bool wasOn = _on[b];
            _on[b] = Math.Abs(g[b]) > 0.01;

            if (!_on[b])
            {
                if (wasOn) _filters[b].Reset();   // pasmo wyłączone – czyścimy stan, żeby nie ciągnął się ogon
                continue;
            }

            if (b == 0) _filters[b].SetLowShelf(fs, Frequencies[b], g[b]);
            else if (b == Bands - 1) _filters[b].SetHighShelf(fs, Frequencies[b], g[b]);
            else _filters[b].SetPeaking(fs, Frequencies[b], 1.0, g[b]);
        }
    }

    /// <summary>Filtr biquad (transponowana forma II), osobny stan dla lewego i prawego kanału.</summary>
    private sealed class Biquad
    {
        private double _b0 = 1, _b1, _b2, _a1, _a2;
        private readonly double[] _z1 = new double[2];
        private readonly double[] _z2 = new double[2];

        public void Reset()
        {
            Array.Clear(_z1);
            Array.Clear(_z2);
        }

        public float Process(float x, int ch)
        {
            double y = _b0 * x + _z1[ch];
            _z1[ch] = _b1 * x - _a1 * y + _z2[ch];
            _z2[ch] = _b2 * x - _a2 * y;
            return (float)y;
        }

        private void Set(double b0, double b1, double b2, double a0, double a1, double a2)
        {
            _b0 = b0 / a0;
            _b1 = b1 / a0;
            _b2 = b2 / a0;
            _a1 = a1 / a0;
            _a2 = a2 / a0;
        }

        public void SetPeaking(double fs, double f0, double q, double gainDb)
        {
            double A = Math.Pow(10, gainDb / 40);
            double w0 = 2 * Math.PI * f0 / fs;
            double cos = Math.Cos(w0);
            double alpha = Math.Sin(w0) / (2 * q);

            Set(1 + alpha * A, -2 * cos, 1 - alpha * A,
                1 + alpha / A, -2 * cos, 1 - alpha / A);
        }

        public void SetLowShelf(double fs, double f0, double gainDb)
        {
            double A = Math.Pow(10, gainDb / 40);
            double w0 = 2 * Math.PI * f0 / fs;
            double cos = Math.Cos(w0);
            double alpha = Math.Sin(w0) / 2 * Math.Sqrt(2);   // nachylenie półki S = 1
            double k = 2 * Math.Sqrt(A) * alpha;

            Set(A * ((A + 1) - (A - 1) * cos + k),
                2 * A * ((A - 1) - (A + 1) * cos),
                A * ((A + 1) - (A - 1) * cos - k),
                (A + 1) + (A - 1) * cos + k,
                -2 * ((A - 1) + (A + 1) * cos),
                (A + 1) + (A - 1) * cos - k);
        }

        public void SetHighShelf(double fs, double f0, double gainDb)
        {
            double A = Math.Pow(10, gainDb / 40);
            double w0 = 2 * Math.PI * f0 / fs;
            double cos = Math.Cos(w0);
            double alpha = Math.Sin(w0) / 2 * Math.Sqrt(2);
            double k = 2 * Math.Sqrt(A) * alpha;

            Set(A * ((A + 1) + (A - 1) * cos + k),
                -2 * A * ((A - 1) + (A + 1) * cos),
                A * ((A + 1) + (A - 1) * cos - k),
                (A + 1) - (A - 1) * cos + k,
                2 * ((A - 1) - (A + 1) * cos),
                (A + 1) - (A - 1) * cos - k);
        }
    }
}
