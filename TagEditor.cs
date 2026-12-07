using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace RadioBroadcaster;

/// <summary>
/// Zestaw pól tagów. Przy odczycie wszystkie pola są wypełnione (pusty tekst = brak wartości);
/// przy zapisie <c>null</c> oznacza „nie zmieniaj tego pola”, a pusty tekst „wyczyść pole”.
/// </summary>
internal sealed class TagFields
{
    public string? Title { get; set; }
    public string? Artist { get; set; }
    public string? Album { get; set; }
    public string? AlbumArtist { get; set; }
    public string? Year { get; set; }
    public string? Track { get; set; }
    public string? Genre { get; set; }
    public string? Comment { get; set; }

    public bool IsEmpty =>
        Title == null && Artist == null && Album == null && AlbumArtist == null &&
        Year == null && Track == null && Genre == null && Comment == null;
}

/// <summary>Odczyt i zapis tagów plików MP3 (ID3) i FLAC (Vorbis comment) przez TagLib.</summary>
internal static class TagIO
{
    public static bool IsSupported(string path)
    {
        string ext = Path.GetExtension(path);
        return ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".flac", StringComparison.OrdinalIgnoreCase);
    }

    public static TagFields Read(string path)
    {
        using var f = TagLib.File.Create(path);
        var t = f.Tag;
        return new TagFields
        {
            Title = t.Title ?? "",
            Artist = string.Join("; ", t.Performers ?? Array.Empty<string>()),
            Album = t.Album ?? "",
            AlbumArtist = string.Join("; ", t.AlbumArtists ?? Array.Empty<string>()),
            Year = t.Year > 0 ? t.Year.ToString() : "",
            Track = t.Track > 0 ? t.Track.ToString() : "",
            Genre = string.Join("; ", t.Genres ?? Array.Empty<string>()),
            Comment = t.Comment ?? ""
        };
    }

    /// <summary>
    /// Zapisuje zmiany w tagach pliku. Rzuca wyjątek (np. IOException), gdy plik jest zajęty przez inny program. Odtwarzacz dekoduje MP3/FLAC z kopii w pamięci,
    /// więc utwór grany na antenie też można zapisać.
    /// Gdy <paramref name="preserveDate"/> jest true, data modyfikacji pliku zostaje taka, jaka była (sortowanie playlisty po dacie
    /// nie przestawia wtedy edytowanych utworów na początek).
    /// </summary>
    public static void Write(string path, TagFields p, bool preserveDate)
    {
        if (p.IsEmpty) return;

        var fi = new FileInfo(path);
        long oldLength = fi.Length;
        DateTime oldWriteUtc = fi.LastWriteTimeUtc;

        // polskie znaki w ID3v2: zawsze Unicode (UTF-16 jest poprawne zarówno w ID3v2.3, jak i 2.4)
        TagLib.Id3v2.Tag.DefaultEncoding = TagLib.StringType.UTF16;
        TagLib.Id3v2.Tag.ForceDefaultEncoding = true;

        using (var f = TagLib.File.Create(path))
        {
            // plik bez tagów: utwórz właściwy dla formatu rodzaj tagu
            if (f is TagLib.Flac.File) f.GetTag(TagLib.TagTypes.Xiph, true);
            else if (f is TagLib.Mpeg.AudioFile) f.GetTag(TagLib.TagTypes.Id3v2, true);

            var t = f.Tag;
            if (p.Title != null) t.Title = NullIfBlank(p.Title);
            if (p.Artist != null) t.Performers = Split(p.Artist);
            if (p.Album != null) t.Album = NullIfBlank(p.Album);
            if (p.AlbumArtist != null) t.AlbumArtists = Split(p.AlbumArtist);
            if (p.Year != null) t.Year = ParseNumber(p.Year);
            if (p.Track != null) t.Track = ParseNumber(p.Track);
            if (p.Genre != null) t.Genres = Split(p.Genre);
            if (p.Comment != null) t.Comment = NullIfBlank(p.Comment);

            f.Save();
        }

        if (preserveDate)
        {
            try { File.SetLastWriteTimeUtc(path, oldWriteUtc); } catch { }
        }

        // dźwięk się nie zmienił – nie trzeba od nowa mierzyć głośności
        LoudnessAnalyzer.CarryOver(path, oldLength, oldWriteUtc.Ticks);
    }

    private static string? NullIfBlank(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string[] Split(string s) =>
        s.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static uint ParseNumber(string s) =>
        uint.TryParse(s.Trim(), out uint v) ? v : 0;
}

/// <summary>
/// Okno edycji tagów jednego lub kilku plików. Przy wielu plikach pola, w których pliki mają różne wartości,
/// są puste (oznaczone „różne”) i zostają bez zmian, dopóki czegoś w nich nie wpiszesz.
/// </summary>
internal sealed class TagEditDialog : Window
{
    private sealed class Field
    {
        public string Label = "";
        public TextBox Box = null!;
        public string Initial = "";
        public Func<TagFields, string?> Get = null!;
        public Action<TagFields, string> Set = null!;
    }

    private readonly List<Field> _fields = new();
    private readonly CheckBox _keepDate;

    public TagFields Patch { get; private set; } = new();
    public bool PreserveDate => _keepDate.IsChecked == true;

    public TagEditDialog(Window owner, IReadOnlyList<string> paths, bool preserveDate)
    {
        Title = paths.Count == 1 ? "Edycja tagów" : $"Edycja tagów ({paths.Count} plików)";
        Owner = owner;
        Icon = owner.Icon;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "WindowBg");
        SetResourceReference(ForegroundProperty, "TextFg");
        ThemeManager.Track(this);

        // odczyt tagów wszystkich plików; nieczytelne pomijamy
        var read = new List<TagFields>();
        var unreadable = new List<string>();
        foreach (var p in paths)
        {
            try { read.Add(TagIO.Read(p)); }
            catch { unreadable.Add(Path.GetFileName(p)); }
        }

        void Def(string label, Func<TagFields, string?> get, Action<TagFields, string> set) =>
            _fields.Add(new Field { Label = label, Get = get, Set = set });

        Def("Tytuł:", f => f.Title, (f, v) => f.Title = v);
        Def("Wykonawca:", f => f.Artist, (f, v) => f.Artist = v);
        Def("Album:", f => f.Album, (f, v) => f.Album = v);
        Def("Wykonawca albumu:", f => f.AlbumArtist, (f, v) => f.AlbumArtist = v);
        Def("Rok:", f => f.Year, (f, v) => f.Year = v);
        Def("Nr utworu:", f => f.Track, (f, v) => f.Track = v);
        Def("Gatunek:", f => f.Genre, (f, v) => f.Genre = v);
        Def("Komentarz:", f => f.Comment, (f, v) => f.Comment = v);

        var panel = new StackPanel { Margin = new Thickness(14) };

        string header = paths.Count == 1
            ? Path.GetFileName(paths[0])
            : $"{paths.Count} plików – zmienione zostaną tylko pola, które edytujesz. Pole oznaczone „(różne)” ma w plikach różne wartości; zostaw je puste, by go nie zmieniać.";
        panel.Children.Add(new TextBlock
        {
            Text = header,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = paths.Count == 1 ? FontWeights.SemiBold : FontWeights.Normal,
            Margin = new Thickness(0, 0, 0, 10),
            ToolTip = paths.Count == 1 ? paths[0] : null
        });

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (int i = 0; i < _fields.Count; i++)
        {
            var fld = _fields[i];
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var values = read.Select(r => fld.Get(r) ?? "").Distinct().ToList();
            bool mixed = values.Count > 1;
            fld.Initial = values.Count == 1 ? values[0] : "";

            var label = new TextBlock
            {
                Text = mixed ? fld.Label.TrimEnd(':') + " (różne):" : fld.Label,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 6)
            };
            Grid.SetRow(label, i);
            grid.Children.Add(label);

            fld.Box = new TextBox { Text = fld.Initial, Padding = new Thickness(2), Margin = new Thickness(0, 0, 0, 6) };
            if (fld.Label.StartsWith("Wykonawca", StringComparison.Ordinal))
                fld.Box.ToolTip = "Kilku wykonawców rozdziel średnikiem (;)";
            else if (fld.Label.StartsWith("Gatunek", StringComparison.Ordinal))
                fld.Box.ToolTip = "Kilka gatunków rozdziel średnikiem (;)";
            Grid.SetRow(fld.Box, i);
            Grid.SetColumn(fld.Box, 1);
            grid.Children.Add(fld.Box);
        }
        panel.Children.Add(grid);

        _keepDate = new CheckBox
        {
            Content = "Zachowaj datę modyfikacji pliku (sortowanie playlisty po dacie się nie zmieni)",
            IsChecked = preserveDate,
            Margin = new Thickness(0, 4, 0, 0)
        };
        panel.Children.Add(_keepDate);

        if (unreadable.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "Nie udało się odczytać tagów: " + string.Join(", ", unreadable.Take(5)) +
                       (unreadable.Count > 5 ? "…" : ""),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0)
            });
        }

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var ok = new Button { Content = "Zapisz", IsDefault = true, Width = 80, Margin = new Thickness(0, 0, 6, 0) };
        var cancel = new Button { Content = "Anuluj", IsCancel = true, Width = 80, Margin = new Thickness(0) };
        ok.Click += (_, _) => OnSave();
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        Content = panel;
        Loaded += (_, _) => { Loc.Apply(this); _fields[0].Box.Focus(); _fields[0].Box.SelectAll(); };
    }

    private void OnSave()
    {
        // rok i numer utworu: puste albo liczba 0–9999
        foreach (var fld in _fields.Where(f => f.Label.StartsWith("Rok") || f.Label.StartsWith("Nr")))
        {
            string text = fld.Box.Text.Trim();
            if (text.Length > 0 && !(uint.TryParse(text, out uint n) && n <= 9999))
            {
                Loc.Msg(this, $"Pole „{fld.Label.TrimEnd(':')}” musi być liczbą od 0 do 9999 (albo puste).",
                    "Radio Broadcaster", MessageBoxButton.OK, MessageBoxImage.Warning);
                fld.Box.Focus();
                fld.Box.SelectAll();
                return;
            }
        }

        var patch = new TagFields();
        foreach (var fld in _fields)
        {
            string text = fld.Box.Text.Trim();
            if (text != fld.Initial.Trim()) fld.Set(patch, text);
        }

        Patch = patch;
        DialogResult = !patch.IsEmpty;   // nic nie zmieniono = jak „Anuluj”
    }
}
