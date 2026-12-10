using System;
using System.ComponentModel;
using System.Text.Json.Serialization;

namespace RadioBroadcaster;

/// <summary>Kiedy zagrać zaplanowany utwór względem tego, co akurat leci.</summary>
public enum ScheduleMode
{
    /// <summary>Wchodzi jako następny – po zakończeniu bieżącego utworu.</summary>
    AfterCurrent = 0,
    /// <summary>Przerywa bieżący utwór (jak „Następny”) i wchodzi od razu o zadanej godzinie.</summary>
    Immediate = 1
}

public enum ScheduleRepeat { Once = 0, Daily = 1, Weekly = 2 }

public enum ScheduleState
{
    /// <summary>Czeka na swoją godzinę (cykliczne wpisy zostają w tym stanie na zawsze).</summary>
    Pending = 0,
    /// <summary>Jednorazowy wpis, który już zagrał.</summary>
    Done = 1,
    /// <summary>Jednorazowy wpis, którego godzina minęła, gdy program nie grał (albo nie było pliku).</summary>
    Missed = 2,
    /// <summary>Jednorazowy wpis, dla którego w wyznaczonym czasie nie znaleziono pliku.</summary>
    MissingFile = 3
}

/// <summary>Jeden wpis harmonogramu: plik, data i godzina (czas lokalny), tryb wejścia i ewentualne powtarzanie.</summary>
public sealed class ScheduleEntry : INotifyPropertyChanged
{
    private bool _enabled = true;
    private DateTime _when;
    private ScheduleState _state;
    private DateTime? _lastFired;

    public string Path { get; set; } = "";
    /// <summary>Tytuł do wyświetlania (z tagów w chwili dodania); gdy pusty – nazwa pliku.</summary>
    public string Title { get; set; } = "";

    public DateTime When
    {
        get => _when;
        set { _when = value; Notify(); }
    }

    public ScheduleMode Mode { get; set; } = ScheduleMode.AfterCurrent;
    public ScheduleRepeat Repeat { get; set; } = ScheduleRepeat.Once;

    public bool Enabled
    {
        get => _enabled;
        set { _enabled = value; Notify(); }
    }

    public ScheduleState State
    {
        get => _state;
        set { _state = value; Notify(); }
    }

    public DateTime? LastFired
    {
        get => _lastFired;
        set { _lastFired = value; Notify(); }
    }

    // ------------------------------------------------------------ wyświetlanie (teksty po polsku, tłumaczone w XAML przez LocConverter)

    [JsonIgnore] public string WhenText => When.ToString("yyyy-MM-dd  HH:mm");
    [JsonIgnore] public string FileText => string.IsNullOrWhiteSpace(Title) ? System.IO.Path.GetFileNameWithoutExtension(Path) : Title;

    [JsonIgnore] public string ModeText => Mode == ScheduleMode.Immediate ? "Natychmiast" : "Po utworze";

    [JsonIgnore]
    public string RepeatText => Repeat switch
    {
        ScheduleRepeat.Daily => "Codziennie",
        ScheduleRepeat.Weekly => "Co tydzień",
        _ => "Raz"
    };

    [JsonIgnore]
    public string StatusText => State switch
    {
        ScheduleState.Done => "Zagrano",
        ScheduleState.Missed => "Przegapiono",
        ScheduleState.MissingFile => "Brak pliku",
        _ => Enabled ? "Oczekuje" : "Wyłączony"
    };

    /// <summary>Podpowiedź wiersza: pełna ścieżka i (jeśli było) czas ostatniego zagrania.</summary>
    [JsonIgnore]
    public string Tip => LastFired is DateTime lf ? $"{Path}\nOstatnio zagrano: {lf:yyyy-MM-dd HH:mm:ss}" : Path;

    /// <summary>Wpis czeka na swoją godzinę i jest włączony (pozostałe są w liście przygaszone).</summary>
    [JsonIgnore] public bool IsActive => Enabled && State == ScheduleState.Pending;

    /// <summary>Zaznaczenie „włączony” ma sens tylko dla wpisów, które jeszcze czekają.</summary>
    [JsonIgnore] public bool CanToggle => State == ScheduleState.Pending;

    /// <summary>
    /// Najbliższy termin wpisu cyklicznego późniejszy niż <paramref name="now"/> (dni dodawane kalendarzowo, więc godzina
    /// zostaje ta sama także przy zmianie czasu). Wpis jednorazowy zostaje bez zmian.
    /// </summary>
    public static DateTime NextOccurrence(DateTime when, ScheduleRepeat repeat, DateTime now)
    {
        if (repeat == ScheduleRepeat.Once) return when;
        int days = repeat == ScheduleRepeat.Daily ? 1 : 7;
        while (when <= now) when = when.AddDays(days);
        return when;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
}
