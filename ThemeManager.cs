using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace RadioBroadcaster;

/// <summary>
/// Przełączanie motywu jasny / ciemny w locie. Kolory to zasoby (DynamicResource) w Application.Resources;
/// w motywie ciemnym dodatkowo dołączany jest słownik DarkStyles.xaml z ciemnymi szablonami kontrolek.
/// </summary>
internal static class ThemeManager
{
    // klucz, kolor jasny, kolor ciemny
    private static readonly (string Key, string Light, string Dark)[] Palette =
    {
        ("WindowBg",          "#F0F0F0", "#1E1E1E"),
        ("PanelBg",           "#FAFAFA", "#252526"),
        ("ControlBg",         "#FFFFFF", "#2D2D30"),
        ("ButtonBg",          "#E1E1E1", "#3C3C3F"),
        ("ButtonHoverBg",     "#E5F1FB", "#4B4B50"),
        ("ButtonPressedBg",   "#CCE4F7", "#5A5A60"),
        ("ButtonDisabledBg",  "#F4F4F4", "#2A2A2C"),
        ("BorderBr",          "#ADADAD", "#5A5A5E"),
        ("PanelBorder",       "#CCCCCC", "#3F3F46"),
        ("TextFg",            "#000000", "#E6E6E6"),
        ("MutedFg",           "#808080", "#9A9A9A"),
        ("DisabledFg",        "#838383", "#6E6E6E"),
        ("AccentBr",          "#0078D7", "#3794FF"),
        ("SelectionBg",       "#CCE8FF", "#264F78"),
        ("TabBg",             "#F0F0F0", "#2D2D30"),
        ("TabHoverBg",        "#E8F2FB", "#3A3A3D"),
        ("ScrollThumb",       "#CDCDCD", "#5A5A5E"),
        ("ScrollThumbHover",  "#A6A6A6", "#7A7A7E"),
        ("GridLineBr",        "#C4C4C4", "#48484D"),   // linie tabeli playlisty (ciągła siatka)
        ("TableHeaderBg",     "#EDEDED", "#2F2F33"),   // tło nagłówka tabeli playlisty
        ("FolderBandBg",      "#E6EEF7", "#2C3440"),   // pasek z nazwą folderu na playliście
        ("CurrentTrackFg",    "#1B7F2A", "#5BE37A"),
        ("CurrentTrackBg",    "#4028A745", "#4A3DBE5E"),   // półprzezroczysta zieleń: zaznaczenie listy nadal prześwituje
        ("OkFg",              "#008000", "#4CD964"),
        ("WarnFg",            "#FF8C00", "#FFB347"),
        ("OnAirOffBg",        "#E0E0E0", "#2F2F32"),
        ("OnAirOffFg",        "#9E9E9E", "#6E6E6E"),
        ("OnAirOnBg",         "#D32F2F", "#E53935"),
    };

    private static ResourceDictionary? _darkStyles;

    public static bool IsDark { get; private set; }

    public static void Apply(bool dark)
    {
        var app = Application.Current;
        if (app == null) return;
        IsDark = dark;

        foreach (var (key, light, darkHex) in Palette)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? darkHex : light));
            brush.Freeze();
            app.Resources[key] = brush;
        }

        var merged = app.Resources.MergedDictionaries;
        if (dark)
        {
            _darkStyles ??= new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/RadioBroadcaster;component/DarkStyles.xaml", UriKind.Absolute)
            };
            if (!merged.Contains(_darkStyles)) merged.Add(_darkStyles);
        }
        else if (_darkStyles != null)
        {
            merged.Remove(_darkStyles);
        }

        foreach (Window w in app.Windows)
            SetTitleBar(w, dark);
    }

    /// <summary>Okno ma dostosować pasek tytułu (ciemny / jasny) zgodnie z motywem – także przy pierwszym wyświetleniu.</summary>
    public static void Track(Window window)
    {
        window.SourceInitialized += (_, _) => SetTitleBar(window, IsDark);
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private static void SetTitleBar(Window window, bool dark)
    {
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero) return;

            int on = dark ? 1 : 0;
            // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE (Windows 10 2004+ / 11), 19 = wartość sprzed aktualizacji 20H1
            if (DwmSetWindowAttribute(handle, 20, ref on, sizeof(int)) != 0)
                DwmSetWindowAttribute(handle, 19, ref on, sizeof(int));
        }
        catch
        {
            // starszy Windows – pasek tytułu zostaje jasny, reszta okna jest ciemna
        }
    }
}
