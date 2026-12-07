using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;

namespace RadioBroadcaster;

public partial class MainWindow : Window
{
    private static readonly string[] AudioExtensions = { ".mp3", ".flac", ".wav", ".m4a", ".aac", ".wma" };

    private readonly AppSettings _settings = SettingsStore.Load();
    private readonly ObservableCollection<TrackItem> _queue = new();
    private readonly PlayCounts _playCounts = new();
    private readonly ObservableCollection<HistoryEntry> _history = new();   // najnowsze na początku
    private const int MaxHistoryRows = 1000;
    private readonly List<PlaylistTab> _tabs = new();
    private PlaylistTab _airTab = null!;   // playlista, z której gra antena
    private readonly ObservableCollection<TrackItem> _jingles = new();
    private readonly RadioScheduler _scheduler;
    private readonly BroadcastEngine _engine = new();
    private readonly DispatcherTimer _nextTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool? _onAir;
    private readonly ObservableCollection<ServerConfig> _servers = new();
    private ServerConfig? _editingServer;        // serwer, którego dane są teraz w formularzu
    private bool _loadingServerForm;             // trwa wczytywanie formularza – nie zapisuj zmian z powrotem
    private readonly Slider[] _eqSliders = new Slider[Equalizer.Bands];
    private readonly TextBlock[] _eqTexts = new TextBlock[Equalizer.Bands];

    public MainWindow()
    {
        ThemeManager.Apply(_settings.DarkTheme);
        Loc.SetLanguage(string.IsNullOrEmpty(_settings.Language) ? Loc.SystemDefault : _settings.Language);
        InitializeComponent();
        Title = AppInfo.WindowTitle;   // nazwa + wersja na pasku tytułu
        RestoreWindowBounds();
        ThemeManager.Track(this);

        BuildEqualizer();
        BuildStereoControls();
        BuildSearchControls();
        TargetSlider.ValueChanged += (_, e) => TargetText.Text = $"{(int)Math.Round(e.NewValue)} LUFS";
        MethodBox.ItemsSource = new[] { "PUT", "SOURCE" };
        BitrateBox.ItemsSource = new[] { 96, 128, 160, 192, 224, 256, 320 };
        BitrateModeBox.ItemsSource = new[] { "CBR – stały bitrate", "VBR – zmienny bitrate" };
        VbrQualityBox.ItemsSource = new[]
        {
            "V0 – najwyższa jakość", "V1 – bardzo wysoka", "V2 – wysoka", "V3", "V4 – dobra",
            "V5", "V6", "V7 – średnia", "V8", "V9 – najniższa"
        };
        CodecBox.ItemsSource = new[] { "MP3", "AAC", "FLAC" };
        BitDepthBox.ItemsSource = new[] { "16 bit", "24 bit" };
        BitDepthBox.SelectedIndex = 0;
        UpdateRateItems();
        BoostBox.ItemsSource = new[] { 0, 3, 6, 9, 12, 15 };
        CrossfadeBox.ItemsSource = CrossfadeValues;
        CrossfadeStyleBox.ItemsSource = new[]
        {
            "Płynne (equal-power)",
            "Nakładanie – bez zmiany głośności",
            "Nakładanie tylko z dżinglami"
        };
        FadeInBox.ItemsSource = FadeValues;
        FadeOutBox.ItemsSource = FadeValues;
        SilenceThrBox.ItemsSource = SilenceThresholds;
        SilenceKeepBox.ItemsSource = SilenceRemoveLabels;
        JingleBox.ItemsSource = _jingles;
        InitSchedule();
        MenuCopyTo.SubmenuOpened += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, MenuCopyTo)) FillCopyMenu(MenuCopyTo, SelectedTab);
        };

        foreach (var sv in _settings.Servers) _servers.Add(sv);
        ServerList.ItemsSource = _servers;

        QueueBox.ItemsSource = _queue;
        SeekArea.ToolTip = _seekTip;
        _seekTip.Content = Loc.T("Kliknij lub przeciągnij, aby przewinąć bieżący utwór");
        AttachTagMenu(QueueBox);
        AttachTagMenu(JingleBox);
        HistoryBox.ItemsSource = _history;
        HistoryInfo.Text += $"\nPlik: {HistoryStore.FilePath}";
        _queue.CollectionChanged += (_, _) => ScheduleSummaryUpdate();

        PreviewKeyDown += (_, e) =>
        {
            // Ctrl+F: kursor do wyszukiwarki
            if (e.Key == System.Windows.Input.Key.F && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control)
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
                e.Handled = true;
            }
        };

        BuildTabs();
        PlaylistTabs.SelectionChanged += (_, e) =>
        {
            // SelectionChanged z list wewnątrz zakładek też tu dociera – interesuje nas tylko zmiana zakładki
            if (ReferenceEquals(e.OriginalSource, PlaylistTabs)) ScheduleSummaryUpdate();
        };
        ScheduleSummaryUpdate();
        _playCounts.Load();
        _scheduler = new RadioScheduler(_airTab.Tracks, _jingles, _queue, _settings) { Counts = _playCounts, Log = AppendLog };

        // silnik prosi o następny element z wątku roboczego -> przełączamy na UI
        _engine.NextProvider = () => Dispatcher.Invoke(() =>
        {
            ReadFromUi();
            return _scheduler.Next();
        });

        _engine.Log += m => Dispatcher.InvokeAsync(() => AppendLog(m));
        _engine.StatusChanged += OnStatusChanged;
        _engine.ServerStatusChanged += OnServerStatusChanged;
        _engine.NowPlayingChanged += OnNowPlayingChanged;
        _engine.Played += item => Dispatcher.InvokeAsync(() => AddHistory(item));
        _engine.Progress += OnProgress;
        _engine.ListenersChanged += OnListenersChanged;
        _engine.EpochProvider = () => _scheduler.Epoch;
        _engine.UpcomingProvider = n => Dispatcher.Invoke(() =>
            (IReadOnlyList<string>)_scheduler.PeekUpcomingTracks(n).Select(t => t.Path).ToList());

        VolumeSlider.ValueChanged += Volume_Changed;

        // podgląd „Następny” odświeżamy co sekundę – obejmuje zmiany kolejki, sortowanie, dżingle itd.
        _nextTimer.Tick += (_, _) =>
        {
            UpdateNext();
            try { CheckSchedule(); }
            catch (Exception ex) { AppendLog("Harmonogram – błąd: " + ex.Message); }
        };
        _nextTimer.Start();
    }

    // ------------------------------------------------------------ ustawienia <-> UI

    /// <summary>
    /// Najniższe okno, w którym kolumna przycisków playlisty jest widoczna w całości (bez paska przewijania):
    /// wysokość okna zmienia się 1:1 z wysokością tej kolumny, więc wystarczy dodać brakującą różnicę.
    /// Liczone z faktycznego układu, więc działa przy dowolnym skalowaniu ekranu i czcionek.
    /// </summary>
    private void LockMinHeightToButtons()
    {
        if (WindowState != WindowState.Normal && ActualHeight <= 0) return;
        PlaylistButtonsPanel.UpdateLayout();
        double needed = PlaylistButtonsPanel.DesiredSize.Height;     // tyle potrzebują przyciski
        double have = PlaylistButtonsScroll.ActualHeight;            // tyle miejsca mają teraz
        if (needed <= 0 || have <= 0) return;
        double minHeight = Math.Ceiling(ActualHeight + (needed - have));
        MinHeight = Math.Max(MinHeight, minHeight);
        if (Height < MinHeight) Height = MinHeight;
    }

    // ------------------------------------------------------------ język interfejsu

    private bool _localizing;
    private readonly Dictionary<ComboBox, string[]> _comboOriginals = new();
    private string? _lastStatus;

    /// <summary>Podstawia tłumaczenia do list rozwijanych z tekstami z kodu; zaznaczone pozycje zostają bez zmian.</summary>
    private void LocalizeCombos()
    {
        bool prevForm = _loadingServerForm;
        _localizing = true;
        _loadingServerForm = true;
        try
        {
            foreach (var box in new[] { BitrateModeBox, VbrQualityBox, CrossfadeStyleBox, SilenceKeepBox, SearchScopeBox, ScheduleModeBox, ScheduleRepeatBox })
            {
                if (!_comboOriginals.TryGetValue(box, out var pl))
                {
                    if (box.ItemsSource is not IEnumerable<string> src) continue;
                    _comboOriginals[box] = pl = src.ToArray();
                }
                int idx = box.SelectedIndex;
                box.ItemsSource = pl.Select(Loc.T).ToArray();
                box.SelectedIndex = idx;
            }
        }
        finally
        {
            _localizing = false;
            _loadingServerForm = prevForm;
        }
    }

    private void Language_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string lang) SetLanguage(lang);
    }

    private void SetLanguage(string lang)
    {
        var errors = new List<string>();
        void Step(string name, Action action)
        {
            try { action(); }
            catch (Exception ex) { errors.Add($"{name}: {ex.GetType().Name}: {ex.Message}"); }
        }

        Step("language", () =>
        {
            Loc.SetLanguage(lang);
            _settings.Language = Loc.Language;
            LangPl.IsChecked = !Loc.IsEnglish;
            LangEn.IsChecked = Loc.IsEnglish;
        });

        // najpierw teksty całego okna (menu, zakładki, podpowiedzi), dopiero potem to, co ustawia kod
        Step("apply", () => Loc.Apply(this));
        Step("combos", LocalizeCombos);

        // teksty ustawiane z kodu – odśwież w nowym języku
        Step("controls", UpdateControls);
        Step("summaries", UpdateSummaries);
        Step("next", UpdateNext);
        Step("servers", () => ServerList.Items.Refresh());
        Step("schedule", () => ScheduleList.Items.Refresh());
        Step("status", () => { if (_lastStatus != null) OnStatusChanged(_lastStatus); });
        Step("bitrate", UpdateBitrateModeUi);
        Step("save", SaveSettings);

        if (errors.Count > 0)
            AppendLog("Language switch error: " + string.Join(" | ", errors));
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        LangPl.IsChecked = !Loc.IsEnglish;
        LangEn.IsChecked = Loc.IsEnglish;
        LocalizeCombos();
        Loc.Apply(this);
        ApplyToUi();

        // po pierwszym ułożeniu okna ustal minimalną wysokość tak, by kolumna przycisków playlisty mieściła się w całości
        Dispatcher.BeginInvoke(new Action(LockMinHeightToButtons), DispatcherPriority.ContextIdle);

        // zakładki powstały w konstruktorze (puste) – tu wczytujemy do nich utwory
        var tabs = _tabs.ToList();
        // istnienie plików sprawdza dopiero AddTracksAsync (w tle) – tu nie blokujemy okna dyskiem / siecią
        var saved = _settings.Playlists.Select(p => p.Tracks.ToList()).ToList();
        var jingles = _settings.Jingles.ToList();

        for (int i = 0; i < tabs.Count && i < saved.Count; i++)
            await AddTracksAsync(saved[i], tabs[i].Tracks);

        await AddTracksAsync(jingles, _jingles);
        await AddTracksAsync(_settings.Queue.ToList(), _queue);

        _startupLoaded = true;   // od teraz dodawanie plików zapisuje playlisty od razu

        var recent = await Task.Run(() => HistoryStore.LoadRecent(MaxHistoryRows));
        foreach (var entry in recent)
            _history.Insert(0, entry);

        // Autostart: playlisty są już wczytane, więc od razu włączamy nadawanie i Play (jak po kliknięciu obu przycisków).
        // Najpierw nadawanie – dzięki temu pierwszy utwór czeka na połączenie z serwerem i słuchacze nie tracą jego początku.
        if (_settings.AutoStart && PlayButton.IsEnabled && !_engine.IsPlaying && !_engine.IsBroadcasting)
        {
            AppendLog("Autostart: włączam nadawanie i odtwarzanie.");
            if (StartBroadcastCore()) StartPlayCore();
        }
    }

    private void ApplyToUi()
    {
        ServerList.SelectedIndex = 0;   // wczytuje formularz pierwszego serwera

        ShuffleCheck.IsChecked = _settings.Shuffle;
        LoopCheck.IsChecked = _settings.Loop;
        NoDupCheck.IsChecked = _settings.BlockDuplicates;
        LimitDayCheck.IsChecked = _settings.LimitPerDayEnabled;
        LimitDayBox.Text = _settings.MaxPlaysPerDay.ToString();
        LimitWeekCheck.IsChecked = _settings.LimitPerWeekEnabled;
        LimitWeekBox.Text = _settings.MaxPlaysPerWeek.ToString();
        MonitorCheck.IsChecked = _settings.LocalMonitor;
        VolumeSlider.Value = Math.Clamp(_settings.OutputVolume, 0, 100);
        DarkCheck.IsChecked = _settings.DarkTheme;
        AutoStartCheck.IsChecked = _settings.AutoStart;

        // autostart z Windows: stan bierzemy z rejestru (źródło prawdy); jeśli program przeniesiono, poprawiamy ścieżkę we wpisie
        WindowsStartup.RefreshPath();
        WinStartCheck.IsChecked = WindowsStartup.IsEnabled();

        SearchScopeBox.SelectedIndex = Math.Clamp(_settings.SearchScope, 0, 2);

        StereoEnableCheck.IsChecked = _settings.StereoEnabled;
        StereoWidthSlider.Value = Math.Clamp(_settings.StereoWidth, StereoImager.MinWidthPercent, StereoImager.MaxWidthPercent);
        StereoBassMonoCheck.IsChecked = _settings.StereoBassMono;
        StereoBassHzBox.SelectedItem = StereoImager.BassMonoFrequencies.Contains(_settings.StereoBassHz) ? _settings.StereoBassHz : 120;
        ApplyStereo();

        EqEnableCheck.IsChecked = _settings.EqEnabled;
        for (int i = 0; i < Equalizer.Bands; i++)
            _eqSliders[i].Value = i < _settings.EqBands.Count ? Math.Clamp(_settings.EqBands[i], -Equalizer.MaxDb, Equalizer.MaxDb) : 0;
        ApplyEq();

        JMinCheck.IsChecked = _settings.JingleByMinutes;
        JMinBox.Text = _settings.JingleMinutes.ToString();
        JTrkCheck.IsChecked = _settings.JingleByTracks;
        JTrkBox.Text = _settings.JingleTracks.ToString();
        JRandomCheck.IsChecked = _settings.JingleRandom;
        JHideMetaCheck.IsChecked = _settings.HideJingleMetadata;

        NormCheck.IsChecked = _settings.NormalizeEnabled;
        TargetSlider.Value = Math.Clamp(_settings.TargetLufs, -30, -8);
        TargetText.Text = $"{(int)Math.Round(TargetSlider.Value)} LUFS";
        BoostBox.SelectedItem = _settings.MaxBoostDb;
        if (BoostBox.SelectedItem == null) BoostBox.SelectedItem = 12;
        LimiterCheck.IsChecked = _settings.LimiterEnabled;
        CrossfadeBox.SelectedItem = Snap(CrossfadeValues, _settings.CrossfadeSeconds);
        CrossfadeJingleCheck.IsChecked = _settings.CrossfadeJingles;
        CrossfadeStyleBox.SelectedIndex = Math.Clamp(_settings.CrossfadeStyle, 0, 2);
        FadeInBox.SelectedItem = Snap(FadeValues, _settings.FadeInSeconds);
        FadeOutBox.SelectedItem = Snap(FadeValues, _settings.FadeOutSeconds);
        FadeJingleCheck.IsChecked = _settings.FadeJingles;
        FadeSkipCheck.IsChecked = _settings.FadeOnSkip;
        TrimSilenceCheck.IsChecked = _settings.TrimSilence;
        TrimSilenceStartCheck.IsChecked = _settings.TrimSilenceStart;
        TrimSilenceEndCheck.IsChecked = _settings.TrimSilenceEnd;
        TrimJingleSilenceCheck.IsChecked = _settings.TrimJingleSilence;
        SilenceAutoCheck.IsChecked = _settings.SilenceAutoThreshold;
        SilenceThrBox.IsEnabled = !_settings.SilenceAutoThreshold;
        SilenceThrBox.SelectedItem = SilenceThresholds.Contains(_settings.SilenceThresholdDb) ? _settings.SilenceThresholdDb : -50;
        SilenceKeepBox.SelectedIndex = Array.IndexOf(SilenceRemoveValues, Snap(SilenceRemoveValues, _settings.SilenceRemoveSeconds));
        UpdateControls();
    }

    private void ReadFromUi()
    {
        CommitServerForm();
        _settings.Servers = _servers.ToList();

        _settings.Shuffle = ShuffleCheck.IsChecked == true;
        _settings.Loop = LoopCheck.IsChecked == true;
        _settings.BlockDuplicates = NoDupCheck.IsChecked == true;
        _settings.LimitPerDayEnabled = LimitDayCheck.IsChecked == true;
        _settings.MaxPlaysPerDay = ParseInt(LimitDayBox.Text, _settings.MaxPlaysPerDay, 1, 1000);
        _settings.LimitPerWeekEnabled = LimitWeekCheck.IsChecked == true;
        _settings.MaxPlaysPerWeek = ParseInt(LimitWeekBox.Text, _settings.MaxPlaysPerWeek, 1, 1000);
        _settings.LocalMonitor = MonitorCheck.IsChecked == true;
        _settings.OutputVolume = (int)Math.Round(VolumeSlider.Value);
        _settings.DarkTheme = DarkCheck.IsChecked == true;
        _settings.AutoStart = AutoStartCheck.IsChecked == true;
        _settings.EqEnabled = EqEnableCheck.IsChecked == true;
        _settings.EqBands = _eqSliders.Select(s => (int)Math.Round(s.Value)).ToList();
        _settings.SearchScope = Math.Clamp(SearchScopeBox.SelectedIndex, 0, 2);
        _settings.StereoEnabled = StereoEnableCheck.IsChecked == true;
        _settings.StereoWidth = (int)Math.Round(StereoWidthSlider.Value);
        _settings.StereoBassMono = StereoBassMonoCheck.IsChecked == true;
        _settings.StereoBassHz = StereoBassHzBox.SelectedItem is int hz ? hz : 120;

        _settings.JingleByMinutes = JMinCheck.IsChecked == true;
        _settings.JingleMinutes = ParseInt(JMinBox.Text, _settings.JingleMinutes, 1, 1440);
        _settings.JingleByTracks = JTrkCheck.IsChecked == true;
        _settings.JingleTracks = ParseInt(JTrkBox.Text, _settings.JingleTracks, 1, 1000);
        _settings.JingleRandom = JRandomCheck.IsChecked == true;
        _settings.HideJingleMetadata = JHideMetaCheck.IsChecked == true;

        _settings.NormalizeEnabled = NormCheck.IsChecked == true;
        _settings.TargetLufs = (int)Math.Round(TargetSlider.Value);
        _settings.MaxBoostDb = BoostBox.SelectedItem is int mb ? mb : 12;
        _settings.LimiterEnabled = LimiterCheck.IsChecked == true;
        _settings.CrossfadeSeconds = CrossfadeBox.SelectedItem is double cf ? cf : 0;
        _settings.CrossfadeJingles = CrossfadeJingleCheck.IsChecked == true;
        _settings.CrossfadeStyle = Math.Max(0, CrossfadeStyleBox.SelectedIndex);
        _settings.FadeInSeconds = FadeInBox.SelectedItem is double fi ? fi : 0;
        _settings.FadeOutSeconds = FadeOutBox.SelectedItem is double fo ? fo : 0;
        _settings.FadeJingles = FadeJingleCheck.IsChecked == true;
        _settings.FadeOnSkip = FadeSkipCheck.IsChecked == true;
        _settings.TrimSilence = TrimSilenceCheck.IsChecked == true;
        _settings.TrimSilenceStart = TrimSilenceStartCheck.IsChecked == true;
        _settings.TrimSilenceEnd = TrimSilenceEndCheck.IsChecked == true;
        _settings.TrimJingleSilence = TrimJingleSilenceCheck.IsChecked == true;
        _settings.SilenceAutoThreshold = SilenceAutoCheck.IsChecked == true;
        _settings.SilenceThresholdDb = SilenceThrBox.SelectedItem is int st ? st : -50;
        int silenceIdx = SilenceKeepBox.SelectedIndex;
        _settings.SilenceRemoveSeconds = silenceIdx >= 0 && silenceIdx < SilenceRemoveValues.Length ? SilenceRemoveValues[silenceIdx] : -1;
    }

    /// <summary>Automatyczny próg ciszy włączony → ręczny wybór progu jest nieaktywny.</summary>
    private void SilenceAuto_Changed(object sender, RoutedEventArgs e)
    {
        if (SilenceThrBox != null) SilenceThrBox.IsEnabled = SilenceAutoCheck.IsChecked != true;
    }

    /// <summary>Progi ciszy (dBFS) do wyboru.</summary>
    private static readonly int[] SilenceThresholds = { -40, -45, -50, -55, -60, -70 };

    /// <summary>Ile ciszy usunąć na początku i końcu utworu: całą (−1), nic (0) albo tyle sekund.</summary>
    private static readonly double[] SilenceRemoveValues = new double[] { -1, 0 }.Concat(Steps(0.5, 5, 0.5)).ToArray();

    /// <summary>Opisy do listy „Usuń ciszę” (w tej samej kolejności co <see cref="SilenceRemoveValues"/>).</summary>
    private static readonly string[] SilenceRemoveLabels = SilenceRemoveValues
        .Select(v => v < 0 ? "całą" : v == 0 ? "nic (0)" : v.ToString("0.#", System.Globalization.CultureInfo.CurrentCulture))
        .ToArray();

    /// <summary>Długość miksu (przenikania) w sekundach, co 0,5 s.</summary>
    private static readonly double[] CrossfadeValues = Steps(0, 12, 0.5);

    private static double[] Steps(double from, double to, double step) =>
        Enumerable.Range(0, (int)Math.Round((to - from) / step) + 1).Select(i => from + i * step).ToArray();

    /// <summary>Najbliższa wartość z listy (stare ustawienia, np. 0,25 s lub 7 s, zaokrąglają się do dostępnych kroków).</summary>
    private static double Snap(double[] values, double v) =>
        values.OrderBy(x => Math.Abs(x - v)).First();

    /// <summary>Dostępne długości fade in / fade out (s); 0 = wyłączone.</summary>
    private static readonly double[] FadeValues = Steps(0, 10, 0.5);

    private void ResetPlayCounts_Click(object sender, RoutedEventArgs e)
    {
        if (Loc.Msg(this, "Wyzerować liczniki odtworzeń (dzienne i tygodniowe) wszystkich utworów?",
                "Radio Broadcaster", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _playCounts.Clear();
        AppendLog("Liczniki odtworzeń wyzerowane.");
    }

    private static int ParseInt(string text, int fallback, int min, int max) =>
        int.TryParse(text.Trim(), out int v) ? Math.Clamp(v, min, max) : fallback;

    private void About_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            new AboutWindow(this).ShowDialog();
        }
        catch (Exception ex)
        {
            // okno informacyjne nie może zabić programu na antenie
            AppendLog("Nie można otworzyć okna „O programie”: " + ex.Message);
        }
    }

    /// <summary>Przywraca rozmiar (i położenie, jeśli mieści się na jakimś ekranie) z ostatniego uruchomienia.</summary>
    private void RestoreWindowBounds()
    {
        if (_settings.WindowWidth <= 0 || _settings.WindowHeight <= 0) return;

        double vsW = SystemParameters.VirtualScreenWidth, vsH = SystemParameters.VirtualScreenHeight;
        Width = Math.Clamp(_settings.WindowWidth, MinWidth, Math.Max(MinWidth, vsW));
        Height = Math.Clamp(_settings.WindowHeight, MinHeight, Math.Max(MinHeight, vsH));

        if (_settings.WindowLeft is double left && _settings.WindowTop is double top)
        {
            // pasek tytułu musi być widoczny na którymś ekranie (np. po odłączeniu monitora okno wraca na środek)
            double vsL = SystemParameters.VirtualScreenLeft, vsT = SystemParameters.VirtualScreenTop;
            bool visible = left + Width > vsL + 80 && left < vsL + vsW - 80 && top >= vsT - 10 && top < vsT + vsH - 60;
            if (visible)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }

        if (_settings.WindowMaximized) WindowState = WindowState.Maximized;
    }

    private void CaptureWindowBounds()
    {
        if (!IsLoaded) return;

        _settings.WindowMaximized = WindowState == WindowState.Maximized;
        var r = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (r.IsEmpty || double.IsNaN(r.Left) || double.IsNaN(r.Width) || r.Width <= 0 || r.Height <= 0) return;

        _settings.WindowWidth = r.Width;
        _settings.WindowHeight = r.Height;
        _settings.WindowLeft = r.Left;
        _settings.WindowTop = r.Top;
    }

    private void SaveSettings()
    {
        ReadFromUi();
        CaptureWindowBounds();
        _settings.Queue = _queue.Select(t => t.Path).ToList();
        _settings.Playlist = null;
        _settings.Playlists = _tabs
            .Select(t => new PlaylistData { Name = t.Name, Tracks = t.Tracks.Select(x => x.Path).ToList() })
            .ToList();
        _settings.ActivePlaylist = Math.Max(0, _tabs.IndexOf(_airTab));
        _settings.SelectedPlaylist = Math.Max(0, PlaylistTabs.SelectedIndex);
        _settings.Jingles = _jingles.Select(t => t.Path).ToList();
        _settings.Schedule = _schedule.ToList();
        SettingsStore.Save(_settings);
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        SaveSettings();
        _engine.RequestStop();
    }

    // ------------------------------------------------------------ menu główne

    private void MenuExit_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>„Sortuj…” z menu otwiera to samo menu wyboru co przycisk „Sortuj ▾” (przy tym przycisku).</summary>
    private void MenuSort_Click(object sender, RoutedEventArgs e) => Sort_Click(SortButton, e);

    private void MenuSearch_Click(object sender, RoutedEventArgs e)
    {
        // po zamknięciu menu WPF oddaje fokus poprzedniemu elementowi, więc ustawiamy go dopiero po chwili
        Dispatcher.BeginInvoke(new Action(() =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        }), DispatcherPriority.Background);
    }

    /// <summary>Przy otwarciu menu „Nadawanie” pozycje odzwierciedlają stan przycisków (Play / Stop / Następny / nadawanie).</summary>
    private void MenuBroadcast_SubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MenuBroadcast)) return;   // zdarzenie wraca też z podmenu
        MenuPlay.IsEnabled = PlayButton.IsEnabled;
        MenuStop.IsEnabled = StopButton.IsEnabled;
        MenuSkip.IsEnabled = SkipButton.IsEnabled;
        MenuBroadcastToggle.IsEnabled = BroadcastButton.IsEnabled;
        MenuBroadcastToggle.Header = Loc.T(_engine.IsBroadcasting ? "_Wyłącz nadawanie" : "_Włącz nadawanie");
    }

    /// <summary>Menu „Ustawienia”: przejście do zakładki po prawej stronie (nazwa zakładki w Tag).</summary>
    private void MenuGoTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string name } && FindName(name) is TabItem tab)
            SettingsTabs.SelectedItem = tab;
    }

    // ------------------------------------------------------------ sterowanie nadawaniem

    private bool _busy;   // trwa asynchroniczna zmiana stanu (Stop / wyłączenie nadawania / serwera) – blokuje kolejne kliknięcia

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UpdateControls();
    }

    /// <summary>
    /// Play: zaczyna odtwarzać playlistę. Nie łączy z serwerami – nadawanie ma osobny przycisk.
    /// Bez nadawania muzykę słychać w odsłuchu lokalnym.
    /// </summary>
    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _engine.IsPlaying) return;
        StartPlayCore();
    }

    private void StartPlayCore()
    {
        ReadFromUi();

        if (_airTab.Tracks.Count == 0)
            AppendLog($"Playlista „{_airTab.Name}” jest pusta – będzie nadawana cisza, dopóki nie dodasz utworów.");

        SaveSettings();
        _scheduler.Reset();
        _engine.LocalMonitor = MonitorCheck.IsChecked == true;
        if (!_engine.IsBroadcasting && !_engine.LocalMonitor)
            AppendLog("Odtwarzanie bez nadawania i bez odsłuchu lokalnego – nic nie będzie słychać. " +
                      "Zaznacz „Odsłuch lokalny” albo włącz nadawanie.");

        _engine.StartPlayback(_settings);
        UpdateControls();
    }

    /// <summary>Stop: zatrzymuje odtwarzanie. Włączone nadawanie zostaje (serwery dostają ciszę).</summary>
    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        SetBusy(true);
        try
        {
            await _engine.StopPlaybackAsync();
        }
        finally
        {
            TrackProgress.Value = 0;
            TimeText.Text = "0:00 / 0:00";
            _busy = false;
            UpdateControls();
            UpdateNext();
        }
    }

    /// <summary>Włącz / wyłącz nadawanie – niezależnie od Play / Stop.</summary>
    private async void Broadcast_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        if (_engine.IsBroadcasting)
        {
            SetBusy(true);
            try
            {
                await _engine.StopBroadcastAsync();
            }
            finally
            {
                SetBusy(false);
            }
        }
        else
        {
            StartBroadcastCore();
        }
    }

    /// <summary>Sprawdza serwery i włącza nadawanie. Zwraca false, gdy się nie udało (komunikat jest już pokazany).</summary>
    private bool StartBroadcastCore()
    {
        ReadFromUi();
        if (!ValidateServers()) return false;

        SaveSettings();
        bool ok = _engine.StartBroadcast(_settings);
        UpdateControls();
        return ok;
    }

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        _scheduler.Resume();
        _engine.Skip();
    }

    private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        VolumeText.Text = $"{(int)Math.Round(e.NewValue)}%";
        _engine.Volume = e.NewValue / 100.0;
    }

    private void Monitor_Changed(object sender, RoutedEventArgs e)
    {
        _engine.LocalMonitor = MonitorCheck.IsChecked == true;
    }

    // ------------------------------------------------------------ podsumowania (liczba plików, łączny czas)

    private bool _summaryPending;

    /// <summary>Odświeża podsumowania po chwili (jedno przeliczenie na serię zmian, np. przy dodawaniu folderu).</summary>
    private void ScheduleSummaryUpdate()
    {
        if (_summaryPending) return;
        _summaryPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _summaryPending = false;
            UpdateSummaries();
        }));
    }

    private void UpdateSummaries()
    {
        if (_tabs.Count > 0)
        {
            var all = SelectedTab.Tracks;
            IEnumerable<TrackItem> tracks = SearchActive ? all.Where(Matches) : all;
            long ticks = 0;
            int unknown = 0;
            int count = 0;
            foreach (var t in tracks)
            {
                count++;
                if (t.Duration > TimeSpan.Zero) ticks += t.Duration.Ticks;
                else unknown++;
            }

            PlaylistSummary.Text = Loc.T((SearchActive ? $"Znaleziono: {count} z {all.Count}" : $"Plików: {count}") +
                                   $"   ·   Łączny czas: {FmtTotal(TimeSpan.FromTicks(ticks))}" +
                                   (unknown > 0 ? $"   (bez znanej długości: {unknown})" : ""));

            if (SearchActive) RefreshHeaders();   // liczniki trafień w nagłówkach zakładek
        }

        long qTicks = 0;
        int qUnknown = 0;
        foreach (var t in _queue)
        {
            if (t.Duration > TimeSpan.Zero) qTicks += t.Duration.Ticks;
            else qUnknown++;
        }

        string qTotal = FmtTotal(TimeSpan.FromTicks(qTicks));
        QueueTab.Header = Loc.T(_queue.Count == 0 ? "Kolejka (0)" : $"Kolejka ({_queue.Count} · {qTotal})");
        QueueSummary.Text = Loc.T(_queue.Count == 0
            ? "W kolejce: 0 utw."
            : $"W kolejce: {_queue.Count} utw.   ·   Łączny czas: {qTotal}" +
              (qUnknown > 0 ? $"   (bez znanej długości: {qUnknown})" : ""));
    }

    /// <summary>Łączny czas (godziny mogą przekraczać 24): "h:mm:ss", a poniżej godziny "m:ss".</summary>
    private static string FmtTotal(TimeSpan t)
    {
        int h = (int)t.TotalHours;
        return h >= 1 ? $"{h}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    // ------------------------------------------------------------ serwery

    private void LoadServerForm(ServerConfig sv)
    {
        _loadingServerForm = true;
        try
        {
            NameBox.Text = sv.Name;
            HostBox.Text = sv.Host;
            PortBox.Text = sv.Port.ToString();
            MountBox.Text = sv.Mount;
            UserBox.Text = sv.Username;
            PassBox.Password = sv.Password;
            MethodBox.SelectedItem = string.Equals(sv.Method, "SOURCE", StringComparison.OrdinalIgnoreCase) ? "SOURCE" : "PUT";
            TlsCheck.IsChecked = sv.UseTls;
            CodecBox.SelectedItem = sv.IsFlac ? "FLAC" : string.Equals(sv.Codec, "AAC", StringComparison.OrdinalIgnoreCase) ? "AAC" : "MP3";
            BitrateBox.SelectedItem = sv.BitrateKbps;
            if (BitrateBox.SelectedItem == null) BitrateBox.SelectedItem = 128;
            BitrateModeBox.SelectedIndex = sv.IsVbr ? 1 : 0;
            VbrQualityBox.SelectedIndex = sv.VbrLevel;
            UpdateBitrateModeUi();
            UpdateRateItems();
            SampleRateBox.SelectedIndex = Math.Max(0, Array.IndexOf(_rateList, ServerConfig.NormalizeRate(sv.SampleRate, sv.IsFlac)));
            BitDepthBox.SelectedIndex = sv.BitDepth == 24 ? 1 : 0;
            StationBox.Text = sv.StationName;
            GenreBox.Text = sv.Genre;
            DescBox.Text = sv.Description;
            PublicCheck.IsChecked = sv.IsPublic;
        }
        finally
        {
            _loadingServerForm = false;
        }
    }

    /// <summary>Zapisuje to, co jest w formularzu, do edytowanego serwera.</summary>
    private void CommitServerForm()
    {
        var sv = _editingServer;
        if (sv == null || _loadingServerForm) return;

        sv.Name = NameBox.Text.Trim();
        sv.Host = HostBox.Text.Trim();
        sv.Port = ParseInt(PortBox.Text, sv.Port, 1, 65535);
        sv.Mount = MountBox.Text.Trim();
        sv.Username = UserBox.Text.Trim();
        sv.Password = PassBox.Password;
        sv.Method = MethodBox.SelectedItem as string ?? "PUT";
        sv.UseTls = TlsCheck.IsChecked == true;
        {
            string codecSel = CodecBox.SelectedItem as string ?? "MP3";
            sv.Codec = codecSel == "AAC" || codecSel == "FLAC" ? codecSel : "MP3";
        }
        sv.BitrateKbps = BitrateBox.SelectedItem is int b ? b : 128;
        sv.BitrateMode = BitrateModeBox.SelectedIndex == 1 ? "VBR" : "CBR";
        sv.VbrQuality = VbrQualityBox.SelectedIndex >= 0 ? VbrQualityBox.SelectedIndex : 2;
        sv.SampleRate = SelectedRate();
        sv.BitDepth = BitDepthBox.SelectedIndex == 1 ? 24 : 16;   // dla MP3 / AAC ignorowane (StreamBits)
        sv.StationName = StationBox.Text.Trim();
        sv.Genre = GenreBox.Text.Trim();
        sv.Description = DescBox.Text.Trim();
        sv.IsPublic = PublicCheck.IsChecked == true;
        sv.RefreshDisplay();
    }

    private void BitrateMode_Changed(object sender, SelectionChangedEventArgs e) => UpdateBitrateModeUi();

    private void Codec_Changed(object sender, SelectionChangedEventArgs e) => UpdateBitrateModeUi();

    private static readonly int[] StdRates = { 44100, 48000 };
    private int[] _rateList = StdRates;

    private static string RateText(int hz) => hz switch
    {
        44100 => "44,1 kHz", 48000 => "48 kHz", 88200 => "88,2 kHz", 96000 => "96 kHz",
        176400 => "176,4 kHz", 192000 => "192 kHz", _ => hz + " Hz"
    };

    private int SelectedRate()
    {
        int i = SampleRateBox.SelectedIndex;
        return i >= 0 && i < _rateList.Length ? _rateList[i] : 44100;
    }

    /// <summary>MP3 / AAC: 44,1 i 48 kHz; FLAC: także 88,2 / 96 / 176,4 / 192 kHz. Zachowuje wybraną częstotliwość, jeśli jest na nowej liście.</summary>
    private void UpdateRateItems()
    {
        if (SampleRateBox == null) return;
        bool flac = CodecBox?.SelectedItem as string == "FLAC";
        var want = flac ? ServerConfig.FlacRates : StdRates;
        if (ReferenceEquals(want, _rateList) && SampleRateBox.Items.Count == want.Length) return;

        int cur = SelectedRate();
        _rateList = want;
        SampleRateBox.ItemsSource = want.Select(RateText).ToArray();
        SampleRateBox.SelectedIndex = Math.Max(0, Array.IndexOf(want, cur));
    }

    /// <summary>CBR → lista bitrate; VBR → lista jakości (V0–V9). Zawsze widoczna jest tylko jedna z nich.</summary>
    private void UpdateBitrateModeUi()
    {
        if (BitrateLabel == null || BitrateBox == null || VbrQualityBox == null || BitrateModeBox == null) return;

        // FLAC jest bezstratny – nie ma ani bitrate, ani jakości do wyboru, więc ukrywamy oba wiersze
        bool flac = CodecBox?.SelectedItem as string == "FLAC";
        UpdateRateItems();
        if (BitDepthBox != null) BitDepthBox.Visibility = flac ? Visibility.Visible : Visibility.Collapsed;
        if (BitDepthLabel != null) BitDepthLabel.Visibility = flac ? Visibility.Visible : Visibility.Collapsed;
        var rowVis = flac ? Visibility.Collapsed : Visibility.Visible;
        if (BitrateModeLabel != null) BitrateModeLabel.Visibility = rowVis;
        BitrateModeBox.Visibility = rowVis;
        BitrateLabel.Visibility = rowVis;

        bool vbr = BitrateModeBox.SelectedIndex == 1;
        BitrateLabel.Content = Loc.T(vbr ? "Jakość VBR:" : "Bitrate (kbps):");
        BitrateBox.Visibility = flac || vbr ? Visibility.Collapsed : Visibility.Visible;
        VbrQualityBox.Visibility = !flac && vbr ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ServerList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        CommitServerForm();   // najpierw zapisz poprzednio edytowany serwer

        _editingServer = ServerList.SelectedItem as ServerConfig;
        if (_editingServer != null)
            LoadServerForm(_editingServer);
        UpdateServerPanel();
    }

    /// <summary>
    /// Pole wyboru serwera. Przy wyłączonym nadawaniu to tylko ustawienie (zadziała po włączeniu nadawania).
    /// W trakcie nadawania odznaczenie rozłącza wyłącznie ten serwer – odtwarzanie i pozostałe serwery grają dalej,
    /// a jego ustawienia można zmienić; ponowne zaznaczenie łączy go z nowymi ustawieniami.
    /// </summary>
    private async void ServerEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ServerConfig sv }) return;

        if (!_engine.IsBroadcasting)
        {
            SaveSettings();
            return;
        }

        if (_busy)
        {
            sv.Enabled = !sv.Enabled;   // trwa inna zmiana stanu – cofamy to kliknięcie
            return;
        }

        SetBusy(true);
        try
        {
            if (sv.Enabled)
            {
                CommitServerForm();   // pola bez zdarzeń zmiany (hasło, kodek…) trafiają do serwera przed połączeniem
                if (!ValidateServerToStart(sv))
                {
                    sv.Enabled = false;
                    return;
                }
                _engine.StartServer(sv);
            }
            else
            {
                await _engine.StopServerAsync(sv.Id);
            }
        }
        finally
        {
            SetBusy(false);
        }

        SaveSettings();
    }

    // nazwa / host / port / mountpoint / TLS zmieniają to, co widać na liście – odświeżamy na bieżąco
    private void ServerText_Changed(object sender, TextChangedEventArgs e) => CommitServerForm();

    private void ServerCheck_Changed(object sender, RoutedEventArgs e) => CommitServerForm();

    private void AddServer_Click(object sender, RoutedEventArgs e)
    {
        CommitServerForm();

        // w trakcie nadawania nowy serwer startuje odznaczony – najpierw uzupełniasz dane, potem go zaznaczasz
        var sv = new ServerConfig { Name = $"Serwer {_servers.Count + 1}", Enabled = !_engine.IsBroadcasting };
        _servers.Add(sv);
        ServerList.SelectedItem = sv;
        ServerList.ScrollIntoView(sv);

        HostBox.Focus();
        HostBox.SelectAll();
    }

    private void DuplicateServer_Click(object sender, RoutedEventArgs e)
    {
        CommitServerForm();
        if (_editingServer == null) return;

        var copy = _editingServer.Clone();
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Name = $"{_editingServer.DisplayName} (kopia)";
        if (_engine.IsBroadcasting) copy.Enabled = false;   // kopia ma ten sam mountpoint – nie włączamy jej sama

        _servers.Insert(_servers.IndexOf(_editingServer) + 1, copy);
        ServerList.SelectedItem = copy;
        ServerList.ScrollIntoView(copy);
    }

    private void RemoveServer_Click(object sender, RoutedEventArgs e)
    {
        var sv = _editingServer;
        if (sv == null) return;

        if (sv.Locked)
        {
            Warn("Ten serwer jest teraz włączony. Najpierw go odznacz (zostanie rozłączony), potem możesz go usunąć.");
            return;
        }

        if (_servers.Count <= 1)
        {
            Loc.Msg(this, "Musi zostać co najmniej jeden serwer.", "Radio Broadcaster",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (Loc.Msg(this, $"Usunąć serwer „{sv.DisplayName}” z listy?", "Radio Broadcaster",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        int idx = _servers.IndexOf(sv);
        _servers.Remove(sv);
        ServerList.SelectedIndex = Math.Min(idx, _servers.Count - 1);
    }

    private void Warn(string text) =>
        Loc.Msg(this, text, "Radio Broadcaster", MessageBoxButton.OK, MessageBoxImage.Information);

    private static string AddressKey(ServerConfig s) => $"{s.Host.Trim().ToLowerInvariant()}:{s.Port}{s.MountPath.ToLowerInvariant()}";

    /// <summary>Sprawdza listę serwerów przed włączeniem nadawania; wyświetla komunikat i zwraca false, gdy coś jest nie tak.</summary>
    private bool ValidateServers()
    {
        var active = _servers.Where(s => s.Enabled).ToList();
        if (active.Count == 0)
        {
            Warn("Zaznacz co najmniej jeden serwer, na który ma iść nadawanie (zakładka „Serwery”).");
            return false;
        }

        var noHost = active.FirstOrDefault(s => string.IsNullOrWhiteSpace(s.Host));
        if (noHost != null)
        {
            Warn($"Podaj adres serwera Icecast: „{noHost.DisplayName}” (zakładka „Serwery”).");
            return false;
        }

        // dwa źródła na ten sam mountpoint – Icecast odrzuciłby drugie
        var dup = active
            .GroupBy(AddressKey)
            .FirstOrDefault(g => g.Count() > 1);
        if (dup != null)
        {
            Warn("Dwa włączone serwery wskazują ten sam adres i mountpoint:\n" +
                 string.Join("\n", dup.Select(s => "• " + s.DisplayName)) +
                 "\n\nIcecast przyjmuje tylko jedno źródło na mountpoint – zmień mountpoint albo wyłącz jeden z nich.");
            return false;
        }

        return true;
    }

    /// <summary>Sprawdza jeden serwer, który ma być włączony w trakcie nadawania (adres i konflikt mountpointu z już włączonymi).</summary>
    private bool ValidateServerToStart(ServerConfig sv)
    {
        if (string.IsNullOrWhiteSpace(sv.Host))
        {
            Warn($"Podaj adres serwera Icecast: „{sv.DisplayName}” (zakładka „Serwery”).");
            return false;
        }

        var key = AddressKey(sv);
        var clash = _servers.FirstOrDefault(s => !ReferenceEquals(s, sv) && _engine.IsServerActive(s.Id) && AddressKey(s) == key);
        if (clash != null)
        {
            Warn($"Serwer „{clash.DisplayName}” już nadaje na ten sam adres i mountpoint.\n\n" +
                 "Icecast przyjmuje tylko jedno źródło na mountpoint – zmień mountpoint albo najpierw wyłącz tamten serwer.");
            return false;
        }

        return true;
    }

    private void OnServerStatusChanged(string id, string status) => Dispatcher.InvokeAsync(() =>
    {
        var sv = _servers.FirstOrDefault(s => s.Id == id);
        if (sv != null)
            sv.Status = status == "Rozłączony" ? "" : status;
    });

    // ------------------------------------------------------------ korektor

    /// <summary>Buduje 5 pionowych suwaków (dB nad suwakiem, częstotliwość pod nim).</summary>
    private void BuildEqualizer()
    {
        EqGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        EqGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        EqGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int i = 0; i < Equalizer.Bands; i++)
        {
            EqGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var text = new TextBlock
            {
                Text = "0 dB", HorizontalAlignment = HorizontalAlignment.Center, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 2)
            };
            var slider = new Slider
            {
                Orientation = Orientation.Vertical,
                Minimum = -Equalizer.MaxDb, Maximum = Equalizer.MaxDb, Value = 0,
                TickFrequency = 1, IsSnapToTickEnabled = true, SmallChange = 1, LargeChange = 3,
                IsMoveToPointEnabled = true, HorizontalAlignment = HorizontalAlignment.Center,
                MinHeight = 90, Tag = i,
                ToolTip = "Przeciągnij, żeby podbić / obniżyć pasmo; dwuklik = 0 dB"
            };
            var label = new TextBlock
            {
                Text = Equalizer.Labels[i], HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0)
            };

            slider.ValueChanged += EqSlider_ValueChanged;
            slider.PreviewMouseDown += (s, e) =>
            {
                if (e.ClickCount == 2 && s is Slider sl)
                {
                    sl.Value = 0;
                    e.Handled = true;
                }
            };

            Grid.SetColumn(text, i); Grid.SetRow(text, 0);
            Grid.SetColumn(slider, i); Grid.SetRow(slider, 1);
            Grid.SetColumn(label, i); Grid.SetRow(label, 2);
            EqGrid.Children.Add(text);
            EqGrid.Children.Add(slider);
            EqGrid.Children.Add(label);

            _eqSliders[i] = slider;
            _eqTexts[i] = text;
        }
    }

    private void EqSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is Slider { Tag: int i })
        {
            int v = (int)Math.Round(e.NewValue);
            _eqTexts[i].Text = (v > 0 ? "+" : "") + v + " dB";
        }
        ApplyEq();
    }

    private void Eq_Changed(object sender, RoutedEventArgs e) => ApplyEq();

    private void EqReset_Click(object sender, RoutedEventArgs e)
    {
        foreach (var s in _eqSliders) s.Value = 0;
    }

    /// <summary>Przekazuje ustawienia korektora do silnika (działa na żywo).</summary>
    private void ApplyEq()
    {
        _engine.Eq.Set(EqEnableCheck.IsChecked == true,
            _eqSliders.Select(s => (int)Math.Round(s.Value)).ToArray());
    }

    // ------------------------------------------------------------ stereo (imager / poszerzanie)

    /// <summary>Podpina zdarzenia kontrolek zakładki „Stereo” (w kodzie – po wczytaniu XAML wszystkie kontrolki już istnieją).</summary>
    private void BuildStereoControls()
    {
        StereoBassHzBox.ItemsSource = StereoImager.BassMonoFrequencies;
        StereoBassHzBox.SelectedItem = 120;

        StereoWidthSlider.ValueChanged += (_, e) =>
        {
            StereoWidthText.Text = $"{(int)Math.Round(e.NewValue)}%";
            ApplyStereo();
        };
        StereoWidthSlider.PreviewMouseDown += (s, e) =>
        {
            if (e.ClickCount == 2)
            {
                StereoWidthSlider.Value = 100;   // dwuklik = oryginalna szerokość
                e.Handled = true;
            }
        };
        StereoEnableCheck.Checked += (_, _) => ApplyStereo();
        StereoEnableCheck.Unchecked += (_, _) => ApplyStereo();
        StereoBassMonoCheck.Checked += (_, _) => ApplyStereo();
        StereoBassMonoCheck.Unchecked += (_, _) => ApplyStereo();
        StereoBassHzBox.SelectionChanged += (_, _) => ApplyStereo();
    }

    private void StereoReset_Click(object sender, RoutedEventArgs e) => StereoWidthSlider.Value = 100;

    /// <summary>Przekazuje ustawienia imagera do silnika (działa na żywo).</summary>
    private void ApplyStereo()
    {
        _engine.Stereo.Set(
            StereoEnableCheck.IsChecked == true,
            (int)Math.Round(StereoWidthSlider.Value),
            StereoBassMonoCheck.IsChecked == true,
            StereoBassHzBox.SelectedItem is int hz ? hz : 120);
    }

    // ------------------------------------------------------------ autostart z Windows

    private void WinStart_Click(object sender, RoutedEventArgs e)
    {
        bool want = WinStartCheck.IsChecked == true;
        if (WindowsStartup.SetEnabled(want, out var error))
        {
            AppendLog(want
                ? "Program będzie uruchamiany razem z Windows."
                : "Program nie będzie już uruchamiany razem z Windows.");
            return;
        }

        // zmiana się nie udała – pokazujemy faktyczny stan z rejestru
        WinStartCheck.IsChecked = WindowsStartup.IsEnabled();
        AppendLog("Nie udało się zmienić autostartu z Windows: " + error);
        Loc.Msg(this, "Nie udało się zmienić autostartu z Windows:\n" + error,
            AppInfo.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void Theme_Changed(object sender, RoutedEventArgs e)
    {
        bool dark = DarkCheck.IsChecked == true;
        _settings.DarkTheme = dark;
        if (ThemeManager.IsDark != dark)
            ThemeManager.Apply(dark);
    }

    /// <summary>Stan przycisków Play / Stop / Następny / nadawanie oraz blokady edycji serwerów – wszystko wynika ze stanu silnika.</summary>
    private void UpdateControls()
    {
        bool playing = _engine.IsPlaying;
        bool broadcasting = _engine.IsBroadcasting;

        PlayButton.IsEnabled = !playing && !_busy;
        StopButton.IsEnabled = playing && !_busy;
        SkipButton.IsEnabled = playing;
        BroadcastButton.IsEnabled = !_busy;
        BroadcastButton.Content = Loc.T(broadcasting ? "📡  Wyłącz nadawanie" : "📡  Włącz nadawanie");

        PlayStateText.Text = Loc.T(playing ? "▶ Gra" : "■ Zatrzymane");
        PlayStateText.SetResourceReference(TextBlock.ForegroundProperty, playing ? "OkFg" : "MutedFg");

        SyncServerLocks();
    }

    /// <summary>Serwer uruchomiony w silniku nie może być edytowany (trzeba go najpierw odznaczyć); pozostałe – tak.</summary>
    private void SyncServerLocks()
    {
        foreach (var sv in _servers)
        {
            bool active = _engine.IsServerActive(sv.Id);
            sv.Locked = active;
            if (!active) sv.Status = "";
        }
        UpdateServerPanel();
    }

    private void UpdateServerPanel()
    {
        var sv = _editingServer;
        bool locked = sv is { Locked: true };
        ServerPanel.IsEnabled = sv != null && !locked;
        RemoveServerButton.IsEnabled = sv != null && !locked;
        ServerLockHint.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------ zdarzenia silnika (wątek roboczy -> UI)

    private int _peakListeners;          // szczyt słuchaczy od startu nadawania (suma ze wszystkich serwerów)
    private DateTime _peakListenersTime;

    private void OnListenersChanged(int? total, string detail) => Dispatcher.InvokeAsync(() =>
    {
        if (total == null)
        {
            ListenersText.Visibility = Visibility.Collapsed;
            return;
        }

        if (total.Value > _peakListeners)
        {
            _peakListeners = total.Value;
            _peakListenersTime = DateTime.Now;
        }

        ListenersText.Text = Loc.T($"👥 Słuchacze: {total}   ·   max: {_peakListeners}");

        string tip = detail.Contains('\n')
            ? "Słuchacze na serwerach (odświeżane co ok. 10 s):\n" + detail
            : "Aktualna liczba słuchaczy (odświeżana co ok. 10 s)";
        if (_peakListeners > 0)
            tip += $"\nMax od startu nadawania: {_peakListeners} (o {_peakListenersTime:HH:mm})";
        ListenersText.ToolTip = Loc.T(tip);
        ListenersText.Visibility = Visibility.Visible;
    });

    private void OnStatusChanged(string status) => Dispatcher.InvokeAsync(() =>
    {
        _lastStatus = status;
        if (status == "Rozłączony")
        {
            ListenersText.Visibility = Visibility.Collapsed;
            _peakListeners = 0;   // nowa sesja nadawania – szczyt liczymy od zera
        }
        StatusText.Text = Loc.T("● " + (status == "Rozłączony" ? "Nadawanie wyłączone" : status));
        StatusText.SetResourceReference(TextBlock.ForegroundProperty,
            status == "Na antenie" ? "OkFg"
            : status == "Rozłączony" ? "MutedFg"
            : "WarnFg");   // także "Na antenie (1/2 serwerów)" – część serwerów nie jest połączona
        SetOnAir(status.StartsWith("Na antenie", StringComparison.Ordinal));
        UpdateNext();
    });

    private void OnNowPlayingChanged(PlayItem? item) => Dispatcher.InvokeAsync(() =>
    {
        _scheduler.NotifyStarted(item);   // utwór z kolejki znika z kolejki dopiero, gdy zaczyna grać

        NowPlayingText.Text = item == null ? "—" : (item.IsJingle ? "🔔  " + Loc.T(item.Title) : item.Title);   // etykietę „Teraz” rysuje nagłówek nad tytułem
        TrackProgress.Value = 0;
        _trackTotal = TimeSpan.Zero;   // do czasu pierwszego Progress nowego utworu przewijanie wyłączone
        _ignoreProgressUntil = 0;
        UpdateNext();

        var played = item?.Track;
        TrackItem? match = null;
        PlaylistTab? matchTab = null;
        foreach (var tab in _tabs)
            foreach (var t in tab.Tracks)
            {
                // utwór z kolejki to kopia – podświetlamy ten, z którego powstała (Origin)
                bool current = played != null && (ReferenceEquals(played, t) || ReferenceEquals(played.Origin, t));
                t.IsCurrent = current;
                if (current && match == null) { match = t; matchTab = tab; }
            }

        // utwór dodany do kolejki spoza playlisty (albo wczytany z ustawień): dopasuj po ścieżce na playliście na antenie
        if (match == null && item is { IsJingle: false } && played != null)
        {
            var byPath = _airTab.Tracks.FirstOrDefault(t =>
                string.Equals(t.Path, played.Path, StringComparison.OrdinalIgnoreCase));
            if (byPath != null)
            {
                byPath.IsCurrent = true;
                match = byPath;
                matchTab = _airTab;
            }
        }

        foreach (var t in _jingles) t.IsCurrent = played != null && ReferenceEquals(played, t);

        if (item is { IsJingle: false } && match != null)
            matchTab!.ListBox.ScrollIntoView(match);
    });

    /// <summary>Kontrolka ON AIR: czerwona i świecąca (bez animacji) na antenie; szara, gdy rozłączony / łączy się.</summary>
    private void SetOnAir(bool on)
    {
        if (_onAir == on) return;
        _onAir = on;

        if (on)
        {
            OnAirBadge.SetResourceReference(Border.BackgroundProperty, "OnAirOnBg");
            OnAirBadge.Effect = new DropShadowEffect
            {
                Color = Colors.Red, BlurRadius = 16, ShadowDepth = 0, Opacity = 0.85
            };
            OnAirDot.Foreground = Brushes.White;
            OnAirText.Foreground = Brushes.White;
        }
        else
        {
            OnAirBadge.SetResourceReference(Border.BackgroundProperty, "OnAirOffBg");
            OnAirBadge.Effect = null;
            OnAirDot.SetResourceReference(TextBlock.ForegroundProperty, "OnAirOffFg");
            OnAirText.SetResourceReference(TextBlock.ForegroundProperty, "OnAirOffFg");
        }
    }

    /// <summary>„Następne” – podgląd z schedulera (nic nie zmienia w kolejności grania).</summary>
    private void UpdateNext()
    {
        if (!_engine.IsPlaying)
        {
            NextText.Text = Loc.T("—");
            NextTimeText.Text = Loc.T("");
            return;
        }

        var next = _scheduler.PeekNext();
        // etykietę „Następne” rysuje nagłówek nad tytułem, więc znaczek nutki z początku opisu pomijamy
        NextText.Text = Loc.T(next == null ? "— (koniec playlisty)" : (next.StartsWith("♪ ", StringComparison.Ordinal) ? next[2..] : next));
        var nextTrack = _scheduler.PeekNextTrack();
        NextTimeText.Text = nextTrack != null && nextTrack.Duration > TimeSpan.Zero
            ? Loc.T("Czas całkowity: " + Fmt(nextTrack.Duration))
            : "";
    }

    private void OnProgress(TimeSpan pos, TimeSpan total) => Dispatcher.InvokeAsync(() =>
    {
        _trackTotal = total;
        // w trakcie przeciągania (i chwilę po puszczeniu, aż silnik wykona przewinięcie) nie nadpisujemy podglądu pozycji
        if (_seeking || Environment.TickCount64 < _ignoreProgressUntil) return;

        TrackProgress.Value = total.TotalSeconds > 0 ? Math.Clamp(pos.TotalSeconds / total.TotalSeconds, 0, 1) : 0;
        TimeText.Text = $"{Fmt(pos)} / {Fmt(total)}";
    });

    private static string Fmt(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    // ------------------------------------------------------------ przewijanie utworu (klik / przeciągnięcie na pasku postępu)

    private TimeSpan _trackTotal;          // długość bieżącego utworu (z ostatniego zdarzenia Progress)
    private bool _seeking;
    private long _ignoreProgressUntil;
    private readonly ToolTip _seekTip = new();   // treść ustawiana przy każdym najechaniu (w bieżącym języku)

    private bool CanSeek => _engine.IsPlaying && _trackTotal > TimeSpan.Zero;

    private double SeekRatio(System.Windows.Input.MouseEventArgs e)
    {
        double w = TrackProgress.ActualWidth;
        return w <= 0 ? 0 : Math.Clamp(e.GetPosition(TrackProgress).X / w, 0, 1);
    }

    private void PreviewSeek(double ratio)
    {
        TrackProgress.Value = ratio;
        TimeText.Text = $"{Fmt(TimeSpan.FromSeconds(ratio * _trackTotal.TotalSeconds))} / {Fmt(_trackTotal)}";
    }

    private void Seek_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!CanSeek) return;
        _seeking = true;
        SeekArea.CaptureMouse();
        PreviewSeek(SeekRatio(e));
        e.Handled = true;
    }

    private void Seek_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_trackTotal <= TimeSpan.Zero)
        {
            SeekArea.Cursor = System.Windows.Input.Cursors.Arrow;
            _seekTip.Content = Loc.T(_engine.IsPlaying
                ? "Kliknij lub przeciągnij, aby przewinąć bieżący utwór"
                : "Przewijanie działa, gdy gra muzyka");
            return;
        }

        double r = SeekRatio(e);
        SeekArea.Cursor = CanSeek ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
        _seekTip.Content = Loc.T(CanSeek
            ? "Przewiń do " + Fmt(TimeSpan.FromSeconds(r * _trackTotal.TotalSeconds))
            : "Przewijanie działa, gdy gra muzyka");
        if (_seeking) PreviewSeek(r);
    }

    private void Seek_MouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        bool wasSeeking = _seeking;
        double r = SeekRatio(e);
        if (SeekArea.IsMouseCaptured) SeekArea.ReleaseMouseCapture();   // wywoła Seek_LostCapture
        if (!wasSeeking) return;

        _seeking = false;
        if (_trackTotal <= TimeSpan.Zero) return;   // utwór zmienił się w trakcie przeciągania

        _ignoreProgressUntil = Environment.TickCount64 + 700;
        PreviewSeek(r);
        _engine.Seek(r);
        e.Handled = true;
    }

    private void Seek_LostCapture(object sender, System.Windows.Input.MouseEventArgs e) => _seeking = false;

    private void AppendLog(string message)
    {
        message = Loc.T(message);
        if (LogBox.Text.Length > 20000)
            LogBox.Text = LogBox.Text[^10000..];

        LogBox.AppendText($"{DateTime.Now:HH:mm:ss}  {message}{Environment.NewLine}");
        LogBox.ScrollToEnd();
    }

    // ------------------------------------------------------------ playlista

    private static bool IsAudio(string path) =>
        AudioExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> ExpandPaths(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            // najczęstszy przypadek (zapisane playlisty) to pliki – jedno odpytanie systemu plików zamiast kilku
            if (File.Exists(p))
            {
                if (IsAudio(p))
                {
                    yield return p;
                }
                else if (M3uPlaylist.IsPlaylistFile(p))
                {
                    // lista M3U / M3U8: dodajemy wskazane w niej istniejące pliki audio (w kolejności z listy)
                    foreach (var f in M3uPlaylist.Read(p))
                        if (IsAudio(f) && File.Exists(f)) yield return f;
                }
            }
            else if (Directory.Exists(p))
            {
                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(p, "*.*", SearchOption.AllDirectories)
                        .Where(IsAudio)
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
                catch
                {
                    continue;
                }
                foreach (var f in files) yield return f;
            }
        }
    }

    private async Task AddTracksAsync(IEnumerable<string> paths, ObservableCollection<TrackItem> target)
    {
        var list = paths.ToList();
        if (list.Count == 0) return;

        // „Bez duplikatów”: pomijamy pliki już obecne na liście (porównanie pełnych ścieżek, bez rozróżniania wielkości liter)
        // oraz powtórzone w samym dodawanym zestawie. Nie dotyczy wczytywania przy starcie ani kolejki (tam powtórki są sensowne).
        bool unique = _startupLoaded && NoDupCheck.IsChecked == true && !ReferenceEquals(target, _queue);
        var existing = unique
            ? new HashSet<string>(target.Select(t => NormalizePath(t.Path)), StringComparer.OrdinalIgnoreCase)
            : null;
        int skipped = 0;

        var items = await Task.Run(() =>
        {
            // 1) lista plików (sprawdzenie istnienia, foldery, M3U, duplikaty) – po kolei
            var paths = new List<string>();
            foreach (var path in ExpandPaths(list))
            {
                if (existing != null && !existing.Add(NormalizePath(path)))
                {
                    skipped++;
                    continue;
                }
                paths.Add(path);
            }

            // 2) tagi i parametry plików – równolegle (znane pliki idą z pamięci podręcznej bez otwierania), kolejność zachowana
            var result = new TrackItem[paths.Count];
            Parallel.For(0, paths.Count,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8) },
                i => result[i] = TrackItem.FromFile(paths[i]));

            TrackMetaCache.Save();
            return result.ToList();
        });
        foreach (var item in items) target.Add(item);

        if (skipped > 0)
            AppendLog(skipped == 1
                ? "Pominięto 1 plik, który już jest na liście."
                : $"Pominięto {skipped} plików, które już są na liście.");

        // playlista (nie kolejka i nie dżingle): od razu według ostatnio wybranego sortowania; nie przy wczytywaniu przy starcie
        if (items.Count > 0 && _startupLoaded)
        {
            var tab = _tabs.FirstOrDefault(t => ReferenceEquals(t.Tracks, target));
            if (tab != null) ApplyAutoSort(tab);
        }

        // zapis od razu po dodaniu plików (playlisty, dżingle, kolejka), żeby nie zginęły przy awarii lub zabiciu procesu;
        // nie przy wczytywaniu przy starcie – wtedy listy są jeszcze niepełne
        if (items.Count > 0 && _startupLoaded) SaveSettings();
    }

    private bool _startupLoaded;

    private static string NormalizePath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    private static string FileFilter =>
        Loc.T("Pliki audio i listy M3U") + "|*.mp3;*.flac;*.wav;*.m4a;*.aac;*.wma;*.m3u;*.m3u8|" +
        Loc.T("Pliki audio (MP3, FLAC, WAV, M4A)") + "|*.mp3;*.flac;*.wav;*.m4a;*.aac;*.wma|" +
        Loc.T("Listy M3U / M3U8") + "|*.m3u;*.m3u8|" + Loc.T("Wszystkie pliki") + "|*.*";

    private async void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Filter = FileFilter, Title = Loc.T("Dodaj utwory") };
        if (dlg.ShowDialog(this) == true)
            await AddTracksAsync(dlg.FileNames, SelectedTab.Tracks);
    }

    private void ExportM3u_Click(object sender, RoutedEventArgs e)
    {
        var tab = SelectedTab;
        if (tab.Tracks.Count == 0)
        {
            Loc.Msg(this, "Playlista jest pusta – nie ma czego eksportować.", "Radio Broadcaster",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = Loc.T("Eksportuj playlistę do M3U"),
            Filter = Loc.T("Lista M3U8 (UTF-8)") + "|*.m3u8|" + Loc.T("Lista M3U") + "|*.m3u",
            FileName = string.Concat(tab.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c))
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            M3uPlaylist.Write(dlg.FileName, tab.Tracks);
            AppendLog($"Wyeksportowano playlistę „{tab.Name}” ({tab.Tracks.Count} utworów) do: {dlg.FileName}");
        }
        catch (Exception ex)
        {
            Loc.Msg(this, "Nie udało się zapisać pliku: " + ex.Message, "Radio Broadcaster",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = Loc.T("Wybierz folder z muzyką (z podfolderami)") };
        if (dlg.ShowDialog(this) == true)
            await AddTracksAsync(new[] { dlg.FolderName }, SelectedTab.Tracks);
    }

    private async void Playlist_Drop(object sender, DragEventArgs e)
    {
        var tab = TabFor(sender);
        if (tab == null) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            await AddTracksAsync(paths, tab.Tracks);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        var tab = SelectedTab;
        foreach (var t in tab.ListBox.SelectedItems.Cast<TrackItem>().ToList())
            tab.Tracks.Remove(t);
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        // przy aktywnym wyszukiwaniu „Wyczyść” usunęłoby też utwory, których nie widać – dla pewności pytamy
        if (SearchActive && Loc.Msg(this,
                $"Wyszukiwarka jest włączona (widać {SelectedTab.Tracks.Count(Matches)} z {SelectedTab.Tracks.Count} utworów).\n\n" +
                "Wyczyścić CAŁĄ playlistę, także utwory, które teraz nie są widoczne?",
                "Radio Broadcaster", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        SelectedTab.Tracks.Clear();
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (BlockMoveWhileSearching()) return;
        var tab = SelectedTab;
        int i = tab.ListBox.SelectedIndex;
        if (tab.ListBox.SelectedItems.Count != 1 || i <= 0) return;
        tab.Tracks.Move(i, i - 1);
        tab.ListBox.SelectedIndex = i - 1;
    }

    private void MoveDown_Click(object sender, RoutedEventArgs e)
    {
        if (BlockMoveWhileSearching()) return;
        var tab = SelectedTab;
        int i = tab.ListBox.SelectedIndex;
        if (tab.ListBox.SelectedItems.Count != 1 || i < 0 || i >= tab.Tracks.Count - 1) return;
        tab.Tracks.Move(i, i + 1);
        tab.ListBox.SelectedIndex = i + 1;
    }

    private void Playlist_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var tab = TabFor(sender);
        if (tab == null || tab.ListBox.SelectedItem is not TrackItem track) return;

        SetAirTab(tab);   // dwuklik w innej zakładce przełącza antenę na tę playlistę
        _scheduler.Request(track);
        if (_engine.IsPlaying) _engine.Skip();
    }

    // ------------------------------------------------------------ wyszukiwarka utworów

    // Wyszukiwarka tylko ukrywa wiersze na listach (widok ICollectionView). Antena gra z pełnej playlisty,
    // więc filtr nie zmienia kolejności ani tego, co jest nadawane.
    private string[] _searchTerms = Array.Empty<string>();
    private DispatcherTimer? _searchTimer;

    private bool SearchActive => _searchTerms.Length > 0;

    /// <summary>Zakres wyszukiwania: 0 = utwory i foldery, 1 = tylko utwory, 2 = tylko foldery.</summary>
    private int _searchScope;

    private bool Matches(TrackItem t)
    {
        // „utwory i foldery”: każde słowo może pochodzić z innego miejsca (np. „rock” z nazwy folderu, „live” z nazwy pliku)
        foreach (var w in _searchTerms)
        {
            bool found = _searchScope switch
            {
                1 => t.SearchKey.Contains(w, StringComparison.Ordinal),
                2 => t.FolderKey.Contains(w, StringComparison.Ordinal),
                _ => t.SearchKey.Contains(w, StringComparison.Ordinal) || t.FolderKey.Contains(w, StringComparison.Ordinal)
            };
            if (!found) return false;
        }
        return true;
    }

    private static readonly string[] SearchScopeLabels = { "Utwory i foldery", "Tylko utwory", "Tylko foldery" };

    /// <summary>Lista zakresów wyszukiwania; zdarzenie podpinamy w kodzie, po wczytaniu XAML.</summary>
    private void BuildSearchControls()
    {
        SearchScopeBox.ItemsSource = SearchScopeLabels;
        SearchScopeBox.SelectedIndex = 0;
        SearchScopeBox.SelectionChanged += (_, _) =>
        {
            if (_localizing) return;   // tylko podmiana tekstów listy (zmiana języka)
            _searchScope = Math.Clamp(SearchScopeBox.SelectedIndex, 0, 2);
            if (_tabs.Count == 0) return;   // zdarzenie przed zbudowaniem zakładek
            if (SearchActive || SearchBox.Text.Length > 0) ApplySearch();
        };
    }

    private void ApplyFilterTo(PlaylistTab tab)
    {
        var view = System.Windows.Data.CollectionViewSource.GetDefaultView(tab.Tracks);
        if (SearchActive) view.Filter = o => o is TrackItem t && Matches(t);
        else view.Filter = null;
        ScheduleFolderBreaks(tab);
    }

    private readonly HashSet<PlaylistTab> _breaksPending = new();

    /// <summary>Po chwili przelicza linie między folderami (jedno przeliczenie na serię zmian, np. przy dodawaniu folderu).</summary>
    private void ScheduleFolderBreaks(PlaylistTab tab)
    {
        if (!_breaksPending.Add(tab)) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _breaksPending.Remove(tab);
            UpdateFolderBreaks(tab);
        }));
    }

    /// <summary>
    /// Oznacza pierwszy utwór każdej grupy folderu (względem poprzedniego widocznego utworu – przy wyszukiwaniu ukryte pomijamy):
    /// nadaje mu nazwę folderu (z podfolderami), a każdej grupie poza pierwszą także linię oddzielającą.
    /// </summary>
    private void UpdateFolderBreaks(PlaylistTab tab)
    {
        bool filter = SearchActive;
        var labels = BuildFolderLabels(tab.Tracks);
        string? prev = null;

        // numery utworów: pozycja na liście („01”, „02”…), stała także przy wyszukiwaniu
        int digits = Math.Max(2, tab.Tracks.Count.ToString().Length);
        string numFormat = "D" + digits;
        int number = 0;

        foreach (var t in tab.Tracks)
        {
            t.NumberText = (++number).ToString(numFormat);

            if (filter && !Matches(t))
            {
                t.FolderBreak = false;
                t.FolderHeader = "";
                continue;
            }

            var folder = t.Folder;
            bool newGroup = prev == null || !string.Equals(folder, prev, StringComparison.OrdinalIgnoreCase);
            t.FolderBreak = newGroup && prev != null;
            t.FolderHeader = newGroup && labels.TryGetValue(folder, out var label) ? label : "";
            prev = folder;
        }
    }

    /// <summary>
    /// Etykiety folderów: ścieżka względem wspólnego korzenia wszystkich folderów playlisty, z podfolderami rozdzielonymi „ › ”.
    /// Gdy któryś folder jest nadrzędny dla innych (np. „Rock” i „Rock\90s”), korzeń cofamy o jeden poziom, żeby jego nazwa była widoczna.
    /// </summary>
    private static Dictionary<string, string> BuildFolderLabels(IEnumerable<TrackItem> tracks)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tracks) folders.Add(t.Folder);

        var split = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in folders)
            split[f] = f.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

        // wspólny prefiks segmentów
        string[]? common = null;
        foreach (var segs in split.Values)
        {
            if (common == null) { common = segs; continue; }
            int n = 0;
            while (n < common.Length && n < segs.Length &&
                   string.Equals(common[n], segs[n], StringComparison.OrdinalIgnoreCase)) n++;
            common = common.Take(n).ToArray();
        }
        int root = common?.Length ?? 0;

        // któryś folder leży dokładnie na korzeniu (jest nadrzędny dla pozostałych albo jest jedyny) – pokaż jego nazwę
        if (root > 0 && split.Values.Any(s => s.Length == root)) root--;

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (folder, segs) in split)
        {
            result[folder] = segs.Length > root
                ? string.Join(" › ", segs.Skip(root))
                : (segs.Length > 0 ? segs[^1] : folder);
        }
        return result;
    }

    private void ApplySearch(bool switchTab = true)
    {
        _searchTimer?.Stop();
        _searchTerms = SearchText.Terms(SearchBox.Text);

        foreach (var tab in _tabs) ApplyFilterTo(tab);

        // bieżąca zakładka bez trafień, a inna je ma – przełącz się na nią (trafienia z innych playlist widać też w nagłówkach)
        if (switchTab && SearchActive && !SelectedTab.Tracks.Any(Matches))
        {
            var other = _tabs.FirstOrDefault(t => t.Tracks.Any(Matches));
            if (other != null) PlaylistTabs.SelectedItem = other.TabItem;
        }

        RefreshHeaders();
        UpdateSummaries();

        if (!SearchActive && SelectedTab.ListBox.SelectedItem is { } sel)
            SelectedTab.ListBox.ScrollIntoView(sel);   // po wyczyszczeniu wróć do zaznaczonego utworu
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_tabs.Count == 0) return;   // zdarzenie przed zbudowaniem zakładek

        // wyczyszczenie pola działa od razu, pisanie – z krótkim opóźnieniem (duże playlisty)
        if (SearchBox.Text.Length == 0)
        {
            ApplySearch();
            return;
        }

        _searchTimer ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        _searchTimer.Tick -= SearchTimer_Tick;
        _searchTimer.Tick += SearchTimer_Tick;
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void SearchTimer_Tick(object? sender, EventArgs e) => ApplySearch();

    private void SearchBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            SearchBox.Clear();
            e.Handled = true;
        }
        else if (e.Key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Down)
        {
            // przejście do listy z wynikami (strzałki, Enter/dwuklik = zagraj)
            ApplySearch();
            var lb = SelectedTab.ListBox;
            if (lb.Items.Count > 0)
            {
                if (lb.SelectedItem == null) lb.SelectedIndex = 0;
                lb.ScrollIntoView(lb.SelectedItem);
                lb.Focus();
            }
            e.Handled = true;
        }
    }

    private void SearchClear_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private bool BlockMoveWhileSearching()
    {
        if (!SearchActive) return false;
        AppendLog("Zmiana kolejności jest niedostępna przy włączonej wyszukiwarce – wyczyść wyszukiwanie (✕).");
        return true;
    }

    // ------------------------------------------------------------ edycja tagów (MP3 / FLAC)

    private void EditTags_Click(object sender, RoutedEventArgs e) =>
        EditTags(SelectedTab.ListBox.SelectedItems.Cast<TrackItem>().ToList());

    private void QueueEditTags_Click(object sender, RoutedEventArgs e) =>
        EditTags(QueueBox.SelectedItems.Cast<TrackItem>().ToList());

    private void JingleEditTags_Click(object sender, RoutedEventArgs e) =>
        EditTags(JingleBox.SelectedItems.Cast<TrackItem>().ToList());

    /// <summary>Menu kontekstowe „Edytuj tagi…” dla listy (kolejka, dżingle); prawy przycisk najpierw zaznacza utwór pod kursorem.</summary>
    private void AttachTagMenu(ListBox lb)
    {
        var menu = new ContextMenu();
        var edit = new MenuItem { Header = Loc.T("Edytuj tagi…") };
        edit.Click += (_, _) => EditTags(lb.SelectedItems.Cast<TrackItem>().ToList());
        menu.Items.Add(edit);
        lb.ContextMenu = menu;
        lb.PreviewMouseRightButtonDown += SelectUnderCursor;
    }

    private async void EditTags(IList<TrackItem> selected)
    {
        var paths = selected.Select(t => t.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (paths.Count == 0)
        {
            Loc.Msg(this, "Zaznacz utwór (lub kilka), którego tagi chcesz zmienić.", "Radio Broadcaster",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var supported = paths.Where(TagIO.IsSupported).ToList();
        if (supported.Count == 0)
        {
            Loc.Msg(this, "Edycja tagów działa dla plików MP3 i FLAC.", "Radio Broadcaster",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (supported.Count < paths.Count)
            AppendLog($"Edycja tagów: pominięto {paths.Count - supported.Count} plik(ów) w innym formacie niż MP3/FLAC.");

        var dlg = new TagEditDialog(this, supported, _settings.PreserveDateOnTagEdit);
        if (dlg.ShowDialog() != true) return;

        _settings.PreserveDateOnTagEdit = dlg.PreserveDate;
        var patch = dlg.Patch;
        bool keepDate = dlg.PreserveDate;

        // zapis może potrwać (MP3 przy braku miejsca na tag przepisuje cały plik) – poza wątkiem interfejsu
        var results = await Task.Run(() => supported.Select(p =>
        {
            try
            {
                TagIO.Write(p, patch, keepDate);
                return (Path: p, Error: (string?)null, Fresh: (TrackItem?)TrackItem.FromFile(p));
            }
            catch (Exception ex)
            {
                string msg = ex is IOException or UnauthorizedAccessException
                    ? "plik jest zajęty przez inny program lub chroniony przed zapisem – spróbuj później"
                    : ex.Message;
                return (Path: p, Error: (string?)msg, Fresh: (TrackItem?)null);
            }
        }).ToList());

        var allTracks = _tabs.SelectMany(t => t.Tracks).Concat(_queue).Concat(_jingles).ToList();
        foreach (var res in results.Where(x => x.Fresh != null))
            foreach (var track in allTracks.Where(x => string.Equals(x.Path, res.Path, StringComparison.OrdinalIgnoreCase)))
                track.ApplyTags(res.Fresh!.Artist, res.Fresh.Title, res.Fresh.Modified);

        int ok = results.Count(x => x.Error == null);
        if (ok > 0)
        {
            if (SearchActive) ApplySearch(switchTab: false);
            AppendLog($"Zapisano tagi: {ok} plik(ów).");
            UpdateNext();
        }

        var failed = results.Where(x => x.Error != null).ToList();
        if (failed.Count > 0)
        {
            foreach (var bad in failed)
                AppendLog($"Nie zapisano tagów „{Path.GetFileName(bad.Path)}”: {bad.Error}");

            string list = string.Join("\n", failed.Take(6).Select(x => $"• {Path.GetFileName(x.Path)}: {x.Error}"));
            if (failed.Count > 6) list += $"\n…i {failed.Count - 6} więcej (szczegóły w logu).";
            Loc.Msg(this, $"Nie udało się zapisać tagów w {failed.Count} z {results.Count} plików:\n\n{list}",
                "Radio Broadcaster", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ------------------------------------------------------------ sortowanie

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = (UIElement)sender,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Top
        };

        // wybrane sortowanie jest zapamiętywane i stosowane od razu po każdym dodaniu plików lub folderów
        void Add(string header, int mode)
        {
            var item = new MenuItem { Header = Loc.T(header), IsChecked = _settings.AutoSort == mode };
            item.Click += (_, _) =>
            {
                _settings.AutoSort = mode;
                if (SortSpecFor(mode) is { } spec)
                    SortTab(SelectedTab, spec, auto: false);
                SaveSettings();
            };
            menu.Items.Add(item);
        }

        Add("Wg daty – każdy folder osobno: najnowsze najpierw", 1);
        Add("Wg daty – każdy folder osobno: najstarsze najpierw", 2);
        Add("Wg daty – cała playlista razem: najnowsze najpierw", 3);
        Add("Wg daty – cała playlista razem: najstarsze najpierw", 4);
        menu.Items.Add(new Separator());
        Add("Wg nazwy – każdy folder osobno: A → Z", 5);
        Add("Wg nazwy – każdy folder osobno: Z → A", 6);
        Add("Wg nazwy – cała playlista razem: A → Z", 7);
        Add("Wg nazwy – cała playlista razem: Z → A", 8);
        menu.Items.Add(new Separator());

        var off = new MenuItem
        {
            Header = Loc.T("Nie sortuj automatycznie po dodaniu plików"),
            IsChecked = _settings.AutoSort == 0
        };
        off.Click += (_, _) =>
        {
            _settings.AutoSort = 0;
            SaveSettings();
        };
        menu.Items.Add(off);
        menu.IsOpen = true;
    }

    /// <summary>Sposób sortowania playlisty: po nazwie albo po dacie pliku, rosnąco/malejąco, z podziałem na foldery lub bez.</summary>
    private readonly record struct SortSpec(bool ByName, bool Descending, bool PerFolder);

    private static SortSpec? SortSpecFor(int mode) => mode switch
    {
        1 => new SortSpec(false, true, true),    // data, najnowsze najpierw, per folder
        2 => new SortSpec(false, false, true),
        3 => new SortSpec(false, true, false),
        4 => new SortSpec(false, false, false),
        5 => new SortSpec(true, false, true),    // nazwa A→Z, per folder
        6 => new SortSpec(true, true, true),
        7 => new SortSpec(true, false, false),
        8 => new SortSpec(true, true, false),
        _ => null
    };

    /// <summary>Po dodaniu plików do playlisty: sortuje ją według ostatnio wybranego sortowania (jeśli jakieś wybrano).</summary>
    private void ApplyAutoSort(PlaylistTab tab)
    {
        if (SortSpecFor(_settings.AutoSort) is not { } spec) return;
        SortTab(tab, spec, auto: true);
    }

    private void SortTab(PlaylistTab tab, SortSpec spec, bool auto)
    {
        if (tab.Tracks.Count < 2) return;

        // pozycja schedulera idzie za swoim utworem, gdy nic akurat nie gra z tej playlisty (np. dżingiel)
        var anchor = tab == _airTab ? _scheduler.PositionTrack : null;

        // OrderBy jest stabilne – utwory z tym samym kluczem zachowują dotychczasową kolejność
        var nameComparer = StringComparer.Create(new System.Globalization.CultureInfo("pl-PL"), ignoreCase: true);
        IEnumerable<TrackItem> Order(IEnumerable<TrackItem> src) =>
            spec.ByName
                ? (spec.Descending ? src.OrderByDescending(t => t.Meta, nameComparer) : src.OrderBy(t => t.Meta, nameComparer))
                : (spec.Descending ? src.OrderByDescending(t => t.Modified) : src.OrderBy(t => t.Modified));

        IEnumerable<TrackItem> ordered;
        if (spec.PerFolder)
        {
            // Foldery zostają w kolejności, w jakiej pierwszy raz pojawiają się na liście (GroupBy tego pilnuje),
            // a utwory z jednego folderu są układane razem i sortowane tylko wewnątrz swojego folderu.
            ordered = tab.Tracks
                .GroupBy(t => t.Folder, StringComparer.OrdinalIgnoreCase)
                .SelectMany(g => Order(g));
        }
        else
        {
            ordered = Order(tab.Tracks);
        }

        var sorted = ordered.ToList();

        tab.Tracks.Clear();
        foreach (var t in sorted) tab.Tracks.Add(t);

        var current = tab.Tracks.FirstOrDefault(t => t.IsCurrent);
        if (tab == _airTab)
        {
            if (current != null) _scheduler.Resync(current);
            else _scheduler.Reorder(anchor);
        }
        if (current != null) tab.ListBox.ScrollIntoView(current);

        string dir = spec.ByName
            ? (spec.Descending ? "Z → A" : "A → Z")
            : Loc.T(spec.Descending ? "najnowsze najpierw" : "najstarsze najpierw");
        string order = Loc.T(spec.ByName ? "nazwy" : "daty modyfikacji") + $" ({dir}, " +
                       Loc.T(spec.PerFolder ? "każdy folder osobno" : "cała playlista razem") + ").";
        AppendLog($"Playlista „{tab.Name}”: " + (auto ? "po dodaniu plików posortowano" : "posortowano") + " według " + order);
    }

    // ------------------------------------------------------------ historia emisji

    private void AddHistory(PlayItem item)
    {
        if (!item.IsJingle) _playCounts.Record(item.Path, DateTime.Now);   // liczniki do limitów dziennych / tygodniowych
        var entry = new HistoryEntry(DateTime.Now, item.Track?.Meta ?? item.Title, item.IsJingle, item.Path);
        HistoryStore.Append(entry);

        _history.Insert(0, entry);
        while (_history.Count > MaxHistoryRows)
            _history.RemoveAt(_history.Count - 1);
    }

    private void HistoryOpen_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(HistoryStore.FilePath))
        {
            AppendLog("Plik historii jeszcze nie istnieje – powstanie po odtworzeniu pierwszego utworu.");
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(HistoryStore.FilePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppendLog("Nie udało się otworzyć pliku historii: " + ex.Message);
        }
    }

    private void HistoryClear_Click(object sender, RoutedEventArgs e)
    {
        if (Loc.Msg(this, "Wyczyścić historię emisji (także plik CSV na dysku)?", "Radio Broadcaster",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        HistoryStore.Clear();
        _history.Clear();
    }

    // ------------------------------------------------------------ kolejka

    /// <summary>Prawy przycisk myszy zaznacza utwór pod kursorem (jeśli nie jest jeszcze zaznaczony).</summary>
    private static void SelectUnderCursor(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not ListBox lb) return;

        var d = e.OriginalSource as DependencyObject;
        while (d != null && d is not ListBoxItem)
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);

        if (d is ListBoxItem li && !li.IsSelected)
        {
            lb.SelectedItems.Clear();
            li.IsSelected = true;
        }
    }

    private void Enqueue_Click(object sender, RoutedEventArgs e) => QueueSelected(SelectedTab, atFront: false);

    /// <summary>Dodaje kopie zaznaczonych utworów (w kolejności z playlisty) na koniec lub początek kolejki.</summary>
    private void QueueSelected(PlaylistTab tab, bool atFront)
    {
        var selected = tab.ListBox.SelectedItems.Cast<TrackItem>().ToHashSet();
        var picks = tab.Tracks.Where(selected.Contains).ToList();
        if (picks.Count == 0)
        {
            AppendLog("Zaznacz utwory na playliście, żeby dodać je do kolejki.");
            return;
        }

        int at = atFront ? 0 : _queue.Count;
        foreach (var t in picks)
        {
            var copy = t.Clone();
            copy.Origin = t;   // po starcie kopii z kolejki podświetlamy oryginał na playliście
            _queue.Insert(at++, copy);
        }

        _scheduler.QueueChanged();
        string suffix = Loc.T(atFront ? (picks.Count == 1 ? " (jako następny)" : " (na początek)") : "");
        AppendLog(picks.Count == 1
            ? Loc.T($"Do kolejki: {picks[0].Meta}") + suffix
            : Loc.T($"Do kolejki: {picks.Count} utw.") + suffix);
    }

    private async Task AddToQueueAsync(IEnumerable<string> paths)
    {
        await AddTracksAsync(paths, _queue);
        _scheduler.QueueChanged();
    }

    private async void QueueAdd_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Filter = FileFilter, Title = Loc.T("Dodaj do kolejki") };
        if (dlg.ShowDialog(this) == true)
            await AddToQueueAsync(dlg.FileNames);
    }

    private async void Queue_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            await AddToQueueAsync(paths);
    }

    private void QueueRemove_Click(object sender, RoutedEventArgs e)
    {
        foreach (var t in QueueBox.SelectedItems.Cast<TrackItem>().ToList())
            _queue.Remove(t);
        _scheduler.QueueChanged();
    }

    private void QueueClear_Click(object sender, RoutedEventArgs e)
    {
        _queue.Clear();
        _scheduler.QueueChanged();
    }

    private void QueueUp_Click(object sender, RoutedEventArgs e)
    {
        int i = QueueBox.SelectedIndex;
        if (QueueBox.SelectedItems.Count != 1 || i <= 0) return;
        _queue.Move(i, i - 1);
        QueueBox.SelectedIndex = i - 1;
        _scheduler.QueueChanged();
    }

    private void QueueDown_Click(object sender, RoutedEventArgs e)
    {
        int i = QueueBox.SelectedIndex;
        if (QueueBox.SelectedItems.Count != 1 || i < 0 || i >= _queue.Count - 1) return;
        _queue.Move(i, i + 1);
        QueueBox.SelectedIndex = i + 1;
        _scheduler.QueueChanged();
    }

    private void Queue_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (QueueBox.SelectedItem is not TrackItem track) return;
        _scheduler.Request(track);   // zagraj teraz; znika z kolejki, gdy zacznie grać
        if (_engine.IsPlaying) _engine.Skip();
    }

    // ------------------------------------------------------------ zakładki playlist

    private PlaylistTab SelectedTab => _tabs[Math.Clamp(PlaylistTabs.SelectedIndex, 0, _tabs.Count - 1)];

    private PlaylistTab? TabFor(object sender) => _tabs.FirstOrDefault(t => ReferenceEquals(t.ListBox, sender));

    private void BuildTabs()
    {
        if (_settings.Playlists.Count == 0)
        {
            // migracja ze starego formatu ustawień (jedna playlista)
            _settings.Playlists.Add(new PlaylistData
            {
                Name = "Playlista 1",
                Tracks = _settings.Playlist ?? new List<string>()
            });
        }
        _settings.Playlist = null;

        foreach (var pd in _settings.Playlists)
            AddTab(string.IsNullOrWhiteSpace(pd.Name) ? $"Playlista {_tabs.Count + 1}" : pd.Name);

        _airTab = _tabs[Math.Clamp(_settings.ActivePlaylist, 0, _tabs.Count - 1)];
        PlaylistTabs.SelectedIndex = Math.Clamp(_settings.SelectedPlaylist, 0, _tabs.Count - 1);
        RefreshHeaders();
    }

    private PlaylistTab AddTab(string name)
    {
        var tab = new PlaylistTab(name);
        tab.Tracks.CollectionChanged += (_, _) =>
        {
            ScheduleSummaryUpdate();
            ScheduleFolderBreaks(tab);
        };

        var lb = new ListBox
        {
            SelectionMode = SelectionMode.Extended,
            AllowDrop = true,
            ItemsSource = tab.Tracks,
            ItemTemplate = (DataTemplate)FindResource("PlaylistTrackTemplate"),
            ItemContainerStyle = (Style)FindResource("PlaylistItemStyle"),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            BorderThickness = new Thickness(0),      // ramkę rysuje otoczka całej tabeli (poniżej)
            UseLayoutRounding = true,                // linie siatki zawsze na pełnych pikselach – bez przerw i rozmycia
            SnapsToDevicePixels = true
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(lb, ScrollBarVisibility.Disabled);
        // pasek zawsze widoczny – dzięki temu kolumny nagłówka zawsze pokrywają się z kolumnami wierszy
        ScrollViewer.SetVerticalScrollBarVisibility(lb, ScrollBarVisibility.Visible);
        lb.Drop += Playlist_Drop;
        lb.MouseDoubleClick += Playlist_DoubleClick;
        lb.PreviewMouseRightButtonDown += SelectUnderCursor;

        var menu = new ContextMenu();
        var toEnd = new MenuItem { Header = Loc.T("Dodaj do kolejki") };
        toEnd.Click += (_, _) => QueueSelected(tab, atFront: false);
        var asNext = new MenuItem { Header = Loc.T("Zagraj jako następny (początek kolejki)") };
        asNext.Click += (_, _) => QueueSelected(tab, atFront: true);
        menu.Items.Add(toEnd);
        menu.Items.Add(asNext);
        menu.Items.Add(new Separator());
        var copyTo = new MenuItem { Header = Loc.T("Kopiuj do playlisty") };
        copyTo.Items.Add(new MenuItem { Header = Loc.T("(brak innych playlist)"), IsEnabled = false });   // żeby pozycja miała strzałkę; lista powstaje przy otwarciu menu
        menu.Opened += (_, _) => FillCopyMenu(copyTo, tab);
        menu.Items.Add(copyTo);
        var editTags = new MenuItem { Header = Loc.T("Edytuj tagi…") };
        editTags.Click += (_, _) => EditTags(tab.ListBox.SelectedItems.Cast<TrackItem>().ToList());
        menu.Items.Add(editTags);
        lb.ContextMenu = menu;

        var header = new TextBlock { Text = name };
        // nagłówek kolumn: dokładnie nad kolumnami wierszy (lista ma stały pasek przewijania, więc po prawej zostawiamy jego szerokość);
        // pas za paskiem przewijania ma to samo tło i dolną linię co nagłówek, żeby linia nagłówka była ciągła na całą szerokość
        var tableHeader = (FrameworkElement)FindResource("PlaylistHeader");
        tableHeader.Margin = new Thickness(0, 0, SystemParameters.VerticalScrollBarWidth, 0);
        var headerStrip = new Border { BorderThickness = new Thickness(0, 0, 0, 1), SnapsToDevicePixels = true };
        headerStrip.SetResourceReference(Border.BackgroundProperty, "TableHeaderBg");
        headerStrip.SetResourceReference(Border.BorderBrushProperty, "GridLineBr");
        var content = new Grid { UseLayoutRounding = true, SnapsToDevicePixels = true };
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(lb, 1);
        content.Children.Add(headerStrip);
        content.Children.Add(tableHeader);
        content.Children.Add(lb);

        // zewnętrzna ramka tabeli
        var frame = new Border { BorderThickness = new Thickness(1), Child = content, SnapsToDevicePixels = true };
        frame.SetResourceReference(Border.BorderBrushProperty, "BorderBr");
        var item = new TabItem { Header = header, Content = frame };
        Loc.Apply(frame);

        tab.ListBox = lb;
        tab.TabItem = item;
        tab.Header = header;

        _tabs.Add(tab);
        PlaylistTabs.Items.Add(item);
        if (SearchActive) ApplyFilterTo(tab);
        return tab;
    }

    // ------------------------------------------------------------ kopiowanie utworów między playlistami

    /// <summary>Wypełnia podmenu „Kopiuj do playlisty” nazwami pozostałych playlist (aktualnymi w chwili otwarcia menu).</summary>
    private void FillCopyMenu(MenuItem parent, PlaylistTab source)
    {
        parent.Items.Clear();
        var others = _tabs.Where(t => !ReferenceEquals(t, source)).ToList();
        if (others.Count == 0)
        {
            parent.Items.Add(new MenuItem { Header = Loc.T("(brak innych playlist)"), IsEnabled = false });
            return;
        }

        foreach (var target in others)
        {
            var mi = new MenuItem { Header = target.Name.Replace("_", "__") };   // „_” w nazwie nie może zostać klawiszem dostępu
            var t = target;
            mi.Click += (_, _) => CopySelectedTo(source, t);
            parent.Items.Add(mi);
        }
    }

    /// <summary>Kopiuje zaznaczone utwory (w kolejności z playlisty źródłowej) na koniec playlisty docelowej; źródło zostaje bez zmian.</summary>
    private void CopySelectedTo(PlaylistTab source, PlaylistTab target)
    {
        var selected = source.ListBox.SelectedItems.Cast<TrackItem>().ToHashSet();
        if (selected.Count == 0)
        {
            AppendLog("Zaznacz utwory do skopiowania.");
            return;
        }

        var ordered = source.Tracks.Where(selected.Contains).ToList();

        // „Bez duplikatów”: utwory, które są już na playliście docelowej, pomijamy (jak przy dodawaniu plików)
        var existing = NoDupCheck.IsChecked == true
            ? new HashSet<string>(target.Tracks.Select(x => NormalizePath(x.Path)), StringComparer.OrdinalIgnoreCase)
            : null;

        int added = 0, skipped = 0;
        foreach (var t in ordered)
        {
            if (existing != null && !existing.Add(NormalizePath(t.Path)))
            {
                skipped++;
                continue;
            }
            target.Tracks.Add(t.Clone());
            added++;
        }

        if (added > 0)
        {
            ApplyAutoSort(target);
            SaveSettings();
        }

        AppendLog(skipped > 0
            ? $"Skopiowano {added} utw. do playlisty „{target.Name}” (pominięto duplikaty: {skipped})."
            : $"Skopiowano {added} utw. do playlisty „{target.Name}”.");
    }

    /// <summary>Nazwy zakładek; ta, z której gra antena, ma znacznik ▶ i pogrubienie.</summary>
    private void RefreshHeaders()
    {
        foreach (var t in _tabs)
        {
            bool air = ReferenceEquals(t, _airTab);
            t.Header.Text = (air ? "▶ " : "") + t.Name + (SearchActive ? $" ({t.Tracks.Count(Matches)})" : "");
            t.Header.FontWeight = air ? FontWeights.Bold : FontWeights.Normal;
        }
    }

    private void SetAirTab(PlaylistTab tab)
    {
        if (ReferenceEquals(_airTab, tab)) return;

        _airTab = tab;
        _scheduler.SetPlaylist(tab.Tracks);
        RefreshHeaders();
        AppendLog($"Na antenie playlista: „{tab.Name}”" + (_engine.IsPlaying ? " (od następnego utworu)." : "."));
    }

    private void SetAir_Click(object sender, RoutedEventArgs e) => SetAirTab(SelectedTab);

    private void NewPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new InputDialog(this, "Nowa playlista", "Nazwa playlisty:", $"Playlista {_tabs.Count + 1}");
        if (dlg.ShowDialog() != true || dlg.Value.Length == 0) return;

        var tab = AddTab(dlg.Value);
        PlaylistTabs.SelectedItem = tab.TabItem;
        RefreshHeaders();
    }

    private void RenamePlaylist_Click(object sender, RoutedEventArgs e)
    {
        var tab = SelectedTab;
        var dlg = new InputDialog(this, "Zmień nazwę playlisty", "Nazwa playlisty:", tab.Name);
        if (dlg.ShowDialog() != true || dlg.Value.Length == 0) return;

        tab.Name = dlg.Value;
        RefreshHeaders();
    }

    private void DeletePlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_tabs.Count <= 1)
        {
            Loc.Msg(this, "Musi zostać co najmniej jedna playlista.", "Radio Broadcaster",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var tab = SelectedTab;
        if (tab.Tracks.Count > 0 &&
            Loc.Msg(this,
                $"Usunąć playlistę „{tab.Name}” (utworów: {tab.Tracks.Count})?\nPliki na dysku zostaną nietknięte.",
                "Radio Broadcaster", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        int idx = _tabs.IndexOf(tab);
        _tabs.RemoveAt(idx);
        PlaylistTabs.Items.Remove(tab.TabItem);

        var neighbour = _tabs[Math.Min(idx, _tabs.Count - 1)];
        PlaylistTabs.SelectedItem = neighbour.TabItem;
        if (ReferenceEquals(tab, _airTab)) SetAirTab(neighbour);
        RefreshHeaders();
    }

    // ------------------------------------------------------------ dżingle

    private async void AddJingles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Filter = FileFilter, Title = Loc.T("Dodaj dżingle") };
        if (dlg.ShowDialog(this) == true)
            await AddTracksAsync(dlg.FileNames, _jingles);
    }

    private async void Jingle_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            await AddTracksAsync(paths, _jingles);
    }

    private void RemoveJingle_Click(object sender, RoutedEventArgs e)
    {
        foreach (var t in JingleBox.SelectedItems.Cast<TrackItem>().ToList())
            _jingles.Remove(t);
    }

    private void JingleNow_Click(object sender, RoutedEventArgs e)
    {
        if (_jingles.Count == 0)
        {
            AppendLog("Brak dżingli – dodaj pliki w zakładce „Dżingle”.");
            return;
        }
        _scheduler.ForceJingle();
        if (_engine.IsPlaying) _engine.Skip();
    }
}

/// <summary>Zakładka playlisty w oknie: nazwa, utwory i kontrolki (nie jest zapisywana wprost – patrz PlaylistData).</summary>
internal sealed class PlaylistTab
{
    public PlaylistTab(string name) => Name = name;

    public string Name { get; set; }
    public ObservableCollection<TrackItem> Tracks { get; } = new();
    public ListBox ListBox { get; set; } = null!;
    public TabItem TabItem { get; set; } = null!;
    public TextBlock Header { get; set; } = null!;
}
