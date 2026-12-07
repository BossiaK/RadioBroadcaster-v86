using System;
using System.IO;
using Microsoft.Win32;

namespace RadioBroadcaster;

/// <summary>
/// Uruchamianie programu razem z Windows: wpis w kluczu HKCU\Software\Microsoft\Windows\CurrentVersion\Run
/// (tylko bieżący użytkownik, bez uprawnień administratora). Stan jest czytany z rejestru, a nie z settings.json –
/// wpis można też wyłączyć poza programem (Menedżer zadań → Aplikacje startowe), więc rejestr jest źródłem prawdy.
/// </summary>
internal static class WindowsStartup
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "RadioBroadcaster";

    /// <summary>Pełna ścieżka uruchomionego pliku programu (null, gdy nieznana albo to host „dotnet”).</summary>
    private static string? ExePath
    {
        get
        {
            var path = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(path)) return null;
            var name = Path.GetFileNameWithoutExtension(path);
            return name.Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? null : path;
        }
    }

    private static string Command(string exe) => "\"" + exe + "\"";

    /// <summary>Czy program ma wpis autostartu i Windows go nie wyłączył (np. w Menedżerze zadań).</summary>
    public static bool IsEnabled()
    {
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            if (run?.GetValue(ValueName) is not string value || string.IsNullOrWhiteSpace(value))
                return false;

            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKeyPath);
            if (approved?.GetValue(ValueName) is byte[] { Length: > 0 } flags && (flags[0] & 1) == 1)
                return false;   // wpis jest, ale użytkownik wyłączył go w Menedżerze zadań

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Włącza albo usuwa autostart. Zwraca false i opis błędu, gdy rejestru nie udało się zmienić.</summary>
    public static bool SetEnabled(bool enable, out string? error)
    {
        error = null;
        try
        {
            if (enable)
            {
                var exe = ExePath;
                if (exe == null)
                {
                    error = "Nie można ustalić ścieżki programu (uruchomiono go przez „dotnet”).";
                    return false;
                }

                using (var run = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true))
                    run.SetValue(ValueName, Command(exe), RegistryValueKind.String);

                // jeśli wpis był wcześniej wyłączony w Menedżerze zadań, włączamy go z powrotem
                using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKeyPath, writable: true);
                approved?.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            else
            {
                using var run = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
                run?.DeleteValue(ValueName, throwOnMissingValue: false);

                using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKeyPath, writable: true);
                approved?.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Gdy autostart jest włączony, ale wpis wskazuje inną ścieżkę (program przeniesiono do innego folderu),
    /// poprawia wpis na bieżącą ścieżkę – żeby autostart nie przestał działać po przeniesieniu programu.
    /// </summary>
    public static void RefreshPath()
    {
        try
        {
            var exe = ExePath;
            if (exe == null) return;

            using var run = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (run?.GetValue(ValueName) is not string value) return;

            var wanted = Command(exe);
            if (!string.Equals(value, wanted, StringComparison.OrdinalIgnoreCase))
                run.SetValue(ValueName, wanted, RegistryValueKind.String);
        }
        catch
        {
            // best effort
        }
    }
}
