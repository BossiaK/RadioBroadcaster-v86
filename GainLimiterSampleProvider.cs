using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using NAudio.Wave;

namespace RadioBroadcaster;

/// <summary>Stałe wzmocnienie/tłumienie utworu + prosty limiter szczytów (stereo).</summary>
public sealed class GainLimiterSampleProvider : ISampleProvider
{
    private const float Ceiling = 0.94f;   // ok. -0.5 dBFS

    private readonly ISampleProvider _source;
    private readonly float _gain;
    private readonly bool _limit;
    private readonly float _attack;
    private readonly float _release;
    private float _env = 1f;

    public GainLimiterSampleProvider(ISampleProvider source, float gain, bool limiter)
    {
        _source = source;
        _gain = gain;
        _limit = limiter;
        _attack = (float)(1.0 - Math.Exp(-1.0 / (0.001 * source.WaveFormat.SampleRate)));   // ~1 ms
        _release = (float)(1.0 - Math.Exp(-1.0 / (0.2 * source.WaveFormat.SampleRate)));    // ~200 ms
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        int n = _source.Read(buffer, offset, count);

        for (int i = 0; i + 1 < n; i += 2)
        {
            float l = buffer[offset + i] * _gain;
            float r = buffer[offset + i + 1] * _gain;

            if (_limit)
            {
                float peak = Math.Max(Math.Abs(l), Math.Abs(r));
                float target = peak > Ceiling ? Ceiling / peak : 1f;

                _env += (target - _env) * (target < _env ? _attack : _release);

                float g = Math.Min(_env, target);   // gwarancja: szczyt nie przekroczy sufitu
                l *= g;
                r *= g;
            }

            buffer[offset + i] = l;
            buffer[offset + i + 1] = r;
        }

        return n;
    }
}
