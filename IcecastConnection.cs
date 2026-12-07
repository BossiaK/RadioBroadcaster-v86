using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace RadioBroadcaster;

/// <summary>Połączenie źródłowe (source client) z serwerem Icecast 2.x.</summary>
public sealed class IcecastConnection : IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    private readonly TcpClient _client;
    private readonly string _host;
    private readonly int _port;
    private readonly bool _tls;
    private readonly string _mount;
    private readonly string _auth;

    public Stream Stream { get; }

    private IcecastConnection(TcpClient client, Stream stream, ServerConfig s, string mount, string auth)
    {
        _client = client;
        Stream = stream;
        _host = s.Host;
        _port = s.Port;
        _tls = s.UseTls;
        _mount = mount;
        _auth = auth;
    }

    public static async Task<IcecastConnection> ConnectAsync(ServerConfig s, int sampleRate, CancellationToken ct)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(s.Host, s.Port, ct);
            Stream stream = client.GetStream();

            if (s.UseTls)
            {
                var ssl = new SslStream(stream, false);
                await ssl.AuthenticateAsClientAsync(s.Host);
                stream = ssl;
            }

            string mount = NormalizeMount(s.Mount);
            string auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{s.Username}:{s.Password}"));

            var sb = new StringBuilder();
            if (string.Equals(s.Method, "SOURCE", StringComparison.OrdinalIgnoreCase))
                sb.Append($"SOURCE {mount} HTTP/1.0\r\n");
            else
                sb.Append($"PUT {mount} HTTP/1.1\r\n");

            sb.Append($"Host: {s.Host}:{s.Port}\r\n");
            sb.Append($"Authorization: Basic {auth}\r\n");
            sb.Append("User-Agent: RadioBroadcaster/1.0\r\n");
            sb.Append(s.IsFlac ? "Content-Type: application/ogg\r\n"
                : string.Equals(s.Codec, "AAC", StringComparison.OrdinalIgnoreCase) ? "Content-Type: audio/aac\r\n"
                : "Content-Type: audio/mpeg\r\n");
            sb.Append($"Ice-Name: {Clean(s.StationName)}\r\n");
            sb.Append($"Ice-Genre: {Clean(s.Genre)}\r\n");
            sb.Append($"Ice-Description: {Clean(s.Description)}\r\n");
            sb.Append($"Ice-Public: {(s.IsPublic ? 1 : 0)}\r\n");
            // CBR: ice-bitrate; VBR: ice-quality (0.0–1.0, 1.0 = najwyższa jakość) – bitrate zmienia się w trakcie
            string quality = s.IsFlac ? "ice-quality=1.0"   // FLAC jest bezstratny – bitrate nie jest stały
                : s.IsVbr
                ? $"ice-quality={((9 - s.VbrLevel) / 9.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}"
                : $"ice-bitrate={s.BitrateKbps}";
            sb.Append($"Ice-Audio-Info: ice-samplerate={sampleRate};{quality};ice-channels=2\r\n");
            sb.Append("\r\n");

            var head = Encoding.UTF8.GetBytes(sb.ToString());
            await stream.WriteAsync(head, ct);
            await stream.FlushAsync(ct);

            // Icecast zwykle odpowiada od razu (200 OK albo 401/403). Część wersji przy PUT
            // nie odpowiada wcale – wtedy po krótkim czasie zakładamy, że jest OK.
            var readTask = ReadResponseAsync(stream);
            var finished = await Task.WhenAny(readTask, Task.Delay(2500, ct));
            ct.ThrowIfCancellationRequested();

            if (finished == readTask)
            {
                string resp = await readTask;
                if (resp.Length == 0)
                    throw new IOException("Serwer zamknął połączenie.");

                string first = resp.Split('\n')[0].Trim();
                var parts = first.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && int.TryParse(parts[1], out int code) && code != 200 && code != 100)
                    throw new IOException($"Serwer odrzucił połączenie: {first}");
            }
            else
            {
                // nie czekamy dłużej; ewentualny błąd odczytu ignorujemy
                _ = readTask.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            }

            return new IcecastConnection(client, stream, s, mount, auth);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Aktualizacja "Now playing" przez /admin/metadata (best effort).</summary>
    public async Task<bool> UpdateMetadataAsync(string song)
    {
        try
        {
            string scheme = _tls ? "https" : "http";
            string url = $"{scheme}://{_host}:{_port}/admin/metadata?mode=updinfo&mount={Uri.EscapeDataString(_mount)}" +
                         $"&song={Uri.EscapeDataString(song)}&charset=UTF-8";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", _auth);
            using var resp = await Http.SendAsync(req);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Aktualna liczba słuchaczy tego mountpointa (null = nie udało się ustalić). Najpierw /admin/listclients
    /// (działa na danych źródła), a gdy serwer tego nie udostępnia – publiczny /status-json.xsl.
    /// </summary>
    public async Task<int?> GetListenersAsync()
    {
        string baseUrl = $"{(_tls ? "https" : "http")}://{_host}:{_port}";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"{baseUrl}/admin/listclients?mount={Uri.EscapeDataString(_mount)}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", _auth);
            using var resp = await Http.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                var doc = XDocument.Parse(await resp.Content.ReadAsStringAsync());
                var el = doc.Descendants().FirstOrDefault(e =>
                    e.Name.LocalName.Equals("listeners", StringComparison.OrdinalIgnoreCase));
                if (el != null && int.TryParse(el.Value.Trim(), out int n)) return n;
                return doc.Descendants().Count(e => e.Name.LocalName.Equals("listener", StringComparison.OrdinalIgnoreCase));
            }
        }
        catch { }

        try
        {
            using var resp = await Http.GetAsync($"{baseUrl}/status-json.xsl");
            if (!resp.IsSuccessStatusCode) return null;

            using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (!json.RootElement.TryGetProperty("icestats", out var stats)) return null;
            if (!stats.TryGetProperty("source", out var src)) return 0;   // brak źródeł = nikt nie słucha

            var sources = src.ValueKind == JsonValueKind.Array ? src.EnumerateArray().ToList() : new List<JsonElement> { src };
            foreach (var one in sources)
            {
                if (!one.TryGetProperty("listenurl", out var lu) || lu.ValueKind != JsonValueKind.String) continue;
                if (!Uri.TryCreate(lu.GetString(), UriKind.Absolute, out var uri)) continue;
                if (!string.Equals(uri.AbsolutePath, _mount, StringComparison.OrdinalIgnoreCase)) continue;
                if (one.TryGetProperty("listeners", out var l) && l.TryGetInt32(out int n)) return n;
            }
        }
        catch { }

        return null;
    }

    private static async Task<string> ReadResponseAsync(Stream stream)
    {
        var buf = new byte[2048];
        int n = await stream.ReadAsync(buf, 0, buf.Length);
        return n <= 0 ? "" : Encoding.UTF8.GetString(buf, 0, n);
    }

    private static string NormalizeMount(string mount)
    {
        mount = (mount ?? "").Trim();
        if (mount.Length == 0) mount = "/radio";
        return mount.StartsWith('/') ? mount : "/" + mount;
    }

    private static string Clean(string? s) => (s ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();

    public void Dispose()
    {
        try { _client.Dispose(); } catch { }
    }
}
