using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.ObjectModel;

namespace RadioBroadcaster;

/// <summary>
/// Decyduje, co zagra jako następne: dżingiel, utwór z kolejki czy z playlisty.
/// Kolejność: dżingiel (gdy wypada) → utwór wskazany dwuklikiem → kolejka → playlista.
/// Wywoływany WYŁĄCZNIE z wątku UI (kolekcje są ObservableCollection).
/// </summary>
public sealed class RadioScheduler
{
    private ObservableCollection<TrackItem> _playlist;
    private readonly ObservableCollection<TrackItem> _queue;
    private readonly ObservableCollection<TrackItem> _jingles;
    private readonly AppSettings _s;
    private readonly Random _rnd = new();
    private readonly List<TrackItem> _bag = new();

    private int _index = -1;
    private int _jingleIndex = -1;
    private int _tracksSinceJingle;
    private DateTime _lastJingleUtc = DateTime.UtcNow;
    private TrackItem? _requested;
    private TrackItem? _lastJingleItem;
    private bool _forceJingle;
    private bool _ended;
    private bool _bagFilled;
    private int _epoch;
    private bool _allLimitedWarned;

    /// <summary>Liczniki odtworzeń do limitów dziennych / tygodniowych (ustawiane przez okno; null = brak limitów).</summary>
    public PlayCounts? Counts { get; set; }
    /// <summary>Komunikaty dla użytkownika (dziennik).</summary>
    public Action<string>? Log { get; set; }

    // --- element wydany silnikowi (pobrany z wyprzedzeniem), który jeszcze nie zaczął grać ---
    private TrackItem? _issued;
    private Action? _undo;          // cofnięcie wydania (null = nie da się / nie trzeba)
    private Action? _pickUndo;      // wypełniane przez PickTrack
    private readonly HashSet<TrackItem> _reserved = new();   // utwory z kolejki wydane, ale jeszcze niegrane

    /// <summary>Rośnie przy każdej zmianie kolejki / ręcznej ingerencji; silnik unieważnia wtedy pobrany wcześniej utwór.</summary>
    public int Epoch => Volatile.Read(ref _epoch);

    public RadioScheduler(ObservableCollection<TrackItem> playlist, ObservableCollection<TrackItem> jingles,
        ObservableCollection<TrackItem> queue, AppSettings settings)
    {
        _playlist = playlist;
        _jingles = jingles;
        _queue = queue;
        _s = settings;
    }

    /// <summary>
    /// Zapomina o elemencie wydanym, a niezagranym. Z runUndo=true cofa jego skutki
    /// (pozycja na playliście, licznik dżingli), żeby utwór nie przepadł.
    /// </summary>
    private void ReleaseIssued(bool runUndo)
    {
        if (runUndo) _undo?.Invoke();
        _undo = null;
        _issued = null;
        _reserved.Clear();
    }

    /// <summary>Przełącza playlistę na antenie; następny utwór będzie z jej początku (lub losowy).</summary>
    public void SetPlaylist(ObservableCollection<TrackItem> playlist)
    {
        ReleaseIssued(runUndo: false);
        _playlist = playlist;
        _index = -1;
        _bag.Clear();
        _bagFilled = false;
        _ended = false;
        Interlocked.Increment(ref _epoch);
    }

    /// <summary>
    /// Po zmianie kolejności bieżącej playlisty (sortowanie): następny utwór to ten po aktualnie granym
    /// w nowej kolejności (albo początek listy, gdy nic nie gra).
    /// </summary>
    public void Resync(TrackItem? current)
    {
        ReleaseIssued(runUndo: false);
        _index = current == null ? -1 : _playlist.IndexOf(current);
        Interlocked.Increment(ref _epoch);
    }

    /// <summary>Utwór z playlisty, na którym stoi scheduler (ostatnio wybrany) – do zachowania pozycji przy sortowaniu.</summary>
    public TrackItem? PositionTrack => _index >= 0 && _index < _playlist.Count ? _playlist[_index] : null;

    /// <summary>Po zmianie kolejności playlisty: pozycja idzie za utworem <paramref name="anchor"/>; nic już wydanego nie jest cofane.</summary>
    public void Reorder(TrackItem? anchor)
    {
        if (anchor == null) return;
        int i = _playlist.IndexOf(anchor);
        if (i >= 0) _index = i;
    }

    /// <summary>Wywoływane przy starcie nadawania.</summary>
    public void Reset()
    {
        ReleaseIssued(runUndo: true);   // silnik zaczyna od zera – pobrany wcześniej utwór wraca na swoje miejsce
        _tracksSinceJingle = 0;
        _lastJingleUtc = DateTime.UtcNow;
        _ended = false;
    }

    /// <summary>Po ręcznym "Następny" – wznawia, jeśli playlista się skończyła.</summary>
    public void Resume() => _ended = false;

    /// <summary>Wymusza dżingiel jako następny element.</summary>
    public void ForceJingle()
    {
        ReleaseIssued(runUndo: true);
        _forceJingle = true;
        Interlocked.Increment(ref _epoch);
    }

    /// <summary>Wskazuje konkretny utwór jako następny (dwuklik na liście / w kolejce).</summary>
    public void Request(TrackItem track)
    {
        ReleaseIssued(runUndo: true);
        _requested = track;
        _ended = false;
        Interlocked.Increment(ref _epoch);
    }

    /// <summary>
    /// Wywoływane po każdej zmianie kolejki (dodanie, usunięcie, przesunięcie). Jeśli następny utwór został już
    /// pobrany z wyprzedzeniem, cofa go, żeby nowy stan kolejki zadziałał od razu na kolejny utwór.
    /// </summary>
    public void QueueChanged()
    {
        if (_undo == null) return;   // nic do cofnięcia (np. dżingiel albo utwór wskazany ręcznie)

        ReleaseIssued(runUndo: true);
        Interlocked.Increment(ref _epoch);
    }

    /// <summary>Silnik zaczął grać element – utwór z kolejki znika z kolejki.</summary>
    public void NotifyStarted(PlayItem? item)
    {
        var track = item?.Track;
        if (item == null || track == null) return;

        if (ReferenceEquals(track, _issued))
        {
            _issued = null;
            _undo = null;
        }

        if (!item.IsJingle)
        {
            _reserved.Remove(track);
            int qi = _queue.IndexOf(track);
            if (qi >= 0) _queue.RemoveAt(qi);
        }
    }

    // ------------------------------------------------------------ limity odtworzeń

    private bool IsAllowed(TrackItem t, DateTime now)
    {
        if (Counts == null) return true;
        if (_s.LimitPerDayEnabled && Counts.Today(t.Path, now) >= Math.Max(1, _s.MaxPlaysPerDay)) return false;
        if (_s.LimitPerWeekEnabled && Counts.ThisWeek(t.Path, now) >= Math.Max(1, _s.MaxPlaysPerWeek)) return false;
        return true;
    }

    /// <summary>
    /// Filtr „utwór nie przekroczył limitu” albo null, gdy limity są wyłączone. Gdy WSZYSTKIE utwory z playlisty
    /// wyczerpały limit, też zwraca null (limit jest wtedy pomijany) – antena nie może zamilknąć.
    /// </summary>
    private Func<TrackItem, bool>? ActiveFilter(bool announce)
    {
        bool active = Counts != null &&
                      ((_s.LimitPerDayEnabled && _s.MaxPlaysPerDay > 0) || (_s.LimitPerWeekEnabled && _s.MaxPlaysPerWeek > 0));
        if (!active)
        {
            _allLimitedWarned = false;
            return null;
        }

        var now = DateTime.Now;
        if (!_playlist.Any(t => IsAllowed(t, now)))
        {
            if (announce && !_allLimitedWarned && _playlist.Count > 0)
            {
                _allLimitedWarned = true;
                Log?.Invoke("Wszystkie utwory na playliście osiągnęły limit odtworzeń – na razie limit jest pomijany, żeby antena nie zamilkła.");
            }
            return null;
        }

        _allLimitedWarned = false;
        return t => IsAllowed(t, now);
    }

    /// <summary>Następny utwór playlisty po kolei (z pominięciem tych po limicie) – bez zmiany stanu. Null = koniec playlisty.</summary>
    private TrackItem? PeekSequential(Func<TrackItem, bool>? filter)
    {
        int next = _index;
        for (int step = 0; step < _playlist.Count; step++)
        {
            next++;
            if (next >= _playlist.Count)
            {
                if (!_s.Loop) return null;
                next = 0;
            }
            var c = _playlist[next];
            if (filter == null || filter(c)) return c;
        }
        return null;
    }

    /// <summary>
    /// Podgląd tego, co zagra jako następne – NIE zmienia stanu schedulera (do wyświetlania w oknie).
    /// Zwraca null, gdy nic więcej nie zagra (playlista skończona, brak zapętlenia).
    /// Przy losowej kolejności i losowych dżinglach nie zawsze da się podać tytuł z góry – wtedy opis ogólny.
    /// </summary>
    public string? PeekNext()
    {
        // element już pobrany przez silnik z wyprzedzeniem – to na pewno on zagra jako następny
        if (_issued != null)
            return _jingles.Contains(_issued) ? JingleText(_issued) : TrackText(_issued);

        if (_requested != null)
            return TrackText(_requested);

        if (_jingles.Count > 0 && (_forceJingle || JingleDue()))
        {
            if (!_s.JingleRandom || _jingles.Count == 1)
            {
                int ji = _s.JingleRandom ? 0 : (_jingleIndex + 1) % _jingles.Count;
                return JingleText(_jingles[ji]);
            }
            return "🔔 dżingiel (losowy)";
        }

        var queued = _queue.FirstOrDefault(t => !_reserved.Contains(t));
        if (queued != null)
            return TrackText(queued);

        if (_ended || _playlist.Count == 0)
            return null;

        var filter = ActiveFilter(false);
        if (_s.Shuffle)
        {
            var fromBag = _bag.FirstOrDefault(t => _playlist.Contains(t) && (filter == null || filter(t)));
            if (fromBag != null) return TrackText(fromBag);
            if (_bagFilled && !_s.Loop) return null;
            return "♪ losowy utwór z playlisty";
        }

        var seq = PeekSequential(filter);
        return seq == null ? null : TrackText(seq);
    }

    /// <summary>
    /// Element (utwór lub dżingiel), który zagra jako następny – tak jak <see cref="PeekNext"/> NIE zmienia stanu.
    /// Null, gdy nic nie zagra albo wybór jest losowy i jeszcze nieznany (np. losowy dżingiel).
    /// </summary>
    public TrackItem? PeekNextTrack()
    {
        if (_issued != null) return _issued;
        if (_requested != null) return _requested;

        if (_jingles.Count > 0 && (_forceJingle || JingleDue()))
        {
            if (!_s.JingleRandom || _jingles.Count == 1)
            {
                int ji = _s.JingleRandom ? 0 : (_jingleIndex + 1) % _jingles.Count;
                return _jingles[ji];
            }
            return null;
        }

        var queued = _queue.FirstOrDefault(t => !_reserved.Contains(t));
        if (queued != null) return queued;

        if (_ended || _playlist.Count == 0) return null;

        var filter = ActiveFilter(false);
        if (_s.Shuffle)
            return _bag.FirstOrDefault(t => _playlist.Contains(t) && (filter == null || filter(t)));

        return PeekSequential(filter);
    }

    /// <summary>
    /// Najbliższe utwory, które scheduler wyda po tym, który już został pobrany (kolejka, potem playlista / losowa „torba”) –
    /// BEZ zmiany stanu. Dżingle nie przesuwają pozycji, więc to także utwory po ewentualnym dżinglu. Do rozgrzewania pomiarów w tle.
    /// </summary>
    public List<TrackItem> PeekUpcomingTracks(int count)
    {
        var result = new List<TrackItem>();
        if (_requested != null) result.Add(_requested);

        foreach (var q in _queue)
        {
            if (result.Count >= count) return result;
            if (!_reserved.Contains(q) && !result.Contains(q)) result.Add(q);
        }

        if (_ended || _playlist.Count == 0 || result.Count >= count) return result;

        var filter = ActiveFilter(false);
        if (_s.Shuffle)
        {
            foreach (var t in _bag)
            {
                if (result.Count >= count) break;
                if (_playlist.Contains(t) && !result.Contains(t) && (filter == null || filter(t))) result.Add(t);
            }
            return result;
        }

        for (int k = 1; k <= _playlist.Count && result.Count < count; k++)
        {
            int i = _index + k;
            if (i >= _playlist.Count)
            {
                if (!_s.Loop) break;
                i %= _playlist.Count;
            }
            var t = _playlist[i];
            if (!result.Contains(t) && (filter == null || filter(t))) result.Add(t);
        }
        return result;
    }

    private static string TrackText(TrackItem t) => "♪ " + t.Meta;
    private static string JingleText(TrackItem t) => "🔔 Dżingiel: " + t.Meta;

    public PlayItem? Next()
    {
        if (_requested == null && (_forceJingle || JingleDue()))
        {
            var j = PickJingle();
            _forceJingle = false;
            if (j != null)
            {
                _tracksSinceJingle = 0;
                _lastJingleUtc = DateTime.UtcNow;
                _issued = j;
                _undo = null;
                return new PlayItem(j.Path, "Dżingiel: " + j.Meta, true, j, Epoch);
            }
        }

        _pickUndo = null;
        var t = PickTrack();
        if (t == null) return null;

        _tracksSinceJingle++;
        _issued = t;
        var undo = _pickUndo;
        _undo = undo == null
            ? null
            : () => { undo(); _tracksSinceJingle = Math.Max(0, _tracksSinceJingle - 1); };
        return new PlayItem(t.Path, t.Meta, false, t, Epoch);
    }

    private bool JingleDue()
    {
        if (_jingles.Count == 0) return false;

        if (_s.JingleByTracks && _tracksSinceJingle > 0 && _tracksSinceJingle >= Math.Max(1, _s.JingleTracks))
            return true;

        if (_s.JingleByMinutes && (DateTime.UtcNow - _lastJingleUtc).TotalMinutes >= Math.Max(1, _s.JingleMinutes))
            return true;

        return false;
    }

    private TrackItem? PickJingle()
    {
        if (_jingles.Count == 0) return null;

        TrackItem j;
        if (_s.JingleRandom)
        {
            if (_jingles.Count == 1)
            {
                j = _jingles[0];
            }
            else
            {
                do { j = _jingles[_rnd.Next(_jingles.Count)]; }
                while (j == _lastJingleItem);
            }
        }
        else
        {
            _jingleIndex = (_jingleIndex + 1) % _jingles.Count;
            j = _jingles[_jingleIndex];
        }

        _lastJingleItem = j;
        return j;
    }

    /// <summary>Pierwszy utwór z kolejki, który nie jest już zarezerwowany (wydany, ale jeszcze niegrany).</summary>
    private TrackItem? PickQueued()
    {
        foreach (var q in _queue)
        {
            if (_reserved.Add(q)) return q;
        }
        return null;
    }

    private TrackItem? PickTrack()
    {
        if (_requested != null)
        {
            var r = _requested;
            _requested = null;
            _bag.Remove(r);
            int idx = _playlist.IndexOf(r);
            if (idx >= 0) _index = idx;   // utwór z kolejki nie przesuwa pozycji na playliście
            if (_queue.Contains(r)) _reserved.Add(r);   // żeby nie wylosować go drugi raz, zanim zacznie grać
            return r;
        }

        // kolejka ma pierwszeństwo przed playlistą – także gdy playlista się skończyła
        var queued = PickQueued();
        if (queued != null)
        {
            _pickUndo = () => { };   // cofnięcie = zwolnienie rezerwacji (robi ReleaseIssued)
            return queued;
        }

        if (_ended || _playlist.Count == 0) return null;

        int prev = _index;
        // cofnięcie wskazuje utwór, nie numer – playlista może zostać posortowana, zanim wydany utwór zacznie grać
        var prevItem = prev >= 0 && prev < _playlist.Count ? _playlist[prev] : null;
        int Restore() => prevItem == null ? -1 : _playlist.IndexOf(prevItem);

        var filter = ActiveFilter(true);

        if (_s.Shuffle)
        {
            _bag.RemoveAll(t => !_playlist.Contains(t));

            // utwory pominięte przez limit są „zużyte” w tej turze losowania; przy cofnięciu wracają na początek torby
            var taken = new List<TrackItem>();
            TrackItem? picked = null;
            bool refilled = false;
            while (picked == null)
            {
                if (_bag.Count == 0)
                {
                    if (_bagFilled && !_s.Loop)
                    {
                        _bagFilled = false;
                        _ended = true;
                        return null;
                    }
                    if (refilled)
                    {
                        picked = taken.Count > 0 ? taken[^1] : null;   // zabezpieczenie – nie powinno się zdarzyć
                        break;
                    }
                    _bag.AddRange(_playlist.OrderBy(_ => _rnd.Next()));
                    _bagFilled = true;
                    refilled = true;
                    taken.Clear();
                }
                var c = _bag[0];
                _bag.RemoveAt(0);
                taken.Add(c);
                if (filter == null || filter(c)) picked = c;
            }
            if (picked == null) return null;

            _index = _playlist.IndexOf(picked);
            _pickUndo = () => { _bag.InsertRange(0, taken); _index = Restore(); };
            return picked;
        }

        // po kolei: utwory po limicie są pomijane (pozycja na liście przesuwa się za nie)
        int next = _index;
        TrackItem? pick = null;
        for (int step = 0; step < _playlist.Count; step++)
        {
            next++;
            if (next >= _playlist.Count)
            {
                if (!_s.Loop)
                {
                    _ended = true;
                    _index = -1;
                    return null;
                }
                next = 0;
            }
            var c = _playlist[next];
            if (filter == null || filter(c)) { pick = c; break; }
        }
        if (pick == null) return null;

        _index = next;
        _pickUndo = () => { _index = Restore(); };
        return pick;
    }
}
