using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace RadioBroadcaster;

/// <summary>
/// Enkoder oparty na zewnętrznym programie ffmpeg: AAC (AAC-LC w kontenerze ADTS, czyli to, co Icecast przyjmuje jako audio/aac)
/// albo FLAC (bezstratny, w kontenerze Ogg – Icecast przyjmuje to jako application/ogg).
/// Zachowuje się jak strumień do zapisu: dostaje PCM 16-bit stereo, a zakodowane dane sam wysyła do połączenia z serwerem.
/// Gdy połączenie albo ffmpeg przestanie działać, kolejny zapis rzuca IOException – wtedy wyjście serwera łączy się ponownie.
/// </summary>
internal sealed class FfmpegEncoderStream : Stream
{
    private readonly Process _proc;
    private readonly Stream _stdin;
    private readonly Action<string> _log;
    private readonly Task _pump;
    private volatile Exception? _error;
    private volatile bool _disposed;
    private int _stderrLines;
    private readonly string _codecName;

    /// <summary>Szuka ffmpeg.exe: w folderze programu (także w podfolderze „ffmpeg”), potem w PATH. Brak = null.</summary>
    public static string? FindFfmpeg()
    {
        var baseDir = AppContext.BaseDirectory;
        foreach (var p in new[]
                 {
                     Path.Combine(baseDir, "ffmpeg.exe"),
                     Path.Combine(baseDir, "ffmpeg", "ffmpeg.exe"),
                     Path.Combine(baseDir, "ffmpeg", "bin", "ffmpeg.exe")
                 })
            if (File.Exists(p)) return p;

        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(path))
        {
            foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), "ffmpeg.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }
        return null;
    }

    /// <summary>
    /// Jakość VBR (skala 0–9 jak w LAME: 0 = najwyższa) → parametr -q:a natywnego enkodera AAC ffmpeg.
    /// Enkoder natywny ma VBR eksperymentalny (zakres ok. 0,1–1,6; powyżej wynik przestaje rosnąć), więc skala jest ograniczona do tego zakresu.
    /// </summary>
    private static readonly double[] VbrQualityMap = { 1.6, 1.45, 1.3, 1.15, 1.0, 0.85, 0.7, 0.55, 0.4, 0.25 };

    /// <summary>AAC (CBR/VBR) – <paramref name="vbrLevel"/>: null = stały bitrate (<paramref name="bitrateKbps"/>); 0–9 = VBR o tej jakości.</summary>
    public static FfmpegEncoderStream CreateAac(string ffmpegPath, int sampleRate, int bitrateKbps, int? vbrLevel, Stream output, Action<string> log) =>
        new(ffmpegPath, "AAC", sampleRate, bitrateKbps, vbrLevel, output, log);

    /// <summary>FLAC (bezstratny, Ogg) – bez bitrate i jakości; rozmiar strumienia zależy od muzyki (zwykle ok. 500–1000 kb/s).</summary>
    public static FfmpegEncoderStream CreateFlac(string ffmpegPath, int sampleRate, int bits, Stream output, Action<string> log,
        string? artist = null, string? title = null) =>
        new(ffmpegPath, "FLAC", sampleRate, 0, null, output, log, bits == 24 ? 24 : 16, artist, title);

    private FfmpegEncoderStream(string ffmpegPath, string codecName, int sampleRate, int bitrateKbps, int? vbrLevel, Stream output, Action<string> log, int bits = 16,
        string? artist = null, string? title = null)
    {
        _log = log;
        _codecName = codecName;
        bool flac = codecName == "FLAC";

        var psi = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "warning",
            "-f", bits == 24 ? "s24le" : "s16le", "-ar", sampleRate.ToString(), "-ac", "2", "-i", "pipe:0",
            "-vn"
        };
        if (flac)
        {
            // Ogg FLAC; krótkie strony Ogg (200 ms) i natychmiastowe wysyłanie, żeby opóźnienie strumienia było małe
            // 24 bity: enkoder FLAC w ffmpeg przyjmuje je jako s32 z 24 znaczącymi bitami
            args.AddRange(bits == 24 ? new[] { "-sample_fmt", "s32", "-bits_per_raw_sample", "24" } : new[] { "-sample_fmt", "s16" });
            // tytuł i wykonawca trafiają do strumienia jako komentarze Vorbis (Icecast pokazuje je jako „Now playing” –
            // przy strumieniach Ogg nie działa aktualizacja przez /admin/metadata)
            if (!string.IsNullOrWhiteSpace(artist)) args.AddRange(new[] { "-metadata:s:a:0", "artist=" + artist.Trim() });
            if (!string.IsNullOrWhiteSpace(title)) args.AddRange(new[] { "-metadata:s:a:0", "title=" + title.Trim() });
            args.AddRange(new[] { "-c:a", "flac", "-compression_level", "5", "-f", "ogg", "-page_duration", "200000", "-flush_packets", "1", "pipe:1" });
        }
        else
        {
            string rateArg = vbrLevel is int v
                ? VbrQualityMap[Math.Clamp(v, 0, 9)].ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                : $"{bitrateKbps}k";
            args.AddRange(new[] { "-c:a", "aac", vbrLevel != null ? "-q:a" : "-b:a", rateArg, "-f", "adts", "-flush_packets", "1", "pipe:1" });
        }
        foreach (var a in args) psi.ArgumentList.Add(a);

        _proc = Process.Start(psi) ?? throw new IOException("Nie udało się uruchomić ffmpeg.");
        _stdin = _proc.StandardInput.BaseStream;

        _proc.ErrorDataReceived += (_, e) =>
        {
            // ffmpeg pisze ostrzeżenia na stderr; czytamy je, żeby nie zapchać potoku, i pokazujemy kilka pierwszych
            if (string.IsNullOrWhiteSpace(e.Data) || _stderrLines >= 5) return;
            _stderrLines++;
            _log("ffmpeg: " + e.Data.Trim());
        };
        _proc.BeginErrorReadLine();

        var src = _proc.StandardOutput.BaseStream;
        _pump = Task.Run(() => CopyOutputAsync(src, output));
    }

    private async Task CopyOutputAsync(Stream src, Stream output)
    {
        try
        {
            var buf = new byte[4096];
            int n;
            while ((n = await src.ReadAsync(buf, 0, buf.Length)) > 0)
            {
                await output.WriteAsync(buf, 0, n);
                await output.FlushAsync();
            }

            if (!_disposed)
            {
                string code = "";
                try { if (_proc.WaitForExit(1000)) code = $" (kod {_proc.ExitCode})"; } catch { }
                _error = new IOException("ffmpeg zakończył pracę" + code + ".");
            }
        }
        catch (Exception ex)
        {
            if (!_disposed) _error = ex;
        }
        finally
        {
            // przy błędzie sieci zatrzymujemy ffmpeg, żeby zapis do niego nie zawisł na pełnym potoku
            if (_error != null) Kill();
        }
    }

    private void Kill()
    {
        try { if (!_proc.HasExited) _proc.Kill(); } catch { }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        var err = _error;
        if (err != null) throw new IOException("Błąd kodera " + _codecName + ": " + err.Message, err);

        try
        {
            _stdin.Write(buffer, offset, count);
        }
        catch (Exception ex)
        {
            var e2 = _error ?? ex;
            throw new IOException("Błąd kodera " + _codecName + ": " + e2.Message, e2);
        }
    }

    public override void Flush()
    {
        try { _stdin.Flush(); } catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            try { _stdin.Close(); } catch { }
            try
            {
                if (!_proc.WaitForExit(1500)) Kill();
            }
            catch { }
            try { _pump.Wait(1500); } catch { }
            try { _proc.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}


/// <summary>
/// Strumień FLAC z metadanymi „w strumieniu”: przy zmianie tytułu / wykonawcy kończy bieżący proces ffmpeg i uruchamia nowy
/// z nowymi komentarzami Vorbis. Na tym samym połączeniu powstaje wtedy kolejny logiczny strumień Ogg (tzw. chaining) –
/// Icecast i odtwarzacze traktują to jako zmianę utworu, bez rozłączania słuchaczy. Zmiana następuje przy najbliższym zapisie.
/// </summary>
internal sealed class FlacChainStream : Stream
{
    private sealed record Meta(string? Artist, string? Title);

    private readonly Func<string?, string?, FfmpegEncoderStream> _factory;
    private FfmpegEncoderStream _cur;
    private Meta _active;
    private volatile Meta? _pending;

    public FlacChainStream(Func<string?, string?, FfmpegEncoderStream> factory, string? artist, string? title)
    {
        _factory = factory;
        _active = new Meta(artist, title);
        _cur = factory(artist, title);
    }

    /// <summary>Wołane z dowolnego wątku; efekt przy najbliższym zapisie audio.</summary>
    public void SetMetadata(string? artist, string? title) => _pending = new Meta(artist, title);

    public override void Write(byte[] buffer, int offset, int count)
    {
        var p = _pending;
        if (p != null)
        {
            _pending = null;
            if (p != _active)
            {
                // stary proces dostaje koniec danych, dopisuje końcówkę strumienia (EOS) i dopiero potem startuje nowy –
                // dzięki temu dane dwóch strumieni Ogg nie mieszają się na połączeniu
                _cur.Dispose();
                _active = p;
                _cur = _factory(p.Artist, p.Title);
            }
        }
        _cur.Write(buffer, offset, count);
    }

    public override void Flush() => _cur.Flush();

    protected override void Dispose(bool disposing)
    {
        if (disposing) { try { _cur.Dispose(); } catch { } }
        base.Dispose(disposing);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
