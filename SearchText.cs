using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace RadioBroadcaster;

/// <summary>Normalizacja tekstu do wyszukiwarki: małe litery i bez znaków diakrytycznych (np. „Żółć” → „zolc”).</summary>
internal static class SearchText
{
    public static string Normalize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";

        // ł/đ/ø nie rozkładają się na literę + znak diakrytyczny, więc zamieniamy je ręcznie
        string lower = s.ToLowerInvariant().Replace('ł', 'l').Replace('đ', 'd').Replace('ø', 'o');

        var sb = new StringBuilder(lower.Length);
        foreach (char c in lower.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        return sb.ToString();
    }

    /// <summary>Rozbija zapytanie na słowa (po znormalizowaniu); utwór pasuje, gdy zawiera wszystkie.</summary>
    public static string[] Terms(string? query) =>
        Normalize(query).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}
