using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace RadioBroadcaster;

/// <summary>
/// Liczniki odtworzeń utworów do limitów „dziennie” i „tygodniowo”. Dzień liczy się od północy (czas lokalny),
/// tydzień od poniedziałku od północy. Zapamiętujemy tylko godziny odtworzeń z bieżącego tygodnia, więc plik
/// (%APPDATA%\RadioBroadcaster\plays.json) jest mały, a liczniki przeżywają restart programu.
/// Klucz: ścieżka pliku (bez rozróżniania wielkości liter). Zapis „best effort” – błąd dysku nie przerywa nadawania.
/// </summary>
public sealed class PlayCounts
{
    private readonly object _gate = new();
    private readonly Dictionary<string, List<DateTime>> _plays = new(StringComparer.OrdinalIgnoreCase);

    private static string Dir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RadioBroadcaster");

    public static string FilePath => Path.Combine(Dir, "plays.json");

    /// <summary>Poniedziałek tego tygodnia, godz. 00:00.</summary>
    public static DateTime WeekStart(DateTime now) => now.Date.AddDays(-(((int)now.DayOfWeek + 6) % 7));

    public void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var loaded = JsonSerializer.Deserialize<Dictionary<string, List<DateTime>>>(File.ReadAllText(FilePath));
            if (loaded == null) return;

            var weekStart = WeekStart(DateTime.Now);
            lock (_gate)
            {
                _plays.Clear();
                foreach (var (path, times) in loaded)
                {
                    var recent = times.Where(t => t >= weekStart).ToList();
                    if (recent.Count > 0) _plays[path] = recent;
                }
            }
        }
        catch
        {
            // uszkodzony plik – zaczynamy od zera
        }
    }

    /// <summary>Zapisuje odtworzenie utworu (wywoływane, gdy utwór zaczyna grać).</summary>
    public void Record(string path, DateTime now)
    {
        if (string.IsNullOrEmpty(path)) return;
        lock (_gate)
        {
            var weekStart = WeekStart(now);
            if (!_plays.TryGetValue(path, out var list)) _plays[path] = list = new List<DateTime>();
            list.RemoveAll(t => t < weekStart);
            list.Add(now);

            // przy okazji sprzątamy utwory, które w tym tygodniu już nie grały
            if (_plays.Count > 5000)
                foreach (var key in _plays.Where(kv => kv.Value.All(t => t < weekStart)).Select(kv => kv.Key).ToList())
                    _plays.Remove(key);
        }
        Save();
    }

    public int Today(string path, DateTime now) => Count(path, now.Date);

    public int ThisWeek(string path, DateTime now) => Count(path, WeekStart(now));

    private int Count(string path, DateTime since)
    {
        lock (_gate)
            return _plays.TryGetValue(path, out var list) ? list.Count(t => t >= since) : 0;
    }

    public void Clear()
    {
        lock (_gate) _plays.Clear();
        Save();
    }

    private void Save()
    {
        try
        {
            string json;
            lock (_gate) json = JsonSerializer.Serialize(_plays);
            Directory.CreateDirectory(Dir);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch
        {
            // licznik nie może przerwać nadawania
        }
    }
}
