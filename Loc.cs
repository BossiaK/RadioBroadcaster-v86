using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace RadioBroadcaster;

/// <summary>
/// Przełączanie języka interfejsu (polski / angielski). Teksty w programie są polskie; angielskie wersje bierzemy
/// ze słownika <see cref="Entries"/> (klucz = polski tekst). Wpisy z {0}, {1}… to szablony dla tekstów składanych z liczb i nazw.
/// Brak wpisu = tekst zostaje po polsku, więc nic się nie psuje, gdy czegoś nie przetłumaczono.
/// </summary>
internal static partial class Loc
{
    public const string Polish = "pl";
    public const string English = "en";

    public static string Language { get; private set; } = Polish;
    public static bool IsEnglish => Language == English;

    /// <summary>Język systemu: polski dla Polaków, w pozostałych przypadkach angielski.</summary>
    public static string SystemDefault =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "pl" ? Polish : English;

    public static void SetLanguage(string? lang) => Language = lang == English ? English : Polish;

    private static Dictionary<string, string>? _exact;
    private static List<(Regex Rx, string En)>? _templates;
    private static readonly Regex Placeholder = new(@"\{(\d+)\}", RegexOptions.Compiled);

    private static void Build()
    {
        if (_exact != null) return;
        var exact = new Dictionary<string, string>(StringComparer.Ordinal);
        var templates = new List<(Regex, string)>();
        foreach (var (pl, en) in Entries)
        {
            if (Placeholder.IsMatch(pl))
            {
                var sb = new StringBuilder("^");
                int last = 0;
                foreach (Match m in Placeholder.Matches(pl))
                {
                    sb.Append(Regex.Escape(pl[last..m.Index]));
                    sb.Append("(.*?)");
                    last = m.Index + m.Length;
                }
                sb.Append(Regex.Escape(pl[last..])).Append('$');
                templates.Add((new Regex(sb.ToString(), RegexOptions.Singleline | RegexOptions.Compiled), en));
            }
            else exact[pl] = en;
        }
        _templates = templates;
        _exact = exact;
    }

    /// <summary>Tłumaczy tekst na bieżący język (po polsku zwraca bez zmian; bez wpisu w słowniku też).</summary>
    public static string T(string? text)
    {
        if (string.IsNullOrEmpty(text) || !IsEnglish) return text ?? "";
        Build();

        if (_exact!.TryGetValue(text, out var hit)) return hit;

        // białe znaki z brzegów zachowujemy (np. "   (bez znanej długości: 3)")
        string trimmed = text.Trim();
        if (trimmed.Length == 0) return text;
        if (trimmed.Length != text.Length)
        {
            string lead = text[..(text.Length - text.TrimStart().Length)];
            string trail = text[text.TrimEnd().Length..];
            string inner = T(trimmed);
            if (!ReferenceEquals(inner, trimmed) && inner != trimmed) return lead + inner + trail;
            // wpisy szablonów mogą same zaczynać się od spacji – spróbuj całego tekstu poniżej
        }

        foreach (var (rx, en) in _templates!)
        {
            var m = rx.Match(text);
            if (!m.Success) continue;
            // fragmenty zmienne też tłumaczymy (np. nazwa sortowania, dopisek „bez znanej długości”)
            return Placeholder.Replace(en, pm => T(m.Groups[int.Parse(pm.Groups[1].Value) + 1].Value));
        }
        return text;
    }

    // ------------------------------------------------------------ MessageBox

    public static MessageBoxResult Msg(Window owner, string text, string caption, MessageBoxButton buttons,
        MessageBoxImage image, MessageBoxResult defaultResult = MessageBoxResult.None) =>
        MessageBox.Show(owner, T(text), T(caption), buttons, image, defaultResult);

    // ------------------------------------------------------------ tłumaczenie drzewa kontrolek

    /// <summary>Oryginalne (polskie) teksty kontrolek i ostatnio wpisane tłumaczenia – żeby dało się wrócić do polskiego.</summary>
    private sealed class Slot { public string Original = ""; public string Shown = ""; }
    private static readonly ConditionalWeakTable<object, Dictionary<string, Slot>> Slots = new();

    private static string Pick(object owner, string prop, string current)
    {
        var map = Slots.GetOrCreateValue(owner);
        if (!map.TryGetValue(prop, out var slot))
            map[prop] = slot = new Slot { Original = current, Shown = current };
        // jeśli kod programu wpisał nowy tekst w międzyczasie – to jest nowy „oryginał”
        else if (current != slot.Shown) slot.Original = current;
        string target = IsEnglish ? T(slot.Original) : slot.Original;
        slot.Shown = target;
        return target;
    }

    /// <summary>Przechodzi po całym oknie (także menu, zakładkach i kolumnach list) i tłumaczy teksty statyczne.</summary>
    public static void Apply(DependencyObject root)
    {
        Visit(root, new HashSet<DependencyObject>());
    }

    private static void Visit(DependencyObject d, HashSet<DependencyObject> seen)
    {
        if (!seen.Add(d)) return;

        // jeden kłopotliwy element nie może przerwać tłumaczenia całego okna
        try { Translate(d); } catch { }

        if (d is FrameworkElement fe)
        {
            try { if (fe.ContextMenu != null) Visit(fe.ContextMenu, seen); } catch { }
            try
            {
                if (fe is ListView lv && lv.View is GridView gv)
                    foreach (var col in gv.Columns.ToList())
                        if (col.Header is string h) { string t = Pick(col, "Header", h); if (t != h) col.Header = t; }
            }
            catch { }
        }

        // dzieci zbieramy z góry do listy – zmiana tekstów w trakcie nie może unieważnić przeglądanej kolekcji
        var kids = new List<DependencyObject>();
        try
        {
            foreach (var child in LogicalTreeHelper.GetChildren(d))
                if (child is DependencyObject cd) kids.Add(cd);
        }
        catch { }

        if (d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D)
        {
            try
            {
                int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
                for (int i = 0; i < n; i++) kids.Add(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
            }
            catch { }
        }

        foreach (var k in kids) Visit(k, seen);
    }

    private static void Translate(DependencyObject d)
    {
        switch (d)
        {
            case Window w when !string.IsNullOrEmpty(w.Title):
                { string t = Pick(w, "Title", w.Title); if (t != w.Title) w.Title = t; break; }
            case TextBlock tb when !BindingOperations.IsDataBound(tb, TextBlock.TextProperty)
                                  && tb.Inlines.Count <= 1 && !string.IsNullOrEmpty(tb.Text):
                { string t = Pick(tb, "Text", tb.Text); if (t != tb.Text) tb.Text = t; break; }
            case HeaderedContentControl hc when hc.Header is string hs && !BindingOperations.IsDataBound(hc, HeaderedContentControl.HeaderProperty):
                { string t = Pick(hc, "Header", hs); if (t != hs) hc.Header = t; break; }
            case HeaderedItemsControl hi when hi.Header is string his && !BindingOperations.IsDataBound(hi, HeaderedItemsControl.HeaderProperty):
                { string t = Pick(hi, "Header", his); if (t != his) hi.Header = t; break; }
            case ContentControl cc when cc.Content is string cs && !BindingOperations.IsDataBound(cc, ContentControl.ContentProperty):
                { string t = Pick(cc, "Content", cs); if (t != cs) cc.Content = t; break; }
            case TabItem ti when ti.Header is string ts:
                { string t = Pick(ti, "Header", ts); if (t != ts) ti.Header = t; break; }
        }

        if (d is FrameworkElement fe && fe.ToolTip is string tip && !string.IsNullOrEmpty(tip))
        {
            string t = Pick(fe, "ToolTip", tip);
            if (t != tip) fe.ToolTip = t;
        }
    }
}

/// <summary>Konwerter do bindingów: tłumaczy tekst na bieżący język (np. status serwera na liście).</summary>
internal sealed class LocConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        Loc.T(value as string);

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}
