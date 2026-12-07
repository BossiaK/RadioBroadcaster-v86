using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace RadioBroadcaster;

/// <summary>Otwiera plik audio i zwraca strumień float: stereo, w zadanej częstotliwości próbkowania (nadawanie: 44.1 / 48 kHz).</summary>
public static class AudioSource
{
    /// <summary>Częstotliwość, przy której mierzymy głośność (LUFS) – stała, żeby zapamiętane pomiary pozostały ważne.</summary>
    public const int AnalysisRate = 44100;

    /// <summary>Pliki większe od tego (MB) dekodujemy bezpośrednio z dysku zamiast z kopii w pamięci.</summary>
    private const long MaxInMemoryBytes = 150L * 1024 * 1024;

    /// <summary>
    /// Otwiera plik do dekodowania. MP3 i FLAC (formaty z edycją tagów) wczytujemy w całości do pamięci i dekodujemy z tej kopii –
    /// plik na dysku nie jest wtedy zablokowany i można zapisać jego tagi także w trakcie grania na antenie.
    /// Gdy odczyt z pamięci się nie uda (nietypowy plik), wracamy do zwykłego otwarcia z dysku.
    /// </summary>
    public static MediaFoundationReader OpenReader(string path)
    {
        string ext = Path.GetExtension(path);
        bool taggable = ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".flac", StringComparison.OrdinalIgnoreCase);

        if (taggable)
        {
            try
            {
                var fi = new FileInfo(path);
                if (fi.Length > 0 && fi.Length <= MaxInMemoryBytes)
                {
                    byte[] data;
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                               FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan))
                    {
                        data = new byte[fs.Length];
                        int read = 0;
                        while (read < data.Length)
                        {
                            int n = fs.Read(data, read, data.Length - read);
                            if (n <= 0) break;
                            read += n;
                        }
                        if (read != data.Length) throw new IOException("Niepełny odczyt pliku.");
                    }

                    var reader = new StreamMediaFoundationReader(new MemoryStream(data, writable: false));
                    if (reader.TotalTime > TimeSpan.Zero) return reader;
                    reader.Dispose();
                }
            }
            catch
            {
                // spadamy do zwykłego otwarcia z dysku
            }
        }

        return new MediaFoundationReader(path);
    }

    public static ISampleProvider Open(string path, out MediaFoundationReader reader, int sampleRate)
    {
        reader = OpenReader(path);
        try
        {
            ISampleProvider sp = reader.ToSampleProvider();

            if (sp.WaveFormat.Channels == 1)
            {
                sp = new MonoToStereoSampleProvider(sp);
            }
            else if (sp.WaveFormat.Channels > 2)
            {
                var mux = new MultiplexingSampleProvider(new[] { sp }, 2);
                mux.ConnectInputToOutput(0, 0);
                mux.ConnectInputToOutput(1, 1);
                sp = mux;
            }

            if (sp.WaveFormat.SampleRate != sampleRate)
                sp = new WdlResamplingSampleProvider(sp, sampleRate);

            return sp;
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }
}
