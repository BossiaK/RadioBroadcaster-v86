using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace RadioBroadcaster;

/// <summary>Element zwracany przez scheduler: co ma teraz zagrać na antenie.</summary>
public sealed record PlayItem(string Path, string Title, bool IsJingle, TrackItem? Track, int Epoch = 0);

public sealed class TrackItem : INotifyPropertyChanged
{
    public string Path { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Title { get; set; } = "";
    public TimeSpan Duration { get; set; }
    /// <summary>Data modyfikacji pliku (czas lokalny) – do sortowania playlisty.</summary>
    public DateTime Modified { get; set; }

    /// <summary>Utwór na playliście, z którego powstała ta kopia w kolejce (do podświetlania granego utworu na playliście).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public TrackItem? Origin { get; set; }

    private string _numberText = "";
    /// <summary>Numer utworu na playliście („01”, „02”…) – pozycja na liście, niezależna od wyszukiwania.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string NumberText
    {
        get => _numberText;
        set
        {
            if (_numberText == value) return;
            _numberText = value;
            OnChanged();
        }
    }

    /// <summary>Kodek pliku: MP3, FLAC, WAV, AAC, ALAC, WMA… (z rozszerzenia, doprecyzowany z nagłówka pliku).</summary>
    public string Codec { get; set; } = "";
    public int BitrateKbps { get; set; }
    public int SampleRateHz { get; set; }

    /// <summary>Podpowiedź do kolumny „Kodek”: bitrate i częstotliwość próbkowania.</summary>
    public string CodecTip
    {
        get
        {
            var parts = new List<string>();
            if (BitrateKbps > 0) parts.Add($"{BitrateKbps} kb/s");
            if (SampleRateHz > 0) parts.Add($"{SampleRateHz} Hz");
            return parts.Count == 0 ? Codec : string.Join(", ", parts);
        }
    }

    /// <summary>Bitrate do kolumny tabeli, np. „320 kb/s” (puste, gdy nieznany).</summary>
    public string BitrateText => BitrateKbps > 0 ? $"{BitrateKbps} kb/s" : "";

    /// <summary>Podpowiedź do kolumny „Bitrate”: kodek, bitrate i częstotliwość próbkowania.</summary>
    public string BitrateTip
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(Codec)) parts.Add(Codec);
            if (BitrateKbps > 0) parts.Add(Loc.T($"{BitrateKbps} kb/s (średni)"));
            if (SampleRateHz > 0) parts.Add($"{SampleRateHz} Hz");
            return parts.Count == 0 ? "Brak informacji o pliku" : string.Join(", ", parts);
        }
    }

    private string? _folderKey;
    private string? _folderKeyFor;
    /// <summary>Znormalizowana ścieżka folderu (bez wielkości liter i polskich znaków) – do wyszukiwania folderów.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string FolderKey
    {
        get
        {
            if (_folderKey == null || !string.Equals(_folderKeyFor, Path, StringComparison.Ordinal))
            {
                _folderKey = SearchText.Normalize(Folder);
                _folderKeyFor = Path;
            }
            return _folderKey;
        }
    }

    private static string CodecFromExtension(string path)
    {
        var ext = System.IO.Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "mp3" => "MP3",
            "flac" => "FLAC",
            "wav" => "WAV",
            "m4a" => "AAC",
            "aac" => "AAC",
            "wma" => "WMA",
            _ => ext.ToUpperInvariant()
        };
    }

    private bool _folderBreak;
    /// <summary>Utwór jest pierwszym z nowego folderu (na playliście rysujemy nad nim linię oddzielającą foldery).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool FolderBreak
    {
        get => _folderBreak;
        set
        {
            if (_folderBreak == value) return;
            _folderBreak = value;
            OnChanged();
        }
    }

    private string _folderHeader = "";
    /// <summary>Nazwa folderu (z podfolderami) nad pierwszym utworem grupy; pusta dla pozostałych utworów.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string FolderHeader
    {
        get => _folderHeader;
        set
        {
            if (_folderHeader == value) return;
            _folderHeader = value;
            OnChanged();
        }
    }

    private bool _isCurrent;
    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent == value) return;
            _isCurrent = value;
            OnChanged();
        }
    }

    /// <summary>"Artysta - Tytuł" albo sam tytuł / nazwa pliku.</summary>
    public string Meta => string.IsNullOrWhiteSpace(Artist) ? Title : $"{Artist} - {Title}";

    public string DurationText =>
        Duration <= TimeSpan.Zero ? "" :
        Duration.TotalHours >= 1 ? Duration.ToString(@"h\:mm\:ss") : Duration.ToString(@"m\:ss");

    private string? _searchKey;
    /// <summary>Znormalizowany tekst do wyszukiwarki: wykonawca, tytuł i nazwa pliku.</summary>
    public string SearchKey => _searchKey ??= SearchText.Normalize(
        $"{Artist} {Title} {System.IO.Path.GetFileNameWithoutExtension(Path)}");

    public string Display => DurationText == "" ? Meta : $"{Meta}   [{DurationText}]";

    /// <summary>Niezależna kopia (do kolejki – żeby podświetlenie i usuwanie nie dotyczyło oryginału z playlisty).</summary>
    public TrackItem Clone() => new()
    {
        Path = Path, Artist = Artist, Title = Title, Duration = Duration, Modified = Modified,
        Codec = Codec, BitrateKbps = BitrateKbps, SampleRateHz = SampleRateHz
    };

    /// <summary>Folder, w którym leży plik – sortowanie wg daty może grupować utwory per folder.</summary>
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";

    public string ModifiedText => Modified == default ? "" : Modified.ToString("yyyy-MM-dd HH:mm");

    /// <summary>Podmienia artystę, tytuł i datę po edycji tagów i odświeża wyświetlany opis.</summary>
    public void ApplyTags(string artist, string title, DateTime modified)
    {
        Artist = artist;
        Title = title;
        Modified = modified;
        _searchKey = null;
        OnChanged(nameof(Artist));
        OnChanged(nameof(Title));
        OnChanged(nameof(Meta));
        OnChanged(nameof(Display));
        OnChanged(nameof(Modified));
        OnChanged(nameof(ModifiedText));
    }

    public static TrackItem FromFile(string path)
    {
        var item = new TrackItem
        {
            Path = path,
            Title = System.IO.Path.GetFileNameWithoutExtension(path),
            Codec = CodecFromExtension(path)
        };
        long length = 0, writeTicks = 0;
        bool haveInfo = false;
        try
        {
            var fi = new System.IO.FileInfo(path);
            item.Modified = fi.LastWriteTime;
            length = fi.Length;
            writeTicks = fi.LastWriteTimeUtc.Ticks;
            haveInfo = true;
        }
        catch { }

        // znane z poprzednich uruchomień (ten sam plik, rozmiar i data) – nie otwieramy pliku
        if (haveInfo && TrackMetaCache.TryGet(path, length, writeTicks, out var cached))
        {
            if (!string.IsNullOrWhiteSpace(cached.Title)) item.Title = cached.Title;
            item.Artist = cached.Artist;
            item.Duration = TimeSpan.FromMilliseconds(cached.DurationMs);
            item.BitrateKbps = cached.BitrateKbps;
            item.SampleRateHz = cached.SampleRateHz;
            if (!string.IsNullOrWhiteSpace(cached.Codec)) item.Codec = cached.Codec;
            return item;
        }

        try
        {
            using var f = TagLib.File.Create(path);
            if (!string.IsNullOrWhiteSpace(f.Tag.Title)) item.Title = f.Tag.Title.Trim();
            if (!string.IsNullOrWhiteSpace(f.Tag.FirstPerformer)) item.Artist = f.Tag.FirstPerformer.Trim();
            item.Duration = f.Properties.Duration;
            item.BitrateKbps = f.Properties.AudioBitrate;
            item.SampleRateHz = f.Properties.AudioSampleRate;
            if (item.Codec == "AAC" && System.IO.Path.GetExtension(path).Equals(".m4a", StringComparison.OrdinalIgnoreCase))
            {
                // .m4a może zawierać AAC albo bezstratny ALAC
                var desc = string.Join(" ", f.Properties.Codecs.Where(c => c != null).Select(c => c.Description ?? ""));
                if (desc.Contains("alac", StringComparison.OrdinalIgnoreCase)) item.Codec = "ALAC";
            }

            if (haveInfo)
                TrackMetaCache.Put(path, length, writeTicks, new TrackMetaCache.Entry
                {
                    Artist = item.Artist,
                    Title = item.Title,
                    DurationMs = (long)item.Duration.TotalMilliseconds,
                    BitrateKbps = item.BitrateKbps,
                    SampleRateHz = item.SampleRateHz,
                    Codec = item.Codec
                });
        }
        catch
        {
            // brak tagów / nieczytelny plik – zostaje nazwa pliku
        }
        return item;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Jeden serwer Icecast, na który nadajemy (można ich mieć wiele – ten sam strumień idzie na wszystkie włączone).</summary>
public sealed class ServerConfig : INotifyPropertyChanged
{
    /// <summary>Stały identyfikator – łączy wpis na liście z jego wyjściem w silniku.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>Nazwa na liście (opcjonalna); gdy pusta, pokazujemy adres serwera.</summary>
    public string Name { get; set; } = "";

    private bool _enabled = true;
    /// <summary>Serwer bierze udział w nadawaniu. Można go przełączać także w trakcie nadawania (rozłącza / łączy tylko ten serwer).</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            OnChanged();
        }
    }

    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 8000;
    public string Mount { get; set; } = "/radio";
    public string Username { get; set; } = "source";

    [JsonIgnore]
    public string Password { get; set; } = "";
    /// <summary>Hasło zaszyfrowane DPAPI (tylko to ląduje w pliku).</summary>
    public string PasswordProtected { get; set; } = "";

    public bool UseTls { get; set; }
    /// <summary>"PUT" (Icecast 2.4+) albo "SOURCE" (starsze serwery).</summary>
    public string Method { get; set; } = "PUT";
    public int BitrateKbps { get; set; } = 128;
    /// <summary>Tryb kodowania: "CBR" (stały bitrate – pole <see cref="BitrateKbps"/>) albo "VBR" (zmienny – jakość <see cref="VbrQuality"/>).</summary>
    public string BitrateMode { get; set; } = "CBR";
    /// <summary>Jakość VBR w skali LAME: 0 (najwyższa, ok. 245 kb/s w MP3) … 9 (najniższa, ok. 65 kb/s). Używana tylko w trybie VBR.</summary>
    public int VbrQuality { get; set; } = 2;
    /// <summary>Kodek strumienia: "MP3" (LAME), "AAC" (AAC-LC przez ffmpeg, kontener ADTS) albo "FLAC" (bezstratny, Ogg FLAC przez ffmpeg).</summary>
    public string Codec { get; set; } = "MP3";
    /// <summary>Częstotliwość próbkowania strumienia tego serwera: 44100 albo 48000 Hz.</summary>
    public int SampleRate { get; set; } = 44100;
    /// <summary>Rozdzielczość strumienia FLAC: 16 albo 24 bity (dla MP3 i AAC zawsze 16).</summary>
    public int BitDepth { get; set; } = 16;

    /// <summary>Częstotliwości dostępne dla FLAC (Hz).</summary>
    public static readonly int[] FlacRates = { 44100, 48000, 88200, 96000, 176400, 192000 };

    /// <summary>MP3 i AAC: 44,1 albo 48 kHz; FLAC: dowolna z <see cref="FlacRates"/>. Inna wartość = 44,1 kHz.</summary>
    public static int NormalizeRate(int rate, bool flac) =>
        flac ? (Array.IndexOf(FlacRates, rate) >= 0 ? rate : 44100) : (rate == 48000 ? 48000 : 44100);

    /// <summary>Częstotliwość, z jaką faktycznie nadajemy na ten serwer.</summary>
    [JsonIgnore]
    public int StreamRate => NormalizeRate(SampleRate, IsFlac);

    /// <summary>Rozdzielczość, z jaką faktycznie nadajemy na ten serwer (24 tylko dla FLAC).</summary>
    [JsonIgnore]
    public int StreamBits => IsFlac && BitDepth == 24 ? 24 : 16;
    public string StationName { get; set; } = "Moje Radio";
    public string Genre { get; set; } = "Various";
    public string Description { get; set; } = "";
    public bool IsPublic { get; set; }

    [JsonIgnore]
    public bool IsFlac => string.Equals(Codec, "FLAC", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsVbr => string.Equals(BitrateMode, "VBR", StringComparison.OrdinalIgnoreCase);

    /// <summary>Jakość VBR zawężona do 0–9.</summary>
    [JsonIgnore]
    public int VbrLevel => Math.Clamp(VbrQuality, 0, 9);

    /// <summary>Opis kodowania do dziennika: „CBR 128 kb/s” albo „VBR V2”.</summary>
    [JsonIgnore]
    public string EncodingText => IsFlac
        ? $"bezstratnie, {StreamBits} bit, {(StreamRate / 1000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} kHz"
        : IsVbr ? $"VBR V{VbrLevel}" : $"CBR {BitrateKbps} kb/s";

    /// <summary>Mountpoint z wiodącym "/" (puste = "/radio").</summary>
    [JsonIgnore]
    public string MountPath
    {
        get
        {
            var m = (Mount ?? "").Trim();
            if (m.Length == 0) m = "/radio";
            return m.StartsWith('/') ? m : "/" + m;
        }
    }

    [JsonIgnore]
    public string Address => $"{(UseTls ? "https" : "http")}://{Host}:{Port}{MountPath}";

    /// <summary>Nazwa pokazywana na liście serwerów.</summary>
    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Address : Name.Trim();

    // --- stan tylko do wyświetlania (nie jest zapisywany) ---
    private string _status = "";
    [JsonIgnore]
    public string Status
    {
        get => _status;
        set
        {
            if (_status == value) return;
            _status = value;
            OnChanged();
        }
    }

    private bool _locked;
    /// <summary>Serwer jest teraz uruchomiony w silniku (połączony albo się łączy) – jego ustawień nie wolno edytować;
    /// odznacz go na liście, żeby go rozłączyć (reszta nadawania i odtwarzanie grają dalej).</summary>
    [JsonIgnore]
    public bool Locked
    {
        get => _locked;
        set
        {
            if (_locked == value) return;
            _locked = value;
            OnChanged();
            OnChanged(nameof(Unlocked));
        }
    }

    [JsonIgnore]
    public bool Unlocked => !_locked;

    /// <summary>Odświeża nazwę na liście po zmianie pól serwera.</summary>
    public void RefreshDisplay()
    {
        OnChanged(nameof(DisplayName));
        OnChanged(nameof(Address));
    }

    /// <summary>Niezależna kopia (z tym samym Id) – silnik pracuje na migawce ustawień z chwili startu.</summary>
    public ServerConfig Clone() => new()
    {
        Id = Id, Name = Name, Enabled = Enabled, Host = Host, Port = Port, Mount = Mount,
        Username = Username, Password = Password, PasswordProtected = PasswordProtected,
        UseTls = UseTls, Method = Method, BitrateKbps = BitrateKbps, BitrateMode = BitrateMode, VbrQuality = VbrQuality, Codec = Codec, SampleRate = SampleRate, BitDepth = BitDepth, StationName = StationName,
        Genre = Genre, Description = Description, IsPublic = IsPublic
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class AppSettings
{
    // --- serwery Icecast ---
    public List<ServerConfig> Servers { get; set; } = new();

    // Stary format (jeden serwer) – tylko do wczytania i migracji do listy Servers, nie jest już zapisywany.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Host { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Port { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Mount { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Username { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PasswordProtected { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? UseTls { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Method { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? BitrateKbps { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? StationName { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Genre { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Description { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? IsPublic { get; set; }
    /// <summary>Globalna częstotliwość z wersji, w której była jedna dla wszystkich – przenoszona do serwerów.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? SampleRate { get; set; }

    // --- wygląd ---
    /// <summary>Zapamiętany rozmiar i położenie okna (w jednostkach WPF); 0 / null = brak zapisu, okno startuje domyślnie.</summary>
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool WindowMaximized { get; set; }

    /// <summary>Ciemny motyw okna.</summary>
    public bool DarkTheme { get; set; }

    /// <summary>Język interfejsu: "pl" albo "en"; puste = według języka systemu.</summary>
    public string Language { get; set; } = "";

    /// <summary>Po uruchomieniu programu (i wczytaniu playlist) od razu zacznij nadawanie: połącz z serwerami i odtwarzaj.</summary>
    public bool AutoStart { get; set; }

    /// <summary>Zakres wyszukiwarki nad playlistami: 0 = utwory i foldery, 1 = tylko utwory, 2 = tylko foldery.</summary>
    public int SearchScope { get; set; }

    // --- odtwarzanie ---
    public bool Shuffle { get; set; }
    /// <summary>Ostatnio wybrane sortowanie playlisty, stosowane automatycznie po dodaniu plików/folderów:
    /// 0 = brak, 1 = każdy folder osobno, najnowsze najpierw, 2 = każdy folder osobno, najstarsze najpierw,
    /// 3 = cała playlista, najnowsze najpierw, 4 = cała playlista, najstarsze najpierw.</summary>
    public int AutoSort { get; set; }
    public bool Loop { get; set; } = true;
    /// <summary>Nie dodawaj ponownie plików, które już są na liście (playlista / dżingle) – porównanie po ścieżce.</summary>
    public bool BlockDuplicates { get; set; } = true;
    /// <summary>Limit odtworzeń tego samego utworu z playlisty w ciągu dnia (od północy). Nie dotyczy utworów wybranych ręcznie ani z kolejki.</summary>
    public bool LimitPerDayEnabled { get; set; }
    public int MaxPlaysPerDay { get; set; } = 2;
    /// <summary>Limit odtworzeń tego samego utworu z playlisty w ciągu tygodnia (od poniedziałku).</summary>
    public bool LimitPerWeekEnabled { get; set; }
    public int MaxPlaysPerWeek { get; set; } = 5;
    public bool LocalMonitor { get; set; }
    /// <summary>Głośność wyjścia strumienia (suwak 0–100 %).</summary>
    public int OutputVolume { get; set; } = 100;

    // --- dźwięk ---
    public bool NormalizeEnabled { get; set; } = true;
    public int TargetLufs { get; set; } = -16;
    public int MaxBoostDb { get; set; } = 12;
    public bool LimiterEnabled { get; set; } = true;
    /// <summary>Długość miksu (przenikania) między utworami w sekundach; 0 = wyłączony.</summary>
    public double CrossfadeSeconds { get; set; }
    /// <summary>Korektor 5-pasmowy włączony.</summary>
    public bool EqEnabled { get; set; } = true;
    /// <summary>Wzmocnienia pasm korektora w dB (60 Hz, 250 Hz, 1 kHz, 4 kHz, 12 kHz), zakres ±12.</summary>
    public List<int> EqBands { get; set; } = new() { 0, 0, 0, 0, 0 };
    /// <summary>Imager / poszerzacz stereo włączony.</summary>
    public bool StereoEnabled { get; set; }
    /// <summary>Szerokość obrazu stereo w procentach: 0 = mono, 100 = bez zmian, 200 = dwukrotnie szerzej.</summary>
    public int StereoWidth { get; set; } = 130;
    /// <summary>Mono basu: składowa różnicowa (S) poniżej częstotliwości granicznej jest usuwana – niskie tony zostają w środku.</summary>
    public bool StereoBassMono { get; set; } = true;
    /// <summary>Częstotliwość graniczna mono basu w Hz (80 / 120 / 160 / 200).</summary>
    public int StereoBassHz { get; set; } = 120;
    /// <summary>Czy miksować też z dżinglami (domyślnie dżingle wchodzą "na twardo").</summary>
    public bool CrossfadeJingles { get; set; }
    /// <summary>Styl przenikania: 0 = płynne (equal-power: poprzedni cichnie, następny narasta),
    /// 1 = nakładanie bez zmiany głośności (oba z pełną głośnością), 2 = nakładanie tylko przy dżinglach (utwory płynnie).</summary>
    public int CrossfadeStyle { get; set; }

    // --- fade in / fade out (przejścia bez miksu) ---
    /// <summary>Narastanie głośności na początku utworu w sekundach; 0 = wyłączone.</summary>
    public double FadeInSeconds { get; set; }
    /// <summary>Wyciszanie końcówki utworu w sekundach; 0 = wyłączone.</summary>
    public double FadeOutSeconds { get; set; }
    /// <summary>Stosuj fade także do dżingli (domyślnie dżingle grają bez fade).</summary>
    public bool FadeJingles { get; set; }
    /// <summary>Przy ręcznym pominięciu utworu wycisz go (fade out) zamiast ucinać od razu.</summary>
    public bool FadeOnSkip { get; set; }

    // --- przycinanie ciszy na początku i końcu utworów ---
    /// <summary>Pomijaj ciszę na początku i na końcu utworów (ponad ustawiony limit). Nie dotyczy dżingli – one mają osobną opcję.</summary>
    public bool TrimSilence { get; set; }
    /// <summary>Przy włączonym przycinaniu ciszy w utworach: pomijaj ciszę na początku utworu.</summary>
    public bool TrimSilenceStart { get; set; } = true;
    /// <summary>Przy włączonym przycinaniu ciszy w utworach: pomijaj ciszę na końcu utworu.</summary>
    public bool TrimSilenceEnd { get; set; } = true;
    /// <summary>Przycinaj ciszę w dżinglach (początek i koniec) oraz na styku dżingla z utworami (koniec utworu przed dżinglem, początek utworu po nim).</summary>
    public bool TrimJingleSilence { get; set; } = true;
    /// <summary>Próg ciszy w dBFS (względem sygnału z pliku): cichsze niż to = cisza. Używany, gdy automatyczny próg jest wyłączony.</summary>
    public int SilenceThresholdDb { get; set; } = -50;
    /// <summary>Automatyczne wykrywanie ciszy: próg dobierany osobno dla każdego pliku (poziom utworu i szum tła na początku/końcu).</summary>
    public bool SilenceAutoThreshold { get; set; } = true;
    /// <summary>
    /// Ile ciszy usunąć z początku i z końca utworu (s): usuwane jest tyle, ile ustawiono (ale nie więcej, niż jest ciszy);
    /// 0 = nic, -1 = całą ciszę (zostaje tylko ok. 0,05 s, żeby nie trzaskało).
    /// </summary>
    public double SilenceRemoveSeconds { get; set; } = -1;

    // --- dżingle ---
    public bool JingleByMinutes { get; set; }
    public int JingleMinutes { get; set; } = 15;
    public bool JingleByTracks { get; set; } = true;
    public int JingleTracks { get; set; } = 4;
    public bool JingleRandom { get; set; } = true;
    /// <summary>Nie wysyłaj do serwerów tytułu/tagów dżingla (\"Now playing\"); w czasie dżingla zostaje poprzedni opis.</summary>
    public bool HideJingleMetadata { get; set; }

    // --- edycja tagów ---
    /// <summary>Przy zapisie tagów zachowaj datę modyfikacji pliku (żeby nie psuć sortowania playlisty po dacie).</summary>
    public bool PreserveDateOnTagEdit { get; set; } = true;

    // --- listy ---
    /// <summary>Stary format (jedna playlista) – tylko do wczytania i migracji, nie jest już zapisywany.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Playlist { get; set; }
    public List<PlaylistData> Playlists { get; set; } = new();
    /// <summary>Kolejka "zagraj jako następne" (ścieżki plików).</summary>
    public List<string> Queue { get; set; } = new();
    /// <summary>Indeks playlisty, która jest na antenie.</summary>
    public int ActivePlaylist { get; set; }
    /// <summary>Indeks zakładki otwartej w oknie.</summary>
    public int SelectedPlaylist { get; set; }
    public List<string> Jingles { get; set; } = new();
    /// <summary>Harmonogram: zaplanowane odtworzenia plików o zadanej dacie i godzinie.</summary>
    public List<ScheduleEntry> Schedule { get; set; } = new();
}

public sealed class PlaylistData
{
    public string Name { get; set; } = "Playlista";
    public List<string> Tracks { get; set; } = new();
}
