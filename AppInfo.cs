using System.Globalization;
using System.Reflection;

namespace RadioBroadcaster;

/// <summary>Informacje o programie: nazwa, wersja (z projektu), data kompilacji (wstawiana przy budowaniu) i autorzy.</summary>
internal static class AppInfo
{
    public const string Name = "Radio Broadcaster";
    public const string Idea = "BossiaK-DX";
    public const string MadeWith = "claude.ai";

    /// <summary>Wersja z pliku projektu (&lt;Version&gt;), np. „1.30”; trzeci człon tylko, gdy jest różny od zera.</summary>
    public static string Version
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            if (v == null) return "?";
            return v.Build > 0 ? $"{v.Major}.{v.Minor}.{v.Build}" : $"{v.Major}.{v.Minor}";
        }
    }

    /// <summary>Data i godzina kompilacji (czas lokalny) – zapisywana w pliku programu przy każdym budowaniu (patrz .csproj).</summary>
    public static DateTime? BuildDate
    {
        get
        {
            var text = Assembly.GetExecutingAssembly()
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "BuildDate")?.Value;

            // Wartość jest zapisana w formacie „o” (UTC, z końcówką „Z”). RoundtripKind nie wolno łączyć
            // z AdjustToUniversal/AssumeLocal/AssumeUniversal (ArgumentException), więc używamy go samodzielnie.
            if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            {
                // Kind = Utc (dzięki „Z”) → konwersja na czas lokalny; gdyby Kind był Unspecified, traktujemy jako UTC.
                if (parsed.Kind == DateTimeKind.Unspecified)
                    parsed = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
                return parsed.ToLocalTime();
            }
            return null;
        }
    }

    public static string BuildDateText => BuildDate?.ToString("yyyy-MM-dd HH:mm") ?? "—";

    /// <summary>Tytuł okna: nazwa + wersja.</summary>
    public static string WindowTitle => $"{Name} v{Version}";
}
