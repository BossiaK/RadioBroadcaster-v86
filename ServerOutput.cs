using System;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NAudio.Lame;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace RadioBroadcaster;

/// <summary>
/// Jedno wyjście nadawcze = jeden serwer Icecast. Dostaje od silnika ten sam strumień PCM co pozostałe wyjścia,
/// ale ma własne połączenie, własny enkoder MP3, AAC albo FLAC (własny kodek i bitrate) i własne automatyczne łączenie ponowne –
/// awaria albo wolne łącze jednego serwera nie zatrzymuje nadawania na pozostałe.
/// </summary>
internal sealed class ServerOutput
{
    /// <summary>Ile fragmentów audio (po ok. 100 ms) może czekać w kolejce na wolny serwer (~15 s).</summary>
    private const int QueueChunks = 150;

    private readonly ServerConfig _cfg;
    private readonly int _engineRate;    // częstotliwość strumienia z silnika
    private readonly int _sampleRate;     // częstotliwość nadawania na ten serwer (44100 / 48000)
    private readonly WaveFormat _pcmFormat;
    private readonly bool _showLabel;
    private readonly bool _aac;
    private readonly bool _flac;
    private readonly int _bits;          // 16 albo 24 (24 tylko FLAC)
    private readonly Action<string> _log;
    private readonly Action<ServerOutput, string> _statusChanged;
    private readonly Action<ServerOutput> _listenersChanged;
    private readonly Channel<byte[]> _channel;

    private volatile bool _connected;
    private volatile IcecastConnection? _conn;
    private volatile FlacChainStream? _flacChain;   // FLAC: metadane lecą w strumieniu (Ogg), nie przez /admin/metadata
    private volatile string _nowPlaying = "";
    private volatile bool _metaWarned;
    private volatile int _listeners = -1;   // -1 = nieznana
    private long _dropped;
    private long _lastDropWarnTicks;
    private Task _task = Task.CompletedTask;
    private CancellationTokenSource? _cts;

    public ServerOutput(ServerConfig cfg, int engineRate, bool showLabel, Action<string> log, Action<ServerOutput, string> statusChanged,
        Action<ServerOutput> listenersChanged)
    {
        _cfg = cfg;
        _engineRate = engineRate;
        _sampleRate = cfg.StreamRate;
        _bits = cfg.StreamBits;
        _pcmFormat = new WaveFormat(_sampleRate, 16, 2);
        _aac = string.Equals(cfg.Codec, "AAC", StringComparison.OrdinalIgnoreCase);
        _flac = string.Equals(cfg.Codec, "FLAC", StringComparison.OrdinalIgnoreCase);
        _showLabel = showLabel;
        _log = log;
        _statusChanged = statusChanged;
        _listenersChanged = listenersChanged;
        _channel = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(QueueChunks)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true
            },
            _ => Interlocked.Increment(ref _dropped));
    }

    public string Id => _cfg.Id;
    public string Name => _cfg.DisplayName;

    /// <summary>Aktualna liczba słuchaczy tego serwera (null = nieznana albo brak połączenia).</summary>
    public int? Listeners => _listeners >= 0 ? _listeners : null;
    public bool IsConnected => _connected;
    public Task Completion => _task;

    /// <summary>Ostatni status: "Łączenie...", "Na antenie", "Ponowne łączenie za 5 s..." albo "Rozłączony".</summary>
    public string Status { get; private set; } = "Łączenie...";

    /// <summary>
    /// Uruchamia wyjście. Ma własny token (powiązany z tokenem silnika), więc można je zatrzymać osobno (<see cref="StopAsync"/>)
    /// – bez przerywania odtwarzania i pozostałych serwerów.
    /// </summary>
    public void Start(CancellationToken engineCt)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(engineCt);
        var ct = _cts.Token;
        _task = Task.Run(() => RunAsync(ct));
    }

    /// <summary>Rozłącza ten serwer i czeka, aż jego wyjście się zakończy (mountpoint zostaje zwolniony).</summary>
    public async Task StopAsync()
    {
        try { _cts?.Cancel(); } catch { }
        try { await _task; } catch { }
    }

    /// <summary>Wywoływane z wątku silnika dla każdego fragmentu audio; nic nie robi, gdy serwer nie jest połączony.</summary>
    public void Enqueue(byte[] buf, int count)
    {
        if (!_connected) return;
        var copy = new byte[count];
        Buffer.BlockCopy(buf, 0, copy, 0, count);
        _channel.Writer.TryWrite(copy);
    }

    /// <summary>Zapamiętuje tytuł i (jeśli połączony) wysyła go do serwera jako "Now playing".</summary>
    public void SetNowPlaying(string title)
    {
        _nowPlaying = title;
        PushMetadata();
    }

    /// <summary>„Wykonawca - Tytuł” → (wykonawca, tytuł); bez separatora cały tekst jest tytułem.</summary>
    private static (string? Artist, string? Title) SplitTitle(string? full)
    {
        if (string.IsNullOrWhiteSpace(full)) return (null, null);
        int i = full.IndexOf(" - ", StringComparison.Ordinal);
        return i > 0 && i + 3 < full.Length ? (full[..i].Trim(), full[(i + 3)..].Trim()) : (null, full.Trim());
    }

    // ------------------------------------------------------------------

    private async Task RunAsync(CancellationToken ct)
    {
        string? ffmpeg = null;
        if (_aac || _flac)
        {
            ffmpeg = FfmpegEncoderStream.FindFfmpeg();
            if (ffmpeg == null)
            {
                // brak programu to nie awaria przejściowa – nie ma sensu łączyć się co 5 s
                Log(_flac
                    ? "Kodek FLAC wymaga programu ffmpeg.exe – umieść go w folderze programu (obok RadioBroadcaster.exe) " +
                      "albo w PATH i uruchom nadawanie ponownie. Ten serwer nie nadaje."
                    : "Kodek AAC wymaga programu ffmpeg.exe – umieść go w folderze programu (obok RadioBroadcaster.exe) " +
                      "albo w PATH i uruchom nadawanie ponownie. Ten serwer nie nadaje.");
                SetStatus("Brak ffmpeg.exe");
                return;
            }
        }

        while (!ct.IsCancellationRequested)
        {
            IcecastConnection? conn = null;
            try
            {
                SetStatus("Łączenie...");
                conn = await IcecastConnection.ConnectAsync(_cfg, _sampleRate, ct);
                Log($"Połączono z {_cfg.Host}:{_cfg.Port}{_cfg.MountPath} ({_cfg.Codec}, {_cfg.EncodingText})");

                IcecastConnection live = conn;
                using var reg = ct.Register(() => live.Dispose());

                // wszystko, co zebrało się w kolejce przed połączeniem, jest już nieaktualne
                while (_channel.Reader.TryRead(out _)) { }
                Interlocked.Exchange(ref _dropped, 0);

                Stream? encoder = null;
                try
                {
                    if (ffmpeg != null && _flac)
                    {
                        var (art, ttl) = SplitTitle(_nowPlaying);
                        var outStream = conn.Stream;
                        string ff = ffmpeg;
                        var chain = new FlacChainStream(
                            (a, t) => FfmpegEncoderStream.CreateFlac(ff, _sampleRate, _bits, outStream, Log, a, t), art, ttl);
                        _flacChain = chain;
                        encoder = chain;
                    }
                    else
                    encoder = ffmpeg == null ? CreateMp3Encoder(conn.Stream)
                        : FfmpegEncoderStream.CreateAac(ffmpeg, _sampleRate, _cfg.BitrateKbps, _cfg.IsVbr ? _cfg.VbrLevel : null, conn.Stream, Log);
                    _conn = conn;
                    _connected = true;
                    SetStatus("Na antenie");
                    PushMetadata();

                    var resampler = _engineRate != _sampleRate || _bits != 16 ? new StreamResampler(_engineRate, _sampleRate, _bits) : null;

                    // liczba słuchaczy: odpytywanie serwera co kilka sekund, dopóki trwa połączenie
                    using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var pollToken = pollCts.Token;
                    _ = Task.Run(() => PollListenersAsync(live, pollToken));
                    try { await PumpAsync(encoder, resampler, ct); }
                    finally { pollCts.Cancel(); }
                }
                finally
                {
                    _connected = false;
                    _conn = null;
                    _flacChain = null;
                    try { encoder?.Dispose(); } catch { }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                    Log("Błąd: " + ex.Message);
            }
            finally
            {
                _connected = false;
                _conn = null;
                SetListeners(null);
                conn?.Dispose();
            }

            if (ct.IsCancellationRequested) break;

            SetStatus("Ponowne łączenie za 5 s...");
            try { await Task.Delay(5000, ct); }
            catch (OperationCanceledException) { break; }
        }

        _connected = false;
        SetStatus("Rozłączony");
    }

    /// <summary>Enkoder MP3 (LAME): CBR o zadanym bitrate albo VBR o jakości V0–V9. Gdy VBR się nie uda, wraca do CBR.</summary>
    private Stream CreateMp3Encoder(Stream output)
    {
        if (_cfg.IsVbr)
        {
            try
            {
                // presety VBR biblioteki NAudio.Lame mają nazwy V0 … V9 (V0 = najwyższa jakość)
                var preset = Enum.Parse<LAMEPreset>($"V{_cfg.VbrLevel}");
                return new LameMP3FileWriter(output, _pcmFormat, preset);
            }
            catch (Exception ex)
            {
                Log($"Nie udało się uruchomić VBR ({ex.Message}) – kodowanie CBR {_cfg.BitrateKbps} kb/s.");
            }
        }
        return new LameMP3FileWriter(output, _pcmFormat, _cfg.BitrateKbps);
    }

    private async Task PollListenersAsync(IcecastConnection conn, CancellationToken ct)
    {
        try
        {
            await Task.Delay(1500, ct);   // serwer musi zdążyć zarejestrować źródło
            while (!ct.IsCancellationRequested)
            {
                SetListeners(await conn.GetListenersAsync());
                await Task.Delay(10_000, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void SetListeners(int? value)
    {
        int v = value ?? -1;
        if (_listeners == v) return;
        _listeners = v;
        _listenersChanged(this);
    }

    /// <summary>Koduje i wysyła kolejne fragmenty audio, dopóki połączenie nie padnie albo nadawanie nie zostanie zatrzymane.</summary>
    private async Task PumpAsync(Stream enc, StreamResampler? resampler, CancellationToken ct)
    {
        var reader = _channel.Reader;
        while (await reader.WaitToReadAsync(ct))
        {
            while (reader.TryRead(out var chunk))
            {
                if (resampler != null) resampler.Write(chunk, enc);
                else enc.Write(chunk, 0, chunk.Length);
            }

            ReportDrops();
        }
    }

    /// <summary>
    /// Strumieniowe przeliczanie PCM 16-bit stereo z częstotliwości silnika na częstotliwość serwera (44,1–192 kHz)
    /// i – dla FLAC 24-bit – na próbki 24-bitowe (osobne dla każdego serwera i połączenia).
    /// </summary>
    private sealed class StreamResampler
    {
        private readonly BufferedWaveProvider _buffer;
        private readonly IWaveProvider _output;
        private readonly byte[] _tmp;

        public StreamResampler(int inRate, int outRate, int bits)
        {
            _buffer = new BufferedWaveProvider(new WaveFormat(inRate, 16, 2))
            {
                ReadFully = false,                       // gdy brak danych, Read zwraca mniej (nie zera)
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromSeconds(5)
            };
            ISampleProvider sp = _buffer.ToSampleProvider();
            if (inRate != outRate) sp = new WdlResamplingSampleProvider(sp, outRate);
            _output = bits == 24 ? new SampleToWaveProvider24(sp) : new SampleToWaveProvider16(sp);
            _tmp = new byte[outRate / 10 * 2 * (bits / 8)];   // 100 ms
        }

        public void Write(byte[] pcm, Stream enc)
        {
            _buffer.AddSamples(pcm, 0, pcm.Length);

            for (int guard = 0; guard < 16; guard++)
            {
                int n = _output.Read(_tmp, 0, _tmp.Length);
                if (n <= 0) break;
                enc.Write(_tmp, 0, n);
            }
        }
    }

    private void ReportDrops()
    {
        long dropped = Interlocked.Read(ref _dropped);
        if (dropped == 0) return;

        long now = Environment.TickCount64;
        if (now - _lastDropWarnTicks < 10_000) return;

        _lastDropWarnTicks = now;
        Interlocked.Add(ref _dropped, -dropped);
        Log($"Serwer nie nadąża z odbiorem – pominięto {dropped * 0.1:0.#} s dźwięku (sprawdź łącze).");
    }

    private void PushMetadata()
    {
        var conn = _conn;
        var title = _nowPlaying;
        if (_flac)
        {
            // Ogg: Icecast ignoruje /admin/metadata – tytuł i wykonawca idą jako komentarze w strumieniu
            var (artist, song) = SplitTitle(title);
            _flacChain?.SetMetadata(artist, song);
            return;
        }
        if (conn == null || string.IsNullOrEmpty(title)) return;

        _ = Task.Run(async () =>
        {
            bool ok = await conn.UpdateMetadataAsync(title);
            if (!ok && !_metaWarned)
            {
                _metaWarned = true;
                Log("Uwaga: nie udało się zaktualizować metadanych (Now playing) na serwerze.");
            }
        });
    }

    private void SetStatus(string status)
    {
        Status = status;
        _statusChanged(this, status);
    }

    private void Log(string message) =>
        _log(_showLabel ? $"[{_cfg.DisplayName}] {message}" : message);
}
