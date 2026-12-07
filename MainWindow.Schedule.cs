using System.IO;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace RadioBroadcaster;

/// <summary>
/// Harmonogram: zaplanowane odtworzenia plików o zadanej dacie i godzinie. Co sekundę (timer „Następny”) sprawdzamy,
/// czy któryś wpis jest już „wymagalny”; wtedy plik trafia na początek kolejki (tryb „Po utworze”) albo – w trybie
/// „Natychmiast” – dodatkowo przerywa bieżący utwór. Dalej działa zwykła kolejka, więc wpis dostaje normalne przejścia,
/// wpis w historii i licznik odtworzeń, a limity odtworzeń go nie dotyczą (jak każdego utworu z kolejki).
/// </summary>
public partial class MainWindow
{
    private readonly ObservableCollection<ScheduleEntry> _schedule = new();

    /// <summary>Jak długo po wyznaczonej godzinie wpis jeszcze zagra (np. gdy akurat nie włączono Play); później jest pomijany.</summary>
    private static readonly TimeSpan ScheduleGrace = TimeSpan.FromMinutes(5);

    private static readonly string[] ScheduleModeItems = { "Po bieżącym utworze", "Natychmiast (przerwij bieżący)" };
    private static readonly string[] ScheduleRepeatItems = { "Jednorazowo", "Codziennie", "Co tydzień" };

    private static readonly string[] DateFormats =
        { "yyyy-MM-dd", "dd.MM.yyyy", "d.M.yyyy", "dd-MM-yyyy", "d-M-yyyy", "yyyy/MM/dd", "yyyy.MM.dd" };
    private static readonly string[] TimeFormats = { "H:mm", "HH:mm", "H.mm", "HH.mm", "H:mm:ss", "HH:mm:ss" };

    private void InitSchedule()
    {
        foreach (var e in _settings.Schedule.OrderBy(x => x.When)) _schedule.Add(e);
        ScheduleList.ItemsSource = _schedule;

        ScheduleModeBox.ItemsSource = ScheduleModeItems;
        ScheduleModeBox.SelectedIndex = 0;
        ScheduleRepeatBox.ItemsSource = ScheduleRepeatItems;
        ScheduleRepeatBox.SelectedIndex = 0;

        // domyślnie za kwadrans, zaokrąglone do pełnej minuty
        var t = DateTime.Now.AddMinutes(15);
        ScheduleDateBox.Text = t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        ScheduleTimeBox.Text = t.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    // ------------------------------------------------------------ wyzwalanie

    private void CheckSchedule()
    {
        if (_schedule.Count == 0) return;

        var now = DateTime.Now;
        List<ScheduleEntry>? due = null;
        foreach (var e in _schedule)
            if (e.Enabled && e.State == ScheduleState.Pending && e.When <= now)
                (due ??= new()).Add(e);
        if (due == null) return;

        bool changed = false, skipNow = false;
        var inserts = new List<TrackItem>();

        foreach (var e in due.OrderBy(x => x.When))
        {
            if (now - e.When > ScheduleGrace)
            {
                AppendLog($"Harmonogram: pominięto „{e.FileText}” – termin ({e.WhenText.Replace("  ", " ")}) minął o ponad 5 minut, a muzyka nie grała.");
                if (e.Repeat == ScheduleRepeat.Once) e.State = ScheduleState.Missed;
                else e.When = ScheduleEntry.NextOccurrence(e.When, e.Repeat, now);
                changed = true;
                continue;
            }

            if (!_engine.IsPlaying) continue;   // wpis czeka na Play (do końca czasu karencji)

            if (!File.Exists(e.Path))
            {
                AppendLog($"Harmonogram: nie znaleziono pliku „{e.Path}” – wpis pominięty.");
                if (e.Repeat == ScheduleRepeat.Once) e.State = ScheduleState.MissingFile;
                else e.When = ScheduleEntry.NextOccurrence(e.When, e.Repeat, now);
                changed = true;
                continue;
            }

            inserts.Add(TrackItem.FromFile(e.Path));
            if (e.Mode == ScheduleMode.Immediate) skipNow = true;
            AppendLog(e.Mode == ScheduleMode.Immediate
                ? $"Harmonogram: „{e.FileText}” – gra od razu."
                : $"Harmonogram: „{e.FileText}” – zagra po bieżącym utworze.");

            e.LastFired = now;
            if (e.Repeat == ScheduleRepeat.Once) e.State = ScheduleState.Done;
            else e.When = ScheduleEntry.NextOccurrence(e.When, e.Repeat, now);
            changed = true;
        }

        if (inserts.Count > 0)
        {
            // kilka wpisów naraz: wstawiamy od końca, żeby wcześniejszy termin był pierwszy w kolejce
            for (int i = inserts.Count - 1; i >= 0; i--) _queue.Insert(0, inserts[i]);
            _scheduler.QueueChanged();
            if (skipNow)
            {
                _scheduler.Resume();
                _engine.Skip();
            }
        }

        if (changed)
        {
            ResortSchedule();
            SaveSettings();
        }
    }

    private void ResortSchedule()
    {
        var sorted = _schedule.OrderBy(x => x.When).ToList();
        for (int i = 0; i < sorted.Count; i++)
        {
            int cur = _schedule.IndexOf(sorted[i]);
            if (cur != i) _schedule.Move(cur, i);
        }
    }

    // ------------------------------------------------------------ obsługa zakładki

    private void ScheduleBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = FileFilter, Title = Loc.T("Wybierz plik do zaplanowania") };
        if (dlg.ShowDialog(this) == true) ScheduleFileBox.Text = dlg.FileName;
    }

    private void ScheduleFromSelection_Click(object sender, RoutedEventArgs e)
    {
        var track = SelectedTab.ListBox.SelectedItems.Cast<TrackItem>().FirstOrDefault()
                    ?? QueueBox.SelectedItems.Cast<TrackItem>().FirstOrDefault();
        if (track == null)
        {
            Loc.Msg(this, "Zaznacz utwór na playliście (albo w kolejce), a potem kliknij ten przycisk.",
                "Radio Broadcaster", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ScheduleFileBox.Text = track.Path;
    }

    private void ScheduleToday_Click(object sender, RoutedEventArgs e) =>
        ScheduleDateBox.Text = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private void ScheduleTomorrow_Click(object sender, RoutedEventArgs e) =>
        ScheduleDateBox.Text = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private void ScheduleAdd_Click(object sender, RoutedEventArgs e)
    {
        string path = ScheduleFileBox.Text.Trim().Trim('"');
        if (path.Length == 0 || !File.Exists(path))
        {
            Loc.Msg(this, "Wskaż istniejący plik audio do zaplanowania.", "Radio Broadcaster",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!DateTime.TryParseExact(ScheduleDateBox.Text.Trim(), DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            Loc.Msg(this, "Nieprawidłowa data. Wpisz ją w formacie RRRR-MM-DD (np. 2026-12-24) albo DD.MM.RRRR.",
                "Radio Broadcaster", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!DateTime.TryParseExact(ScheduleTimeBox.Text.Trim(), TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            Loc.Msg(this, "Nieprawidłowa godzina. Wpisz ją w formacie GG:MM (np. 18:30).",
                "Radio Broadcaster", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var when = date.Date + time.TimeOfDay;
        var repeat = (ScheduleRepeat)Math.Clamp(ScheduleRepeatBox.SelectedIndex, 0, 2);
        var mode = ScheduleModeBox.SelectedIndex == 1 ? ScheduleMode.Immediate : ScheduleMode.AfterCurrent;
        var now = DateTime.Now;

        if (when <= now)
        {
            if (repeat == ScheduleRepeat.Once)
            {
                Loc.Msg(this, "Ta data i godzina już minęły – wybierz termin w przyszłości.",
                    "Radio Broadcaster", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            when = ScheduleEntry.NextOccurrence(when, repeat, now);   // wpis cykliczny: pierwszy raz przy najbliższej okazji
        }

        var track = TrackItem.FromFile(path);
        var entry = new ScheduleEntry { Path = path, Title = track.Meta, When = when, Mode = mode, Repeat = repeat };

        int idx = 0;
        while (idx < _schedule.Count && _schedule[idx].When <= entry.When) idx++;
        _schedule.Insert(idx, entry);
        ScheduleList.SelectedItem = entry;
        ScheduleList.ScrollIntoView(entry);

        AppendLog($"Harmonogram: dodano „{entry.FileText}” na {entry.WhenText.Replace("  ", " ")}.");
        SaveSettings();
    }

    private void ScheduleRemove_Click(object sender, RoutedEventArgs e)
    {
        var sel = ScheduleList.SelectedItems.Cast<ScheduleEntry>().ToList();
        if (sel.Count == 0) return;
        foreach (var s in sel) _schedule.Remove(s);
        SaveSettings();
    }

    private void ScheduleClearDone_Click(object sender, RoutedEventArgs e)
    {
        var done = _schedule.Where(x => x.State != ScheduleState.Pending).ToList();
        if (done.Count == 0) return;
        foreach (var s in done) _schedule.Remove(s);
        SaveSettings();
    }

    private void ScheduleEnabled_Click(object sender, RoutedEventArgs e) => SaveSettings();
}
