using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace RadioBroadcaster;

/// <summary>Jeden wpis historii emisji: kiedy (czas lokalny) wystartował utwór lub dżingiel.</summary>
public sealed record HistoryEntry(DateTime Time, string Title, bool IsJingle, string FilePath)
{
    public string TimeText => Time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    public string Label => (IsJingle ? "🔔  " : "♪  ") + Title;
}

/// <summary>
/// Historia odtworzonych utworów zapisywana do pliku CSV (średnik, UTF-8 z BOM – otwiera się w Excelu):
/// %APPDATA%\RadioBroadcaster\history.csv. Zapis jest "best effort" – błąd dysku nie przerywa nadawania.
/// </summary>
public static class HistoryStore
{
    private const string Header = "Data;Godzina;Typ;Wykonawca - Tytuł;Plik";

    /// <summary>Maksymalny rozmiar pliku historii. Po przekroczeniu najstarsze wpisy są usuwane.</summary>
    public const long MaxBytes = 4L * 1024 * 1024;
    private const long TrimThreshold = MaxBytes - 8 * 1024;    // przycinamy, zanim plik dobije do limitu
    private const long TrimTarget = 3L * 1024 * 1024;          // po przycięciu ~3 MB – nie robimy tego co utwór

    private static readonly object Gate = new();

    private static string Dir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RadioBroadcaster");

    public static string FilePath => Path.Combine(Dir, "history.csv");

    public static void Append(HistoryEntry e)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Dir);
                TrimIfNeeded();
                bool isNew = !File.Exists(FilePath);

                var sb = new StringBuilder();
                if (isNew) sb.Append(Header).Append("\r\n");

                sb.Append(e.Time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(';')
                  .Append(e.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append(';')
                  .Append(e.IsJingle ? "dżingiel" : "utwór").Append(';')
                  .Append(Quote(e.Title)).Append(';')
                  .Append(Quote(e.FilePath)).Append("\r\n");

                // BOM tylko na początku nowego pliku (Excel rozpoznaje dzięki niemu polskie znaki)
                File.AppendAllText(FilePath, sb.ToString(), new UTF8Encoding(isNew));
            }
        }
        catch
        {
            // zapis historii nie może przerwać nadawania
        }
    }

    /// <summary>Ostatnie <paramref name="max"/> wpisów z pliku, od najstarszego do najnowszego.</summary>
    public static List<HistoryEntry> LoadRecent(int max)
    {
        var result = new List<HistoryEntry>();
        try
        {
            if (!File.Exists(FilePath)) return result;

            lock (Gate) TrimIfNeeded();

            var tail = new Queue<string>();
            foreach (var line in File.ReadLines(FilePath, Encoding.UTF8).Skip(1))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                tail.Enqueue(line);
                if (tail.Count > max) tail.Dequeue();
            }

            foreach (var line in tail)
            {
                var f = SplitCsv(line);
                if (f.Count < 5) continue;
                if (!DateTime.TryParseExact(f[0] + " " + f[1], "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var time))
                    continue;
                result.Add(new HistoryEntry(time, f[3], f[2] == "dżingiel", f[4]));
            }
        }
        catch
        {
            // uszkodzony plik – pokazujemy to, co się udało wczytać
        }
        return result;
    }

    public static void Clear()
    {
        try { lock (Gate) { if (File.Exists(FilePath)) File.Delete(FilePath); } }
        catch { }
    }

    /// <summary>
    /// Gdy plik zbliża się do 4 MB, zostawia nagłówek i najnowsze wpisy (ok. 3 MB), a starsze usuwa.
    /// Zapis idzie przez plik tymczasowy, więc awaria w trakcie nie niszczy historii.
    /// </summary>
    private static void TrimIfNeeded()
    {
        var info = new FileInfo(FilePath);
        if (!info.Exists || info.Length < TrimThreshold) return;

        var lines = File.ReadAllLines(FilePath, Encoding.UTF8);
        if (lines.Length < 3) return;

        // idziemy od końca i zbieramy wiersze, aż uzbiera się TrimTarget bajtów
        long bytes = Encoding.UTF8.GetByteCount(lines[0]) + 2;
        int first = lines.Length;
        while (first > 1)
        {
            long len = Encoding.UTF8.GetByteCount(lines[first - 1]) + 2;
            if (bytes + len > TrimTarget) break;
            bytes += len;
            first--;
        }

        var kept = new List<string>(lines.Length - first + 1) { lines[0] };
        for (int i = first; i < lines.Length; i++)
            if (!string.IsNullOrWhiteSpace(lines[i])) kept.Add(lines[i]);

        string tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, string.Join("\r\n", kept) + "\r\n", new UTF8Encoding(true));
        File.Move(tmp, FilePath, overwrite: true);
    }

    private static string Quote(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";

    /// <summary>Dzieli wiersz CSV (separator ';', pola opcjonalnie w cudzysłowie).</summary>
    private static List<string> SplitCsv(string line)
    {
        var fields = new List<string>();
        var cur = new StringBuilder();
        bool quoted = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                    else quoted = false;
                }
                else cur.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ';') { fields.Add(cur.ToString()); cur.Clear(); }
            else cur.Append(c);
        }
        fields.Add(cur.ToString());
        return fields;
    }
}
