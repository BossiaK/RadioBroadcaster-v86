using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace RadioBroadcaster;

/// <summary>Odczyt i zapis list odtwarzania M3U / M3U8 (tylko pliki lokalne; adresy http(s) są pomijane).</summary>
internal static class M3uPlaylist
{
    public static bool IsPlaylistFile(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".m3u8", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Zwraca pełne ścieżki plików z listy (względne liczone od folderu listy). Nieistniejących plików nie filtruje.</summary>
    public static List<string> Read(string m3uPath)
    {
        var result = new List<string>();
        string baseDir;
        string text;
        try
        {
            baseDir = Path.GetDirectoryName(Path.GetFullPath(m3uPath)) ?? "";
            text = Decode(File.ReadAllBytes(m3uPath), forceUtf8: m3uPath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return result;
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().Trim('﻿');
            if (line.Length == 0 || line[0] == '#') continue;

            string path;
            if (line.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                try { path = new Uri(line).LocalPath; }
                catch { continue; }
            }
            else if (line.Contains("://"))
            {
                continue;   // strumień sieciowy – nie jest plikiem lokalnym
            }
            else
            {
                path = line;
            }

            try
            {
                path = path.Replace('/', Path.DirectorySeparatorChar);
                if (!Path.IsPathRooted(path)) path = Path.Combine(baseDir, path);
                result.Add(Path.GetFullPath(path));
            }
            catch
            {
                // niepoprawna ścieżka – pomijamy wpis
            }
        }
        return result;
    }

    /// <summary>UTF-8 (z BOM albo poprawny); w przeciwnym razie stara strona kodowa systemu (M3U z Winampa itp.).</summary>
    private static string Decode(byte[] bytes, bool forceUtf8)
    {
        if (forceUtf8) return new UTF8Encoding(false).GetString(bytes);

        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage).GetString(bytes);
            }
            catch
            {
                return Encoding.Latin1.GetString(bytes);
            }
        }
    }

    /// <summary>Zapisuje M3U8 (UTF-8) z rozszerzonymi informacjami: czas i „wykonawca - tytuł”.</summary>
    public static void Write(string path, IEnumerable<TrackItem> tracks)
    {
        var sb = new StringBuilder();
        sb.Append("#EXTM3U\r\n");
        foreach (var t in tracks)
        {
            int secs = t.Duration > TimeSpan.Zero ? (int)Math.Round(t.Duration.TotalSeconds) : -1;
            var title = t.Meta.Replace('\r', ' ').Replace('\n', ' ');
            sb.Append("#EXTINF:").Append(secs.ToString(CultureInfo.InvariantCulture)).Append(',').Append(title).Append("\r\n");
            sb.Append(t.Path).Append("\r\n");
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }
}
