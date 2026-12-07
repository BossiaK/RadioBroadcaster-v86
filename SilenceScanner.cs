using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading.Tasks;

using NAudio.Wave;

namespace RadioBroadcaster;

/// <summary>Wynik skanowania ciszy: gdzie w pliku zaczyna się pierwszy dźwięk i gdzie kończy ostatni.</summary>
/// <param name="LeadEnd">Pozycja początku pierwszego dźwięku (czyli długość ciszy na początku).</param>
/// <param name="SoundEnd">Pozycja końca ostatniego dźwięku (po niej do końca pliku jest cisza).</param>
/// <param name="Total">Długość pliku wg dekodera (0 = nieznana).</param>
/// <param name="LeadThresholdDb">Próg (dBFS) użyty do wykrycia początku dźwięku.</param>
/// <param name="TailThresholdDb">Próg (dBFS) użyty do wykrycia końca dźwięku.</param>
public sealed record SilenceInfo(TimeSpan LeadEnd, TimeSpan SoundEnd, TimeSpan Total,
    double LeadThresholdDb = 0, double TailThresholdDb = 0);

/// <summary>
/// Wyszukuje ciszę na początku i na końcu pliku (próg w dBFS względem sygnału z pliku). Skan odbywa się w tle,
/// z wyprzedzeniem (razem z pomiarem głośności następnego utworu), a wynik jest zapamiętywany na czas działania programu.
/// Koniec pliku sprawdzamy od tyłu, oknami po 30 s, więc nie trzeba dekodować całego utworu.
/// </summary>
public static class SilenceScanner
{
    /// <summary>Znacznik „próg automatyczny” zamiast progu w dB (0 dB nie jest sensownym progiem ciszy).</summary>
    public const int AutoThreshold = 0;

    private static readonly ConcurrentDictionary<string, Task<SilenceInfo?>> Cache = new();
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxLeadScan = TimeSpan.FromMinutes(5);

    private static string Key(string path, int thresholdDb)
    {
        try
        {
            var fi = new FileInfo(path);
            return $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{thresholdDb}";
        }
        catch
        {
            return $"{path}|{thresholdDb}";
        }
    }

    private static Task<SilenceInfo?> GetTask(string path, int thresholdDb)
    {
        if (Cache.Count > 2000) Cache.Clear();
        return Cache.GetOrAdd(Key(path, thresholdDb), _ => Task.Run(() => Scan(path, thresholdDb)));
    }

    /// <summary>Uruchamia skan w tle (jeśli jeszcze go nie ma).</summary>
    public static void Warm(string path, int thresholdDb) => GetTask(path, thresholdDb);

    /// <summary>Czy wynik skanu jest już gotowy (nie blokuje).</summary>
    public static bool IsReady(string path, int thresholdDb) =>
        Cache.TryGetValue(Key(path, thresholdDb), out var t) && t.IsCompleted;

    /// <summary>Zwraca wynik skanu; czeka na niego najwyżej <paramref name="waitMs"/> ms (0 = nie czeka). Null = brak wyniku.</summary>
    public static SilenceInfo? Get(string path, int thresholdDb, int waitMs)
    {
        var t = GetTask(path, thresholdDb);
        try
        {
            if (!t.IsCompleted && (waitMs <= 0 || !t.Wait(waitMs))) return null;
            return t.Result;
        }
        catch
        {
            return null;
        }
    }

    private static SilenceInfo? Scan(string path, int thresholdDb)
    {
        try
        {
            using var reader = AudioSource.OpenReader(path);
            var sp = reader.ToSampleProvider();
            int ch = Math.Max(1, sp.WaveFormat.Channels);
            int block = Math.Max(ch, sp.WaveFormat.SampleRate * ch / 20);   // ok. 50 ms
            block -= block % ch;
            var buf = new float[block];
            TimeSpan total = reader.TotalTime;

            double leadDb = thresholdDb, tailDb = thresholdDb;
            if (thresholdDb == AutoThreshold)
            {
                try { (leadDb, tailDb) = AutoThresholds(reader, sp, buf, total); }
                catch { leadDb = tailDb = -50; }
                reader.CurrentTime = TimeSpan.Zero;
            }
            float thr = (float)Math.Pow(10.0, leadDb / 20.0);
            float thrTail = (float)Math.Pow(10.0, tailDb / 20.0);

            // początek: pierwsza porcja z dźwiękiem
            TimeSpan leadEnd = TimeSpan.Zero;
            bool found = false;
            while (reader.CurrentTime < MaxLeadScan)
            {
                var pos = reader.CurrentTime;
                int n = sp.Read(buf, 0, block);
                if (n <= 0) break;
                if (IsSound(buf, n, thr))
                {
                    leadEnd = pos;
                    found = true;
                    break;
                }
            }
            if (!found) return null;   // cały plik (lub pierwsze minuty) cichy – nie przycinamy

            // koniec: od tyłu, oknami po 30 s, aż trafimy na dźwięk
            TimeSpan soundEnd = total;
            if (total > TimeSpan.Zero)
            {
                try { soundEnd = FindSoundEnd(reader, sp, buf, thrTail, total, leadEnd) ?? total; }
                catch { soundEnd = total; }
            }

            return new SilenceInfo(leadEnd, soundEnd, total, leadDb, tailDb);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Automatyczny dobór progu ciszy dla pliku (osobno początek i koniec):
    /// 1) mierzymy poziom „głośnych” fragmentów (90. percentyl RMS z kilku próbek rozłożonych po utworze) – bazowy próg to ok. 42 dB poniżej niego
    ///    (w zakresie −70…−42 dB), więc cichy i głośny utwór dostają różny próg;
    /// 2) jeśli początek (lub koniec) pliku to równy, cichy szum tła (rozrzut poziomu &lt; 6 dB i dużo ciszej niż utwór), próg tej strony
    ///    podnosimy o 6 dB ponad szum (najwyżej do −45 dB) – dzięki temu szum nie udaje dźwięku, a cichy, zmienny wstęp nie jest ucinany.
    /// </summary>
    private static (double lead, double tail) AutoThresholds(MediaFoundationReader reader, ISampleProvider sp, float[] buf, TimeSpan total)
    {
        const double Floor = -120;
        double ToDb(double rms) => rms < 1e-6 ? Floor : 20.0 * Math.Log10(rms);

        List<double> ReadLevels(TimeSpan from, TimeSpan length)
        {
            var list = new List<double>();
            if (from < TimeSpan.Zero) from = TimeSpan.Zero;
            reader.CurrentTime = from;
            var end = from + length;
            while (reader.CurrentTime < end)
            {
                int n = sp.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                double sum = 0;
                for (int i = 0; i < n; i++) sum += (double)buf[i] * buf[i];
                list.Add(ToDb(Math.Sqrt(sum / n)));
            }
            return list;
        }

        double Percentile(List<double> values, double p)
        {
            if (values.Count == 0) return Floor;
            var sorted = values.OrderBy(v => v).ToList();
            int idx = (int)Math.Clamp(Math.Round(p * (sorted.Count - 1)), 0, sorted.Count - 1);
            return sorted[idx];
        }

        // 1) poziom głośnych fragmentów
        var levels = new List<double>();
        if (total > TimeSpan.FromSeconds(12))
        {
            const int windows = 8;
            var win = TimeSpan.FromSeconds(1.5);
            for (int k = 0; k < windows; k++)
            {
                var pos = TimeSpan.FromSeconds(total.TotalSeconds * (0.1 + 0.8 * k / (windows - 1)));
                if (pos + win > total) pos = total - win;
                levels.AddRange(ReadLevels(pos, win));
            }
        }
        else
        {
            levels.AddRange(ReadLevels(TimeSpan.Zero, total > TimeSpan.Zero ? total : TimeSpan.FromSeconds(30)));
        }

        double loud = Percentile(levels, 0.9);
        double baseDb = Math.Clamp(loud - 42.0, -70.0, -42.0);

        // 2) szum tła na początku i końcu
        double Side(TimeSpan from)
        {
            var side = ReadLevels(from, TimeSpan.FromSeconds(2));
            if (side.Count < 10) return baseDb;
            double low = Percentile(side, 0.0);
            double high = Percentile(side, 0.8);
            bool stationary = high - low < 6.0;
            if (stationary && high < loud - 30.0 && high > Floor + 1)
                return Math.Min(-45.0, Math.Max(baseDb, high + 6.0));
            return baseDb;
        }

        double lead = Side(TimeSpan.Zero);
        double tail = total > TimeSpan.FromSeconds(6) ? Side(total - TimeSpan.FromSeconds(2)) : baseDb;
        return (lead, tail);
    }

    private static TimeSpan? FindSoundEnd(MediaFoundationReader reader, ISampleProvider sp, float[] buf, float thr,
        TimeSpan total, TimeSpan leadEnd)
    {
        TimeSpan checkedFrom = total;   // wszystko od tej pozycji do końca jest już sprawdzone
        bool firstWindow = true;

        while (checkedFrom > leadEnd)
        {
            TimeSpan from = checkedFrom - Window;
            if (from < leadEnd) from = leadEnd;

            reader.CurrentTime = from;
            TimeSpan last = TimeSpan.MinValue;
            while (true)
            {
                int n = sp.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                var after = reader.CurrentTime;
                if (IsSound(buf, n, thr)) last = after;   // pozycja PO bloku = koniec dźwięku w tym bloku
                if (!firstWindow && after >= checkedFrom) break;
            }

            if (last != TimeSpan.MinValue) return last;

            checkedFrom = from;
            firstWindow = false;
        }

        return null;
    }

    /// <summary>
    /// Blok (ok. 50 ms) uznajemy za dźwięk, gdy jego wartość skuteczna (RMS) przekracza próg. Pojedynczy trzask albo szum
    /// na początku/końcu pliku (typowe w nagraniach z winyli i kiepskich ripach) nie blokuje już przycinania ciszy.
    /// </summary>
    private static bool IsSound(float[] buf, int count, float thr)
    {
        if (count <= 0) return false;
        double sum = 0;
        for (int i = 0; i < count; i++)
            sum += (double)buf[i] * buf[i];
        return Math.Sqrt(sum / count) > thr;
    }
}
