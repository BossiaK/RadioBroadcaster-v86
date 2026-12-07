using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RadioBroadcaster;

public static class SettingsStore
{
    private static string Dir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RadioBroadcaster");

    private static string FilePath => Path.Combine(Dir, "settings.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        AppSettings s;
        try
        {
            s = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings()
                : new AppSettings();
        }
        catch
        {
            // uszkodzony plik – start z domyślnymi
            s = new AppSettings();
        }

        Normalize(s);
        return s;
    }

    /// <summary>Migracja ze starego formatu (jeden serwer w polach głównych), deszyfrowanie haseł, co najmniej jeden serwer.</summary>
    private static void Normalize(AppSettings s)
    {
        s.Servers ??= new List<ServerConfig>();
        s.Schedule ??= new List<ScheduleEntry>();
        s.Schedule.RemoveAll(e => e == null || string.IsNullOrWhiteSpace(e.Path));

        if (s.Servers.Count == 0 && (s.Host != null || s.Mount != null || s.PasswordProtected != null))
        {
            var d = new ServerConfig();
            s.Servers.Add(new ServerConfig
            {
                Host = s.Host ?? d.Host,
                Port = s.Port ?? d.Port,
                Mount = s.Mount ?? d.Mount,
                Username = s.Username ?? d.Username,
                PasswordProtected = s.PasswordProtected ?? "",
                UseTls = s.UseTls ?? d.UseTls,
                Method = s.Method ?? d.Method,
                BitrateKbps = s.BitrateKbps ?? d.BitrateKbps,
                SampleRate = s.SampleRate == 48000 ? 48000 : 44100,
                StationName = s.StationName ?? d.StationName,
                Genre = s.Genre ?? d.Genre,
                Description = s.Description ?? d.Description,
                IsPublic = s.IsPublic ?? d.IsPublic
            });
        }

        // globalna częstotliwość z poprzedniej wersji trafia do wszystkich serwerów (każdy ma teraz własną)
        if (s.SampleRate == 48000)
            foreach (var sv in s.Servers) sv.SampleRate = 48000;

        // stare pola są już przeniesione – nie zapisujemy ich ponownie
        s.Host = null; s.Port = null; s.Mount = null; s.Username = null; s.PasswordProtected = null;
        s.UseTls = null; s.Method = null; s.BitrateKbps = null; s.StationName = null; s.Genre = null;
        s.Description = null; s.IsPublic = null; s.SampleRate = null;

        if (s.Servers.Count == 0)
            s.Servers.Add(new ServerConfig());

        var ids = new HashSet<string>();
        foreach (var sv in s.Servers)
        {
            if (string.IsNullOrWhiteSpace(sv.Id) || !ids.Add(sv.Id))
            {
                sv.Id = Guid.NewGuid().ToString("N");
                ids.Add(sv.Id);
            }
            sv.Password = Unprotect(sv.PasswordProtected);
            sv.SampleRate = ServerConfig.NormalizeRate(sv.SampleRate, sv.IsFlac);
            sv.BitDepth = sv.BitDepth == 24 ? 24 : 16;
        }
    }

    public static void Save(AppSettings s)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            foreach (var sv in s.Servers)
                sv.PasswordProtected = Protect(sv.Password);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(s, Options));
        }
        catch
        {
            // zapis ustawień jest "best effort"
        }
    }

    private static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(bytes);
    }

    private static string Unprotect(string protectedB64)
    {
        if (string.IsNullOrEmpty(protectedB64)) return "";
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(protectedB64), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return "";
        }
    }
}
