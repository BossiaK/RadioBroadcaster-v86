using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace RadioBroadcaster;

/// <summary>
/// Podręczna pamięć tagów i parametrów plików (wykonawca, tytuł, czas, bitrate…) na dysku: %AppData%\RadioBroadcaster\tracks.json.
/// Klucz = ścieżka + rozmiar + data modyfikacji pliku, więc zmiana pliku (także edycja tagów) unieważnia wpis.
/// Dzięki temu wczytywanie playlist nie musi otwierać każdego pliku – wystarczy jedno szybkie odpytanie systemu plików.
/// </summary>
internal static class TrackMetaCache
{
    private const string KeyVersion = "v1";

    public sealed class Entry
    {
        public string Artist { get; set; } = "";
        public string Title { get; set; } = "";
        public long DurationMs { get; set; }
        public int BitrateKbps { get; set; }
        public int SampleRateHz { get; set; }
        public string Codec { get; set; } = "";
    }

    private static readonly object Gate = new();
    private static Dictionary<string, Entry>? _cache;
    private static readonly HashSet<string> Touched = new();
    private static bool _dirty;

    private static string CachePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RadioBroadcaster", "tracks.json");

    private static string Key(string path, long length, long writeUtcTicks) =>
        $"{KeyVersion}|{path}|{length}|{writeUtcTicks}";

    private static void EnsureLoaded()
    {
        if (_cache != null) return;
        try
        {
            if (File.Exists(CachePath))
                _cache = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(CachePath));
        }
        catch { }
        _cache ??= new Dictionary<string, Entry>();
    }

    public static bool TryGet(string path, long length, long writeUtcTicks, out Entry entry)
    {
        lock (Gate)
        {
            EnsureLoaded();
            var key = Key(path, length, writeUtcTicks);
            if (_cache!.TryGetValue(key, out var e))
            {
                Touched.Add(key);
                entry = e;
                return true;
            }
        }
        entry = null!;
        return false;
    }

    public static void Put(string path, long length, long writeUtcTicks, Entry entry)
    {
        lock (Gate)
        {
            EnsureLoaded();
            var key = Key(path, length, writeUtcTicks);
            _cache![key] = entry;
            Touched.Add(key);
            _dirty = true;
        }
    }

    /// <summary>Zapisuje pamięć na dysk (tylko gdy coś się zmieniło). Nieużywane od dawna wpisy odpadają, gdy pamięć urośnie.</summary>
    public static void Save()
    {
        try
        {
            lock (Gate)
            {
                if (!_dirty || _cache == null) return;

                if (_cache.Count > 50_000 && Touched.Count < _cache.Count / 2)
                {
                    var keep = new Dictionary<string, Entry>();
                    foreach (var k in Touched)
                        if (_cache.TryGetValue(k, out var e)) keep[k] = e;
                    _cache = keep;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
                var tmp = CachePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_cache));
                File.Move(tmp, CachePath, overwrite: true);
                _dirty = false;
            }
        }
        catch { }
    }
}
