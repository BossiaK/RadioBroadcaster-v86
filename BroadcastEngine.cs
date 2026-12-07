using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using System.Diagnostics;
using NAudio.Lame;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace RadioBroadcaster;

/// <summary>
/// Silnik nadawania: dekoduje pliki (FLAC/MP3/...) przez Media Foundation, wyrównuje głośność (LUFS + limiter),
/// i wysyła go w czasie rzeczywistym na jeden lub kilka serwerów Icecast (każdy ma własne wyjście: połączenie + enkoder MP3 LAME).
/// Jeden strumień na całą sesję => brak przerw między utworami; opcjonalnie miks (crossfade) końcówki utworu z początkiem następnego.
/// Następny utwór jest pobierany z wyprzedzeniem, żeby zdążyć zmierzyć jego głośność.
/// </summary>
public sealed class BroadcastEngine
{
    private int _rate = 44100;                     // częstotliwość próbkowania bieżącej sesji (44100 / 48000)
    private WaveFormat PcmFormat => new(_rate, 16, 2);
    private double BytesPerSecond => _rate * 4.0;
    private int ChunkBytes => _rate / 10 * 4;      // 100 ms (17640 B przy 44,1 kHz; 19200 B przy 48 kHz)
    private const double LeadSeconds = 1.0;        // ile audio wysyłamy "na zapas" względem zegara
    /// <summary>Próg przekazywany do skanera ciszy: ustawiony ręcznie albo znacznik „automatycznie” (osobny próg dla każdego pliku).</summary>
    private int SilenceThr => _s.SilenceAutoThreshold ? SilenceScanner.AutoThreshold : _s.SilenceThresholdDb;

    private const double TailRampSeconds = 0.03;   // wyciszenie tuż przed miejscem cięcia utworu (przycięta cisza)
    private const double JingleKeepSeconds = 0.05;  // ile ciszy zostaje na styku dżingla z utworem i przy „usuń całą ciszę”
    private const double RemoveAll = -1;            // „usuń całą ciszę” (wartość ustawienia SilenceRemoveSeconds)

    private readonly Stopwatch _clock = new();
    private readonly Stopwatch _progressWatch = Stopwatch.StartNew();
    private double _sent;
    private volatile bool _skip;
    private volatile bool _localMonitor;
    private double _volume = 1.0;               // pozycja suwaka 0..1
    private volatile float _volumeGain = 1f;    // docelowe wzmocnienie (amplituda)
    private float _volumeApplied = 1f;          // wzmocnienie użyte w poprzednim kawałku (tylko wątek silnika)
    private CancellationTokenSource? _cts;      // cała pętla silnika (żyje, dopóki gra muzyka i/lub działa nadawanie)
    private CancellationTokenSource? _playCts;  // bieżące odtwarzanie (zatrzymanie Play nie rusza nadawania)
    private Task? _task;
    private AppSettings _s = new();
    private WaveOutEvent? _out;
    private BufferedWaveProvider? _monitorBuffer;
    private bool _idleReported;

    // Dwa niezależne przełączniki: odtwarzanie (Play) i nadawanie (połączenie z serwerami).
    private readonly object _stateLock = new();
    private bool _playing;          // gra playlista
    private bool _broadcasting;     // nadawanie włączone (wyjścia do serwerów istnieją)
    private volatile bool _playActive;   // pętla odtwarzania naprawdę pracuje (do czekania na jej zakończenie)
    private bool _showLabel;        // przy kilku serwerach dopisujemy nazwę serwera do komunikatów
    private volatile string? _lastTitle;   // ostatni opis „Now playing” – dla serwera włączonego w trakcie gry

    private readonly object _outLock = new();
    private volatile IReadOnlyList<ServerOutput> _outputs = Array.Empty<ServerOutput>();
    private readonly object _statusLock = new();
    private string? _lastStatus;

    private PlayItem? _upcoming;
    private Task<double?>? _upcomingAnalysis;
    private bool _prevJingle;          // poprzedni element na antenie był dżinglem (następny utwór wchodzi wtedy bez ciszy na początku)
    private bool _currentIsJingle;     // bieżący element to dżingiel (następny utwór skanujemy pod kątem ciszy z wyprzedzeniem)
    private readonly HashSet<string> _warmed = new();
    private int _prefetchEpoch;   // epoka schedulera z ostatniej próby pobrania następnego utworu

    public event Action<string>? Log;
    /// <summary>Zbiorczy status (ON AIR): "Na antenie" = wszystkie serwery połączone, "Na antenie (1/2 serwerów)" = część.</summary>
    public event Action<string>? StatusChanged;
    /// <summary>Status pojedynczego serwera (Id serwera, tekst statusu).</summary>
    public event Action<string, string>? ServerStatusChanged;
    public event Action<PlayItem?>? NowPlayingChanged;
    /// <summary>Element naprawdę wystartował na antenie (plik otwarty) – do historii emisji.</summary>
    public event Action<PlayItem>? Played;
    public event Action<TimeSpan, TimeSpan>? Progress;
    /// <summary>Łączna liczba słuchaczy na wszystkich serwerach (null = nieznana / brak połączenia) + opis per serwer.</summary>
    public event Action<int?, string>? ListenersChanged;

    /// <summary>Wywoływane z wątku silnika – musi samo zadbać o synchronizację (Dispatcher).</summary>
    public Func<PlayItem?>? NextProvider { get; set; }

    /// <summary>Numer "epoki" schedulera; gdy się zmieni, wcześniej pobrany utwór jest unieważniany.</summary>
    public Func<int>? EpochProvider { get; set; }

    /// <summary>Gra playlista (przycisk Play) – niezależnie od tego, czy nadajemy na serwery.</summary>
    public bool IsPlaying { get { lock (_stateLock) return _playing; } }

    /// <summary>Nadawanie włączone (silnik utrzymuje połączenia z włączonymi serwerami) – niezależnie od tego, czy gra muzyka.</summary>
    public bool IsBroadcasting { get { lock (_stateLock) return _broadcasting; } }

    /// <summary>Czy wyjście tego serwera jest teraz uruchomione (połączone albo próbuje się łączyć).</summary>
    public bool IsServerActive(string id)
    {
        foreach (var o in _outputs)
            if (o.Id == id) return true;
        return false;
    }

    private bool LoopRunning => _task is { IsCompleted: false } && _cts is { IsCancellationRequested: false };

    /// <summary>Korektor 5-pasmowy na wyjściu (całość sygnału idącego na antenę i do odsłuchu).</summary>
    public Equalizer Eq { get; } = new();

    /// <summary>Imager / poszerzacz stereo na wyjściu (po korektorze; dotyczy anteny i odsłuchu lokalnego).</summary>
    public StereoImager Stereo { get; } = new();

    public bool LocalMonitor
    {
        get => _localMonitor;
        set => _localMonitor = value;
    }

    /// <summary>
    /// Głośność wyjścia strumienia: 0..1 (pozycja suwaka). Krzywa kwadratowa (50 % ≈ -12 dB),
    /// zmiana działa od razu, płynnie (bez trzasków). Odsłuch lokalny słyszy to samo co antena.
    /// </summary>
    public double Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0.0, 1.0);
            _volumeGain = (float)(_volume * _volume);
        }
    }

    /// <summary>
    /// Play: zaczyna odtwarzać playlistę. Nie wymaga nadawania – bez połączenia z serwerami gra „na sucho”
    /// (słychać ją w odsłuchu lokalnym). Jeśli nadawanie jest włączone, ten sam dźwięk idzie na serwery.
    /// </summary>
    public void StartPlayback(AppSettings settings)
    {
        lock (_stateLock)
        {
            if (_playing) return;
        }

        EnsureLoop(settings);
        _volumeApplied = _volumeGain;
        _idleReported = false;
        _skip = false;
        _upcoming = null;
        _upcomingAnalysis = null;

        // pętla silnika (świeżo uruchomiona albo nadająca ciszę) przechodzi teraz do grania
        lock (_stateLock) _playing = true;
    }

    /// <summary>
    /// Stop: zatrzymuje odtwarzanie. Jeśli nadawanie jest włączone, połączenia z serwerami zostają (idzie cisza) –
    /// jeśli nie, silnik kończy pracę.
    /// </summary>
    public async Task StopPlaybackAsync()
    {
        bool broadcasting;
        lock (_stateLock)
        {
            if (!_playing) return;
            _playing = false;
            _playCts?.Cancel();
            broadcasting = _broadcasting;
        }

        if (broadcasting)
        {
            // silnik przechodzi na nadawanie ciszy – czekamy tylko, aż pętla odtwarzania skończy
            while (_playActive) await Task.Delay(20);
        }
        else
        {
            await ShutdownLoopAsync();
        }

        _lastTitle = null;
        NowPlayingChanged?.Invoke(null);
        Log?.Invoke("Odtwarzanie zatrzymane.");
    }

    /// <summary>
    /// Włącza nadawanie: łączy ze wszystkimi serwerami zaznaczonymi na liście. Można to zrobić w trakcie grania
    /// (słuchacze dostają od razu bieżący dźwięk) albo przy zatrzymanym odtwarzaniu (wtedy na serwery idzie cisza,
    /// żeby połączenie nie wygasło). Zwraca false, gdy żaden serwer nie jest zaznaczony.
    /// </summary>
    public bool StartBroadcast(AppSettings settings)
    {
        lock (_stateLock)
        {
            if (_broadcasting) return true;
        }

        var servers = settings.Servers.Where(x => x.Enabled).Select(x => x.Clone()).ToList();
        if (servers.Count == 0)
        {
            Log?.Invoke("Brak włączonych serwerów – zaznacz co najmniej jeden w zakładce „Serwery”.");
            return false;
        }

        EnsureLoop(settings);

        lock (_statusLock) _lastStatus = null;
        _showLabel = settings.Servers.Count > 1;
        var outs = servers.Select(CreateOutput).ToList();
        lock (_outLock)
        {
            _outputs = outs;
            lock (_stateLock) _broadcasting = true;
        }

        UpdateAggregate();   // „Łączenie...”
        var token = _cts!.Token;
        foreach (var o in outs) o.Start(token);
        return true;
    }

    /// <summary>Wyłącza nadawanie: rozłącza wszystkie serwery. Odtwarzanie (jeśli trwa) gra dalej.</summary>
    public async Task StopBroadcastAsync()
    {
        IReadOnlyList<ServerOutput> outs;
        lock (_outLock)
        {
            lock (_stateLock)
            {
                if (!_broadcasting) return;
                _broadcasting = false;
            }
            outs = _outputs;
            _outputs = Array.Empty<ServerOutput>();
        }

        await Task.WhenAll(outs.Select(o => o.StopAsync()));
        UpdateAggregate();   // „Rozłączony”
        ListenersChanged?.Invoke(null, "");
        Log?.Invoke("Nadawanie zatrzymane.");

        bool stillPlaying;
        lock (_stateLock) stillPlaying = _playing;
        if (!stillPlaying) await ShutdownLoopAsync();
    }

    /// <summary>
    /// Włącza jeden serwer w trakcie nadawania – pozostałe serwery i odtwarzanie nie są ruszane.
    /// Zwraca false, gdy nadawanie nie jest włączone.
    /// </summary>
    public bool StartServer(ServerConfig cfg)
    {
        ServerOutput output;
        lock (_outLock)
        {
            lock (_stateLock)
            {
                if (!_broadcasting) return false;
            }
            if (_outputs.Any(x => x.Id == cfg.Id)) return true;

            output = CreateOutput(cfg.Clone());
            _outputs = _outputs.Append(output).ToList();
        }

        UpdateAggregate();
        output.Start(_cts!.Token);
        Log?.Invoke($"Włączono serwer: {cfg.DisplayName}");
        return true;
    }

    /// <summary>
    /// Wyłącza (rozłącza) jeden serwer w trakcie nadawania i czeka, aż zwolni mountpoint. Pozostałe serwery i odtwarzanie
    /// grają dalej, a ustawienia tego serwera można zmienić i włączyć go z powrotem.
    /// </summary>
    public async Task StopServerAsync(string id)
    {
        ServerOutput? found;
        lock (_outLock)
        {
            found = _outputs.FirstOrDefault(x => x.Id == id);
            if (found == null) return;
            var removed = found;
            _outputs = _outputs.Where(x => !ReferenceEquals(x, removed)).ToList();
        }

        UpdateAggregate();
        await found.StopAsync();
        OnOutputListeners(found);   // suma słuchaczy bez tego serwera
        UpdateAggregate();
        Log?.Invoke($"Wyłączono serwer: {found.Name}");
    }

    /// <summary>Natychmiastowe zatrzymanie wszystkiego (zamykanie programu).</summary>
    public void RequestStop() => _cts?.Cancel();

    private ServerOutput CreateOutput(ServerConfig cfg)
    {
        var o = new ServerOutput(cfg, _rate, _showLabel, m => Log?.Invoke(m), OnOutputStatus, OnOutputListeners);
        var title = _lastTitle;
        if (!string.IsNullOrEmpty(title)) o.SetNowPlaying(title);   // serwer włączony w trakcie grania od razu dostaje bieżący tytuł
        return o;
    }

    /// <summary>Uruchamia pętlę silnika, jeśli jeszcze nie pracuje (gra muzyka i/lub działa nadawanie).</summary>
    private void EnsureLoop(AppSettings settings)
    {
        _s = settings;
        if (LoopRunning) return;

        // Silnik gra w 48 kHz, jeśli choć jeden włączony serwer nadaje w 48 / 96 / 192 kHz (pliki 48 kHz nie są wtedy przeliczane);
        // w przeciwnym razie w 44,1 kHz. Serwer o innej częstotliwości przelicza strumień u siebie – także serwer
        // włączony później, w trakcie pracy silnika (częstotliwość silnika zmienia się tylko przy jego ponownym uruchomieniu).
        _rate = settings.Servers.Any(c => c.Enabled && c.StreamRate % 48000 == 0) ? 48000 : 44100;
        Eq.SampleRate = _rate;
        Stereo.SampleRate = _rate;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _task = Task.Run(() => RunAsync(token));
    }

    private async Task ShutdownLoopAsync()
    {
        var cts = _cts;
        var t = _task;
        try { cts?.Cancel(); } catch { }
        if (t != null)
        {
            try { await t; } catch { }
        }
    }

    public void Skip() => _skip = true;

    private volatile float _seekTo = -1f;   // żądane przewinięcie (ułamek długości utworu 0..1); -1 = brak

    /// <summary>
    /// Przewija bieżący utwór do pozycji wyrażonej jako ułamek jego długości (0..1). Wykonywane przy najbliższym kawałku audio
    /// (z krótkim wyciszeniem w miejscu cięcia, bez trzasku). Nie działa w trakcie miksu z następnym utworem ani w utworze
    /// o nieznanej długości.
    /// </summary>
    public void Seek(double fraction) => _seekTo = (float)Math.Clamp(fraction, 0.0, 1.0);

    // ------------------------------------------------------------------

    private async Task RunAsync(CancellationToken ct)
    {
        // Pętla działa, dopóki gra muzyka i/lub trwa nadawanie. Odtwarzanie (Play) i nadawanie (połączenia z serwerami)
        // są niezależne: bez grania na włączone serwery idzie cisza, a bez nadawania muzyka gra „na sucho”.
        while (!ct.IsCancellationRequested)
        {
            CancellationTokenSource? pcts = null;
            lock (_stateLock)
            {
                if (_playing)
                {
                    pcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    _playCts = pcts;
                    _playActive = true;
                }
            }

            if (pcts != null)
            {
                try
                {
                    await Task.Run(() => Broadcast(pcts.Token));
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                        Log?.Invoke("Błąd: " + ex.Message);
                }
                finally
                {
                    lock (_stateLock)
                    {
                        _playCts = null;
                        _playActive = false;
                    }
                    pcts.Dispose();
                }

                if (ct.IsCancellationRequested) break;

                // odtwarzanie przerwał błąd (a nie Stop) – krótka przerwa i próba od nowa
                bool failed;
                lock (_stateLock) failed = _playing;
                if (failed)
                {
                    try { await Task.Delay(2000, ct); }
                    catch (OperationCanceledException) { break; }
                }
                continue;
            }

            // nie gramy, ale nadajemy: na serwery idzie cisza, żeby połączenia nie wygasły
            try
            {
                await Task.Run(() => IdleLoop(ct));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                    Log?.Invoke("Błąd: " + ex.Message);
                try { await Task.Delay(1000, ct); }
                catch (OperationCanceledException) { break; }
            }
        }

        try { await Task.WhenAll(_outputs.Select(o => o.Completion)); } catch { }

        CloseMonitor();
        lock (_stateLock)
        {
            _playing = false;
            _broadcasting = false;
        }
        UpdateAggregate();
    }

    /// <summary>Gdy nie gra muzyka, a nadawanie jest włączone: pilnuje tempa czasu rzeczywistego i wysyła ciszę do serwerów.</summary>
    private void IdleLoop(CancellationToken ct)
    {
        CloseMonitor();   // bez grania nie ma czego odsłuchiwać
        var silence = new byte[ChunkBytes];
        _clock.Restart();
        _sent = 0;

        while (!ct.IsCancellationRequested && !IsPlaying)
            Feed(silence, silence.Length, ct, toMonitor: false);
    }

    /// <summary>Status jednego wyjścia → zdarzenie dla listy serwerów + przeliczenie statusu zbiorczego.</summary>
    private void OnOutputStatus(ServerOutput output, string status)
    {
        ServerStatusChanged?.Invoke(output.Id, status);
        UpdateAggregate();
    }

    /// <summary>
    /// Zbiorczy status nadawania: "Na antenie" = wszystkie włączone serwery połączone, "Na antenie (1/2 serwerów)" = część,
    /// "Rozłączony" = nadawanie wyłączone.
    /// </summary>
    private void UpdateAggregate()
    {
        var outs = _outputs;
        string aggregate;

        if (!IsBroadcasting)
        {
            aggregate = "Rozłączony";
        }
        else if (outs.Count == 0)
        {
            aggregate = "Brak włączonych serwerów";
        }
        else
        {
            int total = outs.Count;
            int on = outs.Count(o => o.IsConnected);
            aggregate =
                on == total ? "Na antenie"
                : on > 0 ? $"Na antenie ({on}/{total} serwerów)"
                : outs.Any(o => o.Status.StartsWith("Ponowne", StringComparison.Ordinal)) ? "Ponowne łączenie za 5 s..."
                : "Łączenie...";
        }

        lock (_statusLock)
        {
            if (_lastStatus == aggregate) return;
            _lastStatus = aggregate;
        }
        StatusChanged?.Invoke(aggregate);
    }

    /// <summary>Zmiana liczby słuchaczy na jednym serwerze → suma ze wszystkich serwerów.</summary>
    private void OnOutputListeners(ServerOutput _)
    {
        int? total = null;
        var lines = new List<string>();
        foreach (var o in _outputs)
        {
            if (o.Listeners is not int n) continue;
            total = (total ?? 0) + n;
            lines.Add($"{o.Name}: {n}");
        }
        ListenersChanged?.Invoke(total, string.Join("\n", lines));
    }

    private bool AnyConnected()
    {
        foreach (var o in _outputs)
            if (o.IsConnected) return true;
        return false;
    }

    /// <summary>
    /// Czeka (bez grania), aż choć jeden serwer będzie połączony – bez połączenia nie "przepada" kolejny utwór.
    /// Gdy nadawanie jest wyłączone (albo nie ma włączonych serwerów), nie czeka wcale – muzyka gra „na sucho”.
    /// Zwraca false, gdy odtwarzanie zatrzymano w międzyczasie.
    /// </summary>
    private bool WaitForConnection(CancellationToken ct)
    {
        if (!NeedsConnection()) return !ct.IsCancellationRequested;

        while (!ct.IsCancellationRequested && NeedsConnection())
            Thread.Sleep(200);

        if (ct.IsCancellationRequested) return false;

        // po przerwie liczymy tempo nadawania od nowa
        _clock.Restart();
        _sent = 0;
        return true;
    }

    /// <summary>Nadawanie jest włączone, ma serwery, ale żaden nie jest jeszcze połączony.</summary>
    private bool NeedsConnection() => IsBroadcasting && _outputs.Count > 0 && !AnyConnected();

    private PlayItem? FetchNext(CancellationToken ct)
    {
        try { return NextProvider?.Invoke(); }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                Log?.Invoke("Błąd pobierania kolejnego utworu: " + ex.Message);
            return null;
        }
    }

    private Task<double?>? StartAnalysis(PlayItem item)
    {
        if (_s.TrimSilence || (_s.TrimJingleSilence && (item.IsJingle || _currentIsJingle))) SilenceScanner.Warm(item.Path, SilenceThr);   // skan ciszy w tle, razem z pomiarem głośności
        if (!_s.NormalizeEnabled) return null;
        string path = item.Path;
        return Task.Run<double?>(() => LoudnessAnalyzer.GetLoudness(path));
    }

    /// <summary>Otwarty utwór: czytnik + strumień float (stereo 44.1 kHz) z korektą głośności i limiterem.</summary>
    private sealed class Deck : IDisposable
    {
        public Deck(PlayItem item, MediaFoundationReader reader, ISampleProvider source)
        {
            Item = item;
            Reader = reader;
            Source = source;
            Total = reader.TotalTime;
            End = Total;
            SoundEnd = Total;
        }

        public PlayItem Item { get; }
        public MediaFoundationReader Reader { get; }
        public ISampleProvider Source { get; }
        public TimeSpan Total { get; }

        // przycinanie ciszy: grany fragment pliku to [Start, End]; LeadSilence = cisza zostawiona przed pierwszym dźwiękiem
        public TimeSpan Start { get; set; }
        public TimeSpan End { get; set; }
        public TimeSpan LeadSilence { get; set; }

        /// <summary>Koniec ostatniego dźwięku wg skanu ciszy (bez skanu = koniec pliku).</summary>
        public TimeSpan SoundEnd { get; set; }

        /// <summary>
        /// Punkt, do którego liczymy fade out i miks: ostatni dźwięk (+ drobny zapas), a nie koniec pliku ani kawałek zostawionej ciszy –
        /// inaczej przy zostawionej ciszy fade kończyłby się już w ciszy, a miks nakładał ciszę na ciszę (słychać dziurę i skrócone przejście).
        /// </summary>
        public TimeSpan FadeEnd
        {
            get
            {
                var e = SoundEnd + TimeSpan.FromSeconds(0.05);
                return e < End ? e : End;
            }
        }

        public void Dispose() => Reader.Dispose();
    }

    private void Broadcast(CancellationToken ct)
    {
        var silence = new byte[ChunkBytes];
        Deck? carry = null;   // utwór rozpoczęty w trakcie miksu – gra dalej, już ogłoszony

        _clock.Restart();
        _sent = 0;

        while (!ct.IsCancellationRequested)
        {
            Deck? deck = carry;
            carry = null;
            bool startedInMix = deck != null;   // utwór rozpoczęty w miksie ma już płynne wejście – bez fade in

            if (deck == null)
            {
                // następny utwór startuje dopiero, gdy jest dokąd nadawać
                if (!WaitForConnection(ct)) break;

                PlayItem? item;
                Task<double?>? analysis = null;

                int epoch = EpochProvider?.Invoke() ?? 0;
                if (_upcoming != null && _upcoming.Epoch == epoch)
                {
                    item = _upcoming;
                    analysis = _upcomingAnalysis;
                }
                else
                {
                    item = FetchNext(ct);
                    if (item != null) analysis = StartAnalysis(item);
                }
                _upcoming = null;
                _upcomingAnalysis = null;

                if (item == null)
                {
                    if (!_idleReported)
                    {
                        _idleReported = true;
                        NowPlayingChanged?.Invoke(null);
                        Log?.Invoke("Brak utworów do odtworzenia – nadaję ciszę.");
                    }
                    Feed(silence, silence.Length, ct);
                    continue;
                }

                double gainDb = ResolveGain(item, analysis, ct);
                if (ct.IsCancellationRequested) return;

                Announce(item);

                deck = OpenDeck(item, gainDb, afterJingle: _prevJingle && !item.IsJingle);
                if (deck == null)
                {
                    // krótka pauza, żeby przy samych uszkodzonych plikach nie kręcić się w pętli
                    Feed(new byte[ChunkBytes], ChunkBytes, ct);
                    continue;
                }

                Played?.Invoke(item);
            }

            bool wasJingle = deck.Item.IsJingle;
            carry = PlayDeck(deck, fadeIn: !startedInMix, ct);
            _prevJingle = carry != null ? carry.Item.IsJingle : wasJingle;
        }

        carry?.Dispose();
    }

    private void Announce(PlayItem item)
    {
        _idleReported = false;
        NowPlayingChanged?.Invoke(item);
        Log?.Invoke((item.IsJingle ? "Dżingiel: " : "Gra: ") + item.Title);
        if (item.IsJingle && _s.HideJingleMetadata) return;   // opcja: nie przekazuj tagów dżingli na serwery
        _lastTitle = item.Title;
        foreach (var o in _outputs) o.SetNowPlaying(item.Title);
    }

    /// <summary>Czeka (nadając ciszę) na wynik pomiaru głośności i wylicza korektę w dB.</summary>
    private double ResolveGain(PlayItem item, Task<double?>? analysis, CancellationToken ct)
    {
        if (analysis == null) return 0;

        var silence = new byte[ChunkBytes];
        int waited = 0;
        while (!analysis.IsCompleted && waited < 25 && !ct.IsCancellationRequested)
        {
            Feed(silence, silence.Length, ct);
            waited++;
        }

        if (!analysis.IsCompleted)
        {
            Log?.Invoke("Pomiar głośności trwa zbyt długo – ten utwór gra bez korekty.");
            return 0;
        }

        return ComputeGain(item, analysis);
    }

    /// <summary>Korekta w dB na podstawie ZAKOŃCZONEGO pomiaru (bez czekania).</summary>
    private double ComputeGain(PlayItem item, Task<double?>? analysis)
    {
        if (analysis == null) return 0;

        double? lufs = analysis.IsCompletedSuccessfully ? analysis.Result : null;
        if (lufs == null)
        {
            Log?.Invoke($"Nie udało się zmierzyć głośności: {Path.GetFileName(item.Path)} (gra bez korekty).");
            return 0;
        }

        double gain = Math.Clamp(_s.TargetLufs - lufs.Value, -24.0, Math.Max(0, _s.MaxBoostDb));
        Log?.Invoke($"Głośność {lufs.Value:0.0} LUFS → korekta {gain:+0.0;-0.0;0.0} dB (cel {_s.TargetLufs} LUFS)");
        return gain;
    }

    /// <summary>Otwiera plik i nakłada korektę głośności + limiter. Zwraca null (z wpisem w logu), gdy się nie da.</summary>
    private Deck? OpenDeck(PlayItem item, double gainDb, int scanWaitMs = 1000, double? removeStartOverride = null, bool afterJingle = false)
    {
        MediaFoundationReader? reader = null;
        try
        {
            ISampleProvider sp = AudioSource.Open(item.Path, out reader, _rate);

            bool limiter = _s.LimiterEnabled;
            if (Math.Abs(gainDb) > 0.01 || limiter)
                sp = new GainLimiterSampleProvider(sp, (float)Math.Pow(10.0, gainDb / 20.0), limiter);

            var deck = new Deck(item, reader, sp);
            // dżingle (osobna opcja) wchodzą bez ciszy na początku i na końcu, a utwór grany tuż po dżinglu – bez ciszy na początku
            // (nawet przy wyłączonym przycinaniu ciszy w utworach); inaczej między utworem a dżinglem słychać dziurę
            bool jingleTrim = _s.TrimJingleSilence;   // osobna opcja: dżingle i styk dżingla z utworem
            if (item.IsJingle)
            {
                if (jingleTrim)
                    ApplySilenceTrim(deck, scanWaitMs, RemoveAll, RemoveAll, trimEnd: true);
            }
            else if (_s.TrimSilence)
            {
                // osobne opcje: cisza na początku i cisza na końcu (po dżinglu początek i tak jest skracany – opcja dżingli)
                double removeStart = afterJingle && jingleTrim ? RemoveAll
                    : !_s.TrimSilenceStart ? 0
                    : removeStartOverride ?? _s.SilenceRemoveSeconds;
                if (removeStart != 0 || _s.TrimSilenceEnd)
                    ApplySilenceTrim(deck, scanWaitMs, removeStart,
                        _s.TrimSilenceEnd ? _s.SilenceRemoveSeconds : 0, trimEnd: _s.TrimSilenceEnd);
            }
            else if (afterJingle && jingleTrim)
            {
                ApplySilenceTrim(deck, scanWaitMs, RemoveAll, RemoveAll, trimEnd: false);
            }
            return deck;
        }
        catch (Exception ex)
        {
            try { reader?.Dispose(); } catch { }
            Log?.Invoke($"Nie można odtworzyć „{Path.GetFileName(item.Path)}”: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Przycina ciszę: początek pomijamy od razu przy otwarciu (seek przed pierwszym odczytem, więc bez resztek w buforach),
    /// a koniec wyznacza <see cref="Deck.End"/> – po nim utwór kończy się, nie czekając na ciszę do końca pliku.
    /// Usuwa tyle ciszy, ile ustawiono (<paramref name="removeStart"/> / <paramref name="removeEnd"/> w sekundach; 0 = nic,
    /// <see cref="RemoveAll"/> = całą), nigdy więcej, niż jest ciszy – dźwięku nie ruszamy, zawsze zostaje ok. 0,05 s.
    /// </summary>
    private void ApplySilenceTrim(Deck deck, int scanWaitMs, double removeStart, double removeEnd, bool trimEnd)
    {
        var info = SilenceScanner.Get(deck.Item.Path, SilenceThr, scanWaitMs);
        if (info == null) return;

        // ile ciszy ma zostać na danej krawędzi, gdy jest jej `silence`, a usuwamy `remove`
        TimeSpan KeepFor(double remove, TimeSpan silence)
        {
            double min = JingleKeepSeconds;
            double keepSec = remove < 0 ? min : Math.Max(min, silence.TotalSeconds - remove);
            return TimeSpan.FromSeconds(keepSec);
        }

        var margin = TimeSpan.FromSeconds(0.1);   // zapas na niedokładność seeka (MP3) – nadmiar i tak odrzucamy dokładnie

        if (trimEnd && info.SoundEnd > TimeSpan.Zero && (deck.Total <= TimeSpan.Zero || info.SoundEnd <= deck.Total))
            deck.SoundEnd = info.SoundEnd;

        // początek: usuwamy `removeStart` ciszy – startujemy tyle przed pierwszym dźwiękiem, ile ciszy zostaje
        var keep = KeepFor(removeStart, info.LeadEnd);
        var target = info.LeadEnd - keep;
        if (removeStart != 0 && target > TimeSpan.FromSeconds(0.05))
        {
            try
            {
                var seekTo = target - margin;
                if (seekTo < TimeSpan.Zero) seekTo = TimeSpan.Zero;
                deck.Reader.CurrentTime = seekTo;
                var actual = deck.Reader.CurrentTime;

                if (actual > info.LeadEnd - TimeSpan.FromSeconds(0.01))
                {
                    // seek wylądował w samym dźwięku (albo za nim) – wracamy na początek pliku, nic nie ucinając
                    deck.Reader.CurrentTime = TimeSpan.Zero;
                }
                else
                {
                    // dochodzimy dokładnie do celu: odrzucamy zdekodowany nadmiar (zwykle ok. 0,1 s ciszy)
                    var excess = target - actual;
                    if (excess > TimeSpan.Zero && excess < TimeSpan.FromSeconds(1))
                        actual += DiscardAudio(deck.Source, excess);

                    deck.Start = actual;
                    deck.LeadSilence = info.LeadEnd - actual;
                }
            }
            catch { }
        }

        // koniec: ostatni dźwięk + cisza, która zostaje po usunięciu `removeEnd`
        if (trimEnd && removeEnd != 0 && deck.Total > TimeSpan.Zero && info.SoundEnd > TimeSpan.Zero)
        {
            var end = info.SoundEnd + KeepFor(removeEnd, deck.Total - info.SoundEnd);
            if (end < deck.Total - TimeSpan.FromSeconds(0.1) && end > deck.Start) deck.End = end;
        }

        double cutStart = deck.Start.TotalSeconds;
        double cutEnd = (deck.Total - deck.End).TotalSeconds;
        if (cutStart >= 0.5 || cutEnd >= 0.5)
        {
            string thr = SilenceThr == SilenceScanner.AutoThreshold
                ? $" (próg auto: {info.LeadThresholdDb:0} dB na początku, {info.TailThresholdDb:0} dB na końcu)"
                : "";
            Log?.Invoke($"Cisza: pominięto {cutStart:0.0} s na początku i {Math.Max(0, cutEnd):0.0} s na końcu{thr}.");
        }
    }

    /// <summary>Czyta i wyrzuca podany odcinek audio (stereo, częstotliwość sesji). Zwraca, ile faktycznie pominięto.</summary>
    private TimeSpan DiscardAudio(ISampleProvider source, TimeSpan length)
    {
        long frames = (long)(length.TotalSeconds * _rate);
        long done = 0;
        var tmp = new float[4096 * 2];
        while (done < frames)
        {
            int want = (int)Math.Min(tmp.Length, (frames - done) * 2);
            int n = source.Read(tmp, 0, want);
            if (n <= 0) break;
            done += n / 2;
        }
        return TimeSpan.FromSeconds((double)done / _rate);
    }

    /// <summary>
    /// Skraca końcówkę utworu, po którym gra dżingiel: wycina ciszę na końcu pliku (zostaje tylko <see cref="JingleKeepSeconds"/>),
    /// także gdy przycinanie ciszy jest wyłączone albo zostawia jej więcej. Zwraca false, gdy skan ciszy jeszcze się nie skończył.
    /// </summary>
    private bool TrimTailBeforeJingle(Deck deck)
    {
        if (!SilenceScanner.IsReady(deck.Item.Path, SilenceThr))
        {
            SilenceScanner.Warm(deck.Item.Path, SilenceThr);
            return false;
        }

        var info = SilenceScanner.Get(deck.Item.Path, SilenceThr, 0);
        if (info == null || deck.Total <= TimeSpan.Zero || info.SoundEnd <= TimeSpan.Zero) return true;

        deck.SoundEnd = info.SoundEnd;
        var end = info.SoundEnd + TimeSpan.FromSeconds(JingleKeepSeconds);
        if (end < deck.End && end < deck.Total - TimeSpan.FromSeconds(0.3)
            && end > deck.Reader.CurrentTime + TimeSpan.FromSeconds(0.5))
        {
            deck.End = end;
            Log?.Invoke($"Cisza: przycięto {(deck.Total - end).TotalSeconds:0.0} s na końcu utworu przed dżinglem.");
        }
        return true;
    }

    /// <summary>Pobiera następny element ze schedulera i zaczyna mierzyć jego głośność.</summary>
    private void Prefetch(CancellationToken ct)
    {
        _prefetchEpoch = EpochProvider?.Invoke() ?? 0;
        var upcoming = FetchNext(ct);
        _upcoming = upcoming;
        _upcomingAnalysis = upcoming != null ? StartAnalysis(upcoming) : null;
    }

    /// <summary>Provider kilku najbliższych utworów (bez zmiany stanu schedulera) – do rozgrzewania pomiarów w tle.</summary>
    public Func<int, IReadOnlyList<string>>? UpcomingProvider { get; set; }

    /// <summary>
    /// W tle mierzy głośność (LUFS) i skanuje ciszę kilku najbliższych utworów, żeby były gotowe, zanim przyjdzie ich kolej.
    /// Dotąd pomiar zaczynał się dopiero po pobraniu utworu – po krótkim dżinglu nie zdążał się skończyć i przed utworem była cisza.
    /// </summary>
    private void WarmUpcoming()
    {
        IReadOnlyList<string>? paths;
        try { paths = UpcomingProvider?.Invoke(3); }
        catch { return; }
        if (paths == null || paths.Count == 0) return;

        if (_warmed.Count > 4000) _warmed.Clear();

        var loud = new List<string>();
        var silence = new List<string>();
        for (int i = 0; i < paths.Count; i++)
        {
            var p = paths[i];
            if (_s.NormalizeEnabled && _warmed.Add("L|" + p)) loud.Add(p);
            // skan ciszy pierwszego z nich (to on zagra po ewentualnym dżinglu); kolejne tylko przy włączonym przycinaniu
            if ((i == 0 ? (_s.TrimSilence || _s.TrimJingleSilence) : _s.TrimSilence) && _warmed.Add("S|" + SilenceThr + "|" + p)) silence.Add(p);
        }

        int thr = SilenceThr;
        foreach (var p in silence) SilenceScanner.Warm(p, thr);
        if (loud.Count > 0)
            Task.Run(() =>
            {
                foreach (var p in loud)
                {
                    try { LoudnessAnalyzer.GetLoudness(p); } catch { }
                }
            });
    }

    private bool PrefetchStale()
    {
        int epoch = EpochProvider?.Invoke() ?? 0;
        return _upcoming != null ? _upcoming.Epoch != epoch : _prefetchEpoch != epoch;
    }

    /// <summary>
    /// Gra utwór do końca. Jeśli włączony jest miks, pod koniec utworu uruchamia następny i płynnie
    /// przenika oba (equal-power); wtedy zwraca następny utwór (już grający), inaczej null.
    /// Na przejściach bez miksu stosuje fade in (początek utworu) i fade out (koniec utworu) według ustawień.
    /// </summary>
    private Deck? PlayDeck(Deck cur, bool fadeIn, CancellationToken ct)
    {
        _skip = false;
        _seekTo = -1f;   // przewinięcie zażądane między utworami dotyczyło poprzedniego – nie przenosimy go

        _currentIsJingle = cur.Item.IsJingle;

        // pobierz z wyprzedzeniem następny element i zacznij mierzyć jego głośność
        if (_upcoming == null) Prefetch(ct);

        // oraz kilka kolejnych utworów (w tle) – po krótkim dżinglu następny utwór musi mieć już zmierzoną głośność i ciszę
        WarmUpcoming();

        var a = new float[ChunkBytes / 2];   // bieżący utwór
        var b = new float[ChunkBytes / 2];   // następny utwór (tylko w trakcie miksu)
        var pcm = new byte[ChunkBytes];
        int frames = a.Length / 2;

        Deck? next = null;
        long fadeFrames = 0, fadeDone = 0;
        bool overlayMix = false;   // miks w stylu „nakładanie”: oba utwory z pełną głośnością

        // --- fade in / fade out (tylko poza miksem; dżingle – tylko gdy włączono w ustawieniach) ---
        bool fadeThis = !cur.Item.IsJingle || _s.FadeJingles;
        double totalSec = cur.Total.TotalSeconds;
        double playSec = Math.Max(0.1, (cur.End - cur.Start).TotalSeconds);   // grany fragment (po przycięciu ciszy)
        double halfTotal = totalSec > 0 ? playSec / 2 : double.MaxValue;     // fade in + fade out nie nachodzą na siebie
        bool jingleTailDone = cur.Item.IsJingle;   // koniec dżingla jest przycinany już przy otwarciu
        long fadeInFrames = fadeIn && fadeThis
            ? (long)(Math.Min(Math.Max(0, _s.FadeInSeconds), halfTotal) * _rate) : 0;
        double fadeOutSec = fadeThis && totalSec > 0
            ? Math.Min(Math.Max(0, _s.FadeOutSeconds), halfTotal) : 0;
        bool skipFadeEnabled = fadeThis && _s.FadeOnSkip && _s.FadeOutSeconds > 0;
        long playedFrames = -(long)(cur.LeadSilence.TotalSeconds * _rate);   // zostawiona cisza na początku nie zjada fade in
        bool fadingOut = false;
        bool skipFading = false;
        long skipTotal = 0, skipDone = 0;
        float skipStartGain = 1f, lastGain = 1f;

        // przewijanie: krótkie wyciszenie przed cięciem i narastanie po nim (bez trzasku)
        int seekRamp = Math.Max(1, (int)(0.03 * _rate));
        long seekInPos = -1;   // >= 0: trwa narastanie po przewinięciu

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_skip)
                {
                    // ręczne pominięcie: od razu albo (opcja) z wyciszeniem bieżącego utworu
                    if (!skipFadeEnabled || skipFading || fadingOut || next != null) break;

                    skipFading = true;
                    skipDone = 0;
                    skipTotal = Math.Max(1, (long)(_s.FadeOutSeconds * _rate));
                    skipStartGain = lastGain;
                    fadeInFrames = 0;   // wyciszanie startuje od aktualnego poziomu
                    _skip = false;
                }

                // utwór, po którym ma zagrać dżingiel: obetnij ciszę na końcu pliku (gdy skan gotowy)
                if (!jingleTailDone && next == null && _s.TrimJingleSilence && _upcoming is { IsJingle: true })
                    jingleTailDone = TrimTailBeforeJingle(cur);

                int na = cur.Source.Read(a, 0, a.Length);
                if (na <= 0) break;   // koniec utworu

                int readFrames = na / 2;
                double remStart = fadeOutSec > 0
                    ? (cur.FadeEnd - cur.Reader.CurrentTime).TotalSeconds + (double)readFrames / _rate
                    : double.MaxValue;   // ile sekund do ostatniego dźwięku zostało na początku tego kawałka

                if (next == null)
                {
                    // kolejka/playlista zmieniła się po pobraniu następnego utworu – pobierz go na nowo już teraz,
                    // żeby zdążył się zmierzyć i dało się go zmiksować
                    if (PrefetchStale()) Prefetch(ct);

                    // koniec utworu bez miksu z następnym (miks wyłączony, dżingiel, brak następnego…) → fade out
                    if (!fadingOut && fadeOutSec > 0 && remStart <= fadeOutSec && !MixPlanned(cur))
                    {
                        fadingOut = true;
                        Log?.Invoke($"Fade out: {fadeOutSec:0.0} s");
                    }

                    if (!fadingOut && !skipFading)
                    {
                        next = TryBeginMix(cur, out double fadeSec, out overlayMix);
                        if (next != null)
                        {
                            fadeFrames = Math.Max(1, (long)(fadeSec * _rate));
                            fadeDone = 0;
                        }
                    }
                }

                // fade in / fade out / wyciszenie przy pominięciu – na sygnale bieżącego utworu, przed ewentualnym miksem
                if ((fadeInFrames > 0 && playedFrames < fadeInFrames) || fadingOut || skipFading || seekInPos >= 0)
                {
                    for (int i = 0; i < readFrames; i++)
                    {
                        double g = 1.0;
                        long pos = playedFrames + i;
                        if (fadeInFrames > 0 && pos < fadeInFrames)
                            g *= Math.Sin(Math.Max(0, (double)pos) / fadeInFrames * Math.PI / 2);
                        if (fadingOut)
                        {
                            double rem = remStart - (double)i / _rate;
                            double p = Math.Clamp(1.0 - rem / fadeOutSec, 0.0, 1.0);
                            g *= Math.Cos(p * Math.PI / 2);
                        }
                        if (skipFading)
                        {
                            double p = Math.Min(1.0, (double)(skipDone + i) / skipTotal);
                            g *= skipStartGain * Math.Cos(p * Math.PI / 2);
                        }

                        if (seekInPos >= 0 && seekInPos + i < seekRamp)
                            g *= Math.Sin((double)(seekInPos + i) / seekRamp * Math.PI / 2);

                        float gf = (float)g;
                        a[2 * i] *= gf;
                        a[2 * i + 1] *= gf;
                        lastGain = gf;
                    }
                    skipDone += readFrames;
                }
                else
                {
                    lastGain = 1f;
                }
                playedFrames += readFrames;
                if (seekInPos >= 0)
                {
                    seekInPos += readFrames;
                    if (seekInPos >= seekRamp) seekInPos = -1;
                }

                // utwór ucięty w miejscu skanu ciszy: krótkie wyciszenie tuż przed cięciem (bez trzasku, także przy „zostaw 0 s”)
                if (next == null && cur.End < cur.Total)
                {
                    double remEnd = (cur.End - cur.Reader.CurrentTime).TotalSeconds + (double)readFrames / _rate;
                    if (remEnd < TailRampSeconds + (double)readFrames / _rate)
                    {
                        for (int i = 0; i < readFrames; i++)
                        {
                            double rem = remEnd - (double)i / _rate;
                            if (rem >= TailRampSeconds) continue;
                            float gt = (float)Math.Clamp(rem / TailRampSeconds, 0.0, 1.0);
                            a[2 * i] *= gt;
                            a[2 * i + 1] *= gt;
                        }
                    }
                }

                // żądanie przewinięcia: tylko poza miksem i wyciszaniem po pominięciu, w utworze o znanej długości
                float seekReq = _seekTo;
                bool doSeek = false;
                if (seekReq >= 0f)
                {
                    _seekTo = -1f;
                    doSeek = next == null && !skipFading && totalSec > 0 && readFrames > 0;
                }
                if (doSeek)
                {
                    // wycisz końcówkę tego kawałka tuż przed cięciem
                    int n = Math.Min(seekRamp, readFrames);
                    for (int j = 0; j < n; j++)
                    {
                        float gf = (float)Math.Cos((double)j / n * Math.PI / 2);
                        int idx = readFrames - n + j;
                        a[2 * idx] *= gf;
                        a[2 * idx + 1] *= gf;
                    }
                }

                int samples = na;
                if (next != null)
                {
                    int nb = next.Source.Read(b, 0, b.Length);
                    if (nb < 0) nb = 0;
                    if (nb < b.Length) Array.Clear(b, nb, b.Length - nb);
                    if (na < a.Length) Array.Clear(a, na, a.Length - na);

                    for (int i = 0; i < frames; i++)
                    {
                        double t = Math.Min(1.0, (double)(fadeDone + i) / fadeFrames);
                        float gOut = overlayMix ? 1f : (float)Math.Cos(t * Math.PI / 2);
                        float gIn = overlayMix ? 1f : (float)Math.Sin(t * Math.PI / 2);
                        a[2 * i] = a[2 * i] * gOut + b[2 * i] * gIn;
                        a[2 * i + 1] = a[2 * i + 1] * gOut + b[2 * i + 1] * gIn;
                    }

                    fadeDone += frames;
                    samples = a.Length;
                }

                Eq.Process(a, samples);
                Stereo.Process(a, samples);
                ApplyVolume(a, samples);
                // przy miksie, aktywnym korektorze (podbicia pasm) albo poszerzaniu stereo miękko ograniczamy szczyty zamiast ich ucinać
                ToPcm16(a, samples, pcm, softLimit: (next != null || Eq.IsActive || Stereo.IsActive) && _s.LimiterEnabled);
                Feed(pcm, samples * 2, ct);

                if (_progressWatch.ElapsedMilliseconds >= 250)
                {
                    _progressWatch.Restart();
                    var shown = next ?? cur;
                    double ahead = Math.Max(0, _sent - _clock.Elapsed.TotalSeconds);
                    var pos = shown.Reader.CurrentTime - TimeSpan.FromSeconds(ahead);
                    if (pos < TimeSpan.Zero) pos = TimeSpan.Zero;
                    Progress?.Invoke(pos, shown.Total);
                }

                if (doSeek)
                {
                    try
                    {
                        double target = Math.Min(seekReq * totalSec, Math.Max(0.0, totalSec - 0.3));
                        cur.Reader.CurrentTime = TimeSpan.FromSeconds(target);
                        playedFrames = (long)(target * _rate);   // pozycja na osi utworu (fade in od początku zadziała ponownie)
                        fadingOut = false;                       // po cofnięciu fade out i miks mogą wystartować od nowa
                        seekInPos = 0;
                        Log?.Invoke("Przewinięto do " + TimeSpan.FromSeconds(target).ToString(@"m\:ss"));
                    }
                    catch (Exception ex)
                    {
                        Log?.Invoke("Nie można przewinąć tego pliku: " + ex.Message);
                    }
                }

                if (next != null && fadeDone >= fadeFrames) break;   // miks zakończony
                if (cur.End < cur.Total && cur.Reader.CurrentTime >= cur.End) break;   // dalej do końca pliku jest tylko cisza
                if (skipFading && skipDone >= skipTotal) break;      // wyciszenie po pominięciu zakończone
            }

            if (ct.IsCancellationRequested) return null;

            var result = next;   // grający już następny utwór przejmuje antenę
            next = null;
            return result;
        }
        finally
        {
            cur.Dispose();
            next?.Dispose();
        }
    }

    /// <summary>
    /// Czy koniec bieżącego utworu zostanie zmiksowany z następnym (wtedy zamiast fade out działa przenikanie).
    /// Te same warunki co w <see cref="TryBeginMix"/>, bez sprawdzania czasu i stanu pomiaru głośności.
    /// </summary>
    private bool MixPlanned(Deck cur)
    {
        if (_s.CrossfadeSeconds <= 0 || cur.Total <= TimeSpan.Zero) return false;

        var item = _upcoming;
        if (item == null || item.Epoch != (EpochProvider?.Invoke() ?? 0)) return false;
        if (!_s.CrossfadeJingles && (item.IsJingle || cur.Item.IsJingle)) return false;
        return true;
    }

    /// <summary>
    /// Sprawdza, czy właśnie trzeba zacząć miks z następnym utworem. Jeśli tak – otwiera go, ogłasza
    /// (Now playing) i zwraca razem z długością przenikania. Wywoływane przy każdym kawałku audio.
    /// </summary>
    private Deck? TryBeginMix(Deck cur, out double fadeSec, out bool overlay)
    {
        fadeSec = 0;
        overlay = false;

        double max = _s.CrossfadeSeconds;
        if (max <= 0 || cur.Total <= TimeSpan.Zero) return null;

        // miks liczymy od ostatniego dźwięku (nie od końca pliku ani od zostawionej ciszy), żeby przenikały się dźwięki, a nie cisza
        double fade = Math.Min(max, (cur.FadeEnd - cur.Start).TotalSeconds / 2);
        double remaining = (cur.FadeEnd - cur.Reader.CurrentTime).TotalSeconds;
        if (remaining > fade || remaining < Math.Min(0.5, fade / 2)) return null;

        var item = _upcoming;
        if (item == null || item.Epoch != (EpochProvider?.Invoke() ?? 0)) return null;
        if (!_s.CrossfadeJingles && (item.IsJingle || cur.Item.IsJingle)) return null;

        var analysis = _upcomingAnalysis;
        if (analysis != null && !analysis.IsCompleted) return null;   // jeszcze mierzy – spróbujemy w następnym kawałku

        // skan ciszy też musi być gotowy – nie blokujemy nadawania, tylko próbujemy w następnym kawałku
        if (_s.TrimSilence || (_s.TrimJingleSilence && (item.IsJingle || cur.Item.IsJingle)))
        {
            if (!SilenceScanner.IsReady(item.Path, SilenceThr))
            {
                SilenceScanner.Warm(item.Path, SilenceThr);
                return null;
            }
        }

        _upcoming = null;
        _upcomingAnalysis = null;

        // następny wchodzi niemal od razu od pierwszego dźwięku (zostawiona cisza przy miksie tylko by go opóźniała)
        var next = OpenDeck(item, ComputeGain(item, analysis), scanWaitMs: 0, removeStartOverride: RemoveAll,
            afterJingle: cur.Item.IsJingle && !item.IsJingle);
        if (next == null) return null;

        // styl „nakładanie”: bez wyciszania poprzedniego i bez narastania następnego (oba z pełną głośnością)
        overlay = _s.CrossfadeStyle == 1 || (_s.CrossfadeStyle == 2 && (item.IsJingle || cur.Item.IsJingle));

        // miks kończy się razem z bieżącym utworem (+ kawałek, który już został odczytany)
        fadeSec = remaining + ChunkBytes / BytesPerSecond;
        // przy płynnym przenikaniu nie dłużej niż połowa następnego utworu; przy nakładaniu poprzedni gra do własnego końca
        // (ucięcie go wcześniej byłoby słychać), więc długości następnego nie ograniczamy
        if (!overlay && next.Total > TimeSpan.Zero)
            fadeSec = Math.Min(fadeSec, Math.Max(0.1, (next.End - next.Start).TotalSeconds) / 2);

        Log?.Invoke((overlay ? "Nakładanie utworów: " : "Miks utworów: ") + $"{fadeSec:0.0} s");
        Announce(item);
        Played?.Invoke(item);
        return next;
    }

    /// <summary>Nakłada głośność wyjścia; zmianę wzmocnienia rozkłada liniowo na cały kawałek (bez trzasków).</summary>
    private void ApplyVolume(float[] buf, int count)
    {
        float target = _volumeGain;
        float start = _volumeApplied;
        if (start == 1f && target == 1f) return;

        int frames = count / 2;
        if (frames <= 0) return;

        float step = (target - start) / frames;
        float g = start;
        for (int i = 0; i < frames; i++)
        {
            g += step;
            buf[2 * i] *= g;
            buf[2 * i + 1] *= g;
        }
        _volumeApplied = target;
    }

    /// <summary>Float (-1..1) → PCM 16-bit LE. Przy miksie opcjonalnie miękkie ograniczenie szczytów.</summary>
    private static void ToPcm16(float[] src, int count, byte[] dst, bool softLimit)
    {
        const float Knee = 0.94f;
        for (int i = 0; i < count; i++)
        {
            float s = src[i];
            if (softLimit)
            {
                float abs = MathF.Abs(s);
                if (abs > Knee)
                    s = MathF.CopySign(Knee + (1f - Knee) * MathF.Tanh((abs - Knee) / (1f - Knee)), s);
            }

            s = Math.Clamp(s, -1f, 1f);
            short v = (short)(s * 32767f);
            dst[2 * i] = (byte)(v & 0xFF);
            dst[2 * i + 1] = (byte)((v >> 8) & 0xFF);
        }
    }

    /// <summary>Rozdaje porcję PCM wszystkim serwerom (każdy koduje ją po swojemu), pilnując tempa czasu rzeczywistego.</summary>
    private void Feed(byte[] buf, int count, CancellationToken ct, bool toMonitor = true)
    {
        foreach (var o in _outputs) o.Enqueue(buf, count);
        _sent += count / BytesPerSecond;

        if (!toMonitor)
        {
            // cisza przy zatrzymanym odtwarzaniu – nie ma po co otwierać urządzenia audio
        }
        else if (_localMonitor)
        {
            EnsureMonitor();
            _monitorBuffer?.AddSamples(buf, 0, count);
        }
        else if (_out != null)
        {
            CloseMonitor();
        }

        double ahead = _sent - _clock.Elapsed.TotalSeconds;
        if (ahead < -2)
        {
            // zatkało się (sieć/dysk) – nie nadrabiamy serią, tylko zaczynamy odliczanie od nowa
            _clock.Restart();
            _sent = 0;
            return;
        }

        while (ahead > LeadSeconds && !ct.IsCancellationRequested)
        {
            Thread.Sleep(TimeSpan.FromSeconds(Math.Min(ahead - LeadSeconds, 0.25)));
            ahead = _sent - _clock.Elapsed.TotalSeconds;
        }
    }

    private void EnsureMonitor()
    {
        if (_out != null) return;
        try
        {
            _monitorBuffer = new BufferedWaveProvider(PcmFormat)
            {
                BufferDuration = TimeSpan.FromSeconds(4),
                DiscardOnBufferOverflow = true
            };
            _out = new WaveOutEvent { DesiredLatency = 200 };
            _out.Init(_monitorBuffer);
            _out.Play();
        }
        catch (Exception ex)
        {
            Log?.Invoke("Odsłuch lokalny niedostępny: " + ex.Message);
            _localMonitor = false;
            CloseMonitor();
        }
    }

    private void CloseMonitor()
    {
        try { _out?.Stop(); } catch { }
        try { _out?.Dispose(); } catch { }
        _out = null;
        _monitorBuffer = null;
    }
}
