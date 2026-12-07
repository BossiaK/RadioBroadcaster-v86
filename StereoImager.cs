using System;

namespace RadioBroadcaster;

/// <summary>
/// Imager / poszerzacz stereo działający na sygnale Mid/Side: M = (L+R)/2 (to, co wspólne dla kanałów),
/// S = (L-R)/2 (to, co je różni). Szerokość mnoży składową S: 0 % = mono, 100 % = bez zmian, 200 % = podwójna szerokość.
/// Opcjonalnie „mono basu” usuwa składową S poniżej zadanej częstotliwości (filtr 24 dB/okt.; niskie tony zostają w środku – lepsza
/// zgodność z mono, mocniejszy bas, mniej obciążony koder). Zmiany można robić z dowolnego wątku (UI) – wątek silnika
/// płynnie dochodzi do nowych wartości (ok. 20 ms), więc nie ma trzasków przy przesuwaniu suwaka.
/// </summary>
public sealed class StereoImager
{
    public const int MinWidthPercent = 0;
    public const int MaxWidthPercent = 200;
    public static readonly int[] BassMonoFrequencies = { 80, 120, 160, 200 };

    private sealed record Params(float Width, bool BassMono, float BassHz, bool Active);

    private volatile Params _params = new(1f, false, 120f, false);   // wymiana całego obiektu = atomowa zmiana
    private volatile int _sampleRate = 44100;

    // --- stan tylko wątku silnika ---
    private float _width = 1f;       // wygładzona szerokość
    private float _bass;             // wygładzony udział „mono basu” (0..1)
    private readonly HighPass _hp1 = new();   // dwa filtry Butterwortha 2. rzędu w kaskadzie = Linkwitz-Riley 4. rzędu (24 dB/okt.)
    private readonly HighPass _hp2 = new();   // górnoprzepustowe na składowej S: to, co poniżej częstotliwości granicznej, znika
    private float _smoothCoef;
    private int _coefRate;
    private float _coefHz;
    private bool _idle = true;

    /// <summary>Częstotliwość próbkowania sygnału (44100 / 48000) – od niej zależą współczynniki filtrów.</summary>
    public int SampleRate
    {
        get => _sampleRate;
        set => _sampleRate = value > 0 ? value : 44100;
    }

    /// <summary>Czy imager cokolwiek zmienia w dźwięku (włączony i szerokość ≠ 100 % albo mono basu).</summary>
    public bool IsActive => _params.Active;

    /// <summary>Ustawia imager; przy enabled = false sygnał przechodzi bez zmian (po krótkim, płynnym wyjściu z efektu).</summary>
    public void Set(bool enabled, int widthPercent, bool bassMono, int bassHz)
    {
        float w = Math.Clamp(widthPercent, MinWidthPercent, MaxWidthPercent) / 100f;
        float hz = Math.Clamp(bassHz, 20, 500);

        if (!enabled)
        {
            _params = new Params(1f, false, hz, false);
            return;
        }

        bool active = Math.Abs(w - 1f) > 0.004f || bassMono;
        _params = new Params(w, bassMono, hz, active);
    }

    /// <summary>Przetwarza przeplecione próbki stereo (L, R, L, R…) w miejscu.</summary>
    public void Process(float[] buf, int count)
    {
        var p = _params;
        float targetBass = p.BassMono ? 1f : 0f;

        // pełna przezroczystość: cel to „bez zmian” i filtr już tam doszedł – nie ruszamy sygnału
        if (!p.Active && Math.Abs(_width - 1f) < 1e-4f && _bass < 1e-4f)
        {
            if (!_idle)
            {
                _hp1.Reset();
                _hp2.Reset();
                _width = 1f;
                _bass = 0f;
                _idle = true;
            }
            return;
        }

        _idle = false;

        int rate = _sampleRate;
        if (rate != _coefRate || p.BassHz != _coefHz)
        {
            _coefRate = rate;
            _coefHz = p.BassHz;
            _hp1.Set(rate, p.BassHz);
            _hp2.Set(rate, p.BassHz);
            _smoothCoef = (float)(1.0 - Math.Exp(-1.0 / (0.02 * rate)));   // stała czasowa ok. 20 ms
        }

        float tw = p.Width;
        for (int i = 0; i + 1 < count; i += 2)
        {
            _width += (tw - _width) * _smoothCoef;
            _bass += (targetBass - _bass) * _smoothCoef;

            float l = buf[i];
            float r = buf[i + 1];
            float m = (l + r) * 0.5f;
            float s = (l - r) * 0.5f;

            // składowa S bez basu (górnoprzepustowo) – płynnie podmieniana na pełne S zależnie od udziału „mono basu”
            float sHigh = _hp2.Process(_hp1.Process(s));
            float side = (s + _bass * (sHigh - s)) * _width;

            buf[i] = m + side;
            buf[i + 1] = m - side;
        }
    }

    /// <summary>Filtr górnoprzepustowy Butterwortha 2. rzędu (biquad, transponowana forma II) dla jednego kanału.</summary>
    private sealed class HighPass
    {
        private double _b0 = 1, _b1, _b2, _a1, _a2, _z1, _z2;

        public void Reset() => _z1 = _z2 = 0;

        public void Set(double fs, double f0)
        {
            double w0 = 2 * Math.PI * Math.Min(f0, fs * 0.45) / fs;
            double cos = Math.Cos(w0);
            double alpha = Math.Sin(w0) / (2 * Math.Sqrt(0.5));   // Q = 1/√2
            double a0 = 1 + alpha;

            _b0 = (1 + cos) / 2 / a0;
            _b1 = -(1 + cos) / a0;
            _b2 = _b0;
            _a1 = -2 * cos / a0;
            _a2 = (1 - alpha) / a0;
        }

        public float Process(float x)
        {
            double y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            return (float)y;
        }
    }
}
