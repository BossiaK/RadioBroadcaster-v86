# Radio Broadcaster

Aplikacja dla Windows (WPF, .NET 8) do nadawania **radia internetowego** na serwer **Icecast**.

- odtwarza pliki **MP3 / FLAC** (oraz WAV, M4A, AAC, WMA) z playlisty,
- **wiele playlist w zakładkach** (nowa / zmień nazwę / usuń, wybór playlisty „na antenie” – oznaczona ▶),
- **sortowanie playlisty według daty modyfikacji pliku** (najnowsze lub najstarsze najpierw; data widoczna przy każdym utworze) – domyślnie **każdy folder osobno**: utwory z jednego folderu zostają razem, a sortowanie nie miesza folderów (pełna ścieżka pliku w podpowiedzi po najechaniu na utwór); jest też wariant „cała playlista razem”,
- **kontrolka ON AIR** (świeci na czerwono, bez animacji, gdy nadawanie jest połączone z serwerem) oraz **podgląd „Następny: …”** pod aktualnie granym utworem (dżingiel / utwór z kolejki / z playlisty; przy losowej kolejności bez z góry znanego tytułu pokazuje opis ogólny),
- **osobne przyciski „Play” i „Włącz nadawanie”**: Play (z Stop) uruchamia i zatrzymuje samo odtwarzanie playlisty, a „Włącz / Wyłącz nadawanie” łączy z serwerami lub je rozłącza – niezależnie od siebie. Można grać bez nadawania (muzyka w odsłuchu lokalnym), włączyć nadawanie w trakcie grania (słuchacze dostają od razu bieżący dźwięk) albo zatrzymać Play przy włączonym nadawaniu (na serwery idzie wtedy cisza, więc połączenia nie wygasają). Obok przycisków widać stan odtwarzania i nadawania,
- **wyłączanie pojedynczego serwera bez przerywania odtwarzania**: gdy nadawanie trwa, odznaczenie serwera na liście (zakładka „Serwery”) rozłącza tylko jego – muzyka i pozostałe serwery grają dalej. Wyłączony serwer można wtedy edytować (host, mountpoint, bitrate, kodek…), po czym zaznaczyć go z powrotem, a połączy się z nowymi ustawieniami. Można też dodać, zduplikować lub usunąć serwer w trakcie nadawania (nowy serwer startuje odznaczony),
- **autostart nadawania** (menu „Ustawienia” → „Autostart nadawania”): po uruchomieniu programu i wczytaniu playlist od razu włącza nadawanie (łączy z serwerami) i Play,
- **listy M3U / M3U8**: plik z listą można dodać przyciskiem „Dodaj pliki”, przeciągnąć na playlistę, kolejkę albo dżingle – dodane zostaną istniejące pliki audio z listy (ścieżki względne liczone od folderu listy, adresy http(s) pomijane, kodowanie UTF-8 albo ANSI); przycisk „💾 M3U” zapisuje bieżącą playlistę do M3U8,
- **menu główne** na górze okna: „Plik” (dodaj pliki / folder, zapis playlisty do M3U8, zamknięcie), „Playlista” (nowa, zmiana nazwy, usunięcie, ustawienie na antenę, sortowanie, wyszukiwanie – Ctrl+F), „Nadawanie” (Play, Stop, Następny, włączenie/wyłączenie nadawania, dżingiel teraz – pozycje są nieaktywne tak samo jak odpowiadające im przyciski), „Ustawienia” (Autostart nadawania, Uruchom z Windows, Ciemny motyw oraz skoki do zakładek Dżingle / Dźwięk / Korektor / Stereo / Serwery) i „Pomoc” (O programie). Menu działa też w ciemnym motywie, a skróty z podkreślonymi literami obsługuje się klawiszem Alt,
- **ciemny motyw** – menu „Ustawienia” → „Ciemny motyw” przełącza wygląd na żywo (wybór jest zapamiętywany),
- **O programie** (menu „Pomoc” → „O programie”): wersja, data kompilacji (wpisywana automatycznie przy każdym budowaniu), autor pomysłu i narzędzie, w którym powstał program; wersja jest też na pasku tytułu okna (numer zmieniasz w `RadioBroadcaster.csproj`, pole `<Version>`),
- **tryb bitrate per serwer: CBR albo VBR** (zakładka „Serwery”, pole „Tryb bitrate”): CBR = stały bitrate (96–320 kb/s), VBR = zmienny bitrate o wybranej jakości V0 (najwyższa, MP3 ok. 245 kb/s) … V9 (najniższa, ok. 65 kb/s) wg skali LAME. W logu przy połączeniu widać użyty tryb, a do serwera trafia `ice-bitrate` (CBR) albo `ice-quality` (VBR). Dla AAC tryb VBR jest eksperymentalny (natywny enkoder ffmpeg) – dla radia zalecany jest CBR,
- **kopiowanie utworów między playlistami**: zaznacz utwory i wybierz „Kopiuj do playlisty” w menu podręcznym listy albo „Playlista → Kopiuj zaznaczone do playlisty”; utwory trafiają na koniec wskazanej playlisty (przy włączonym „Bez duplikatów” pomijane są te, które już na niej są),
- **harmonogram** (zakładka „Harmonogram”): zaplanuj odtworzenie pliku na dany dzień i godzinę. Tryb „Po bieżącym utworze” wstawia plik na początek kolejki o wyznaczonej godzinie, „Natychmiast” dodatkowo przerywa bieżący utwór (jak „Następny”). Wpisy mogą być jednorazowe, codzienne albo cotygodniowe; da się je włączać/wyłączać, a zrealizowane lub pominięte usunąć jednym przyciskiem. Wpis gra, gdy w tym czasie działa odtwarzanie (Play); jeśli termin minął, a muzyka nie grała, czeka jeszcze 5 minut i jest pomijany. Plik z harmonogramu przechodzi przez zwykłą kolejkę (przejścia, historia, licznik odtworzeń), a limity odtworzeń go nie dotyczą. Harmonogram jest zapisywany w ustawieniach,
- **podpowiedzi po najechaniu kursorem zawijają się w wiersze** (maks. szerokość ok. 460 px) i są widoczne do 30 s,
- **kodek per serwer: MP3 (LAME), AAC-LC albo FLAC** (zakładka „Serwery”, pole „Kodek”; AAC i FLAC koduje dołączony program `ffmpeg.exe`, patrz „Wymagania”). FLAC to nadawanie bezstratne (Ogg FLAC, `application/ogg`) – pola bitrate/jakości są wtedy ukryte, a w zamian dostępne są **rozdzielczość 16 / 24 bity** i **częstotliwość 44,1 / 48 / 88,2 / 96 / 176,4 / 192 kHz** (MP3 i AAC: 44,1 / 48 kHz). Transfer wynosi ok. 500–1000 kb/s na słuchacza przy 16 bit / 44,1 kHz, a przy 24 bit / 96–192 kHz kilka razy więcej. Tytuł i wykonawca lecą w strumieniu FLAC jako komentarze Vorbis (ARTIST / TITLE): przy zmianie utworu program uruchamia ffmpeg od nowa i dopisuje kolejny logiczny strumień Ogg na tym samym połączeniu (chaining), bo przy Ogg nie działa aktualizacja przez `/admin/metadata`. Silnik miksuje w 16 bitach, więc 24 bity i wysokie częstotliwości to format strumienia (przeliczany osobno dla każdego serwera), a nie dodatkowe szczegóły z nagrań 16-bitowych,
- **playlista jako tabela z pełną siatką** (ciągłe, nieprzerwane linie pionowe i poziome, także na pasku folderu): numer utworu („01”, „02”…), nazwa, czas, **bitrate** (np. „320 kb/s”; w podpowiedzi kodek, średni bitrate i próbkowanie), kodek pliku (MP3 / FLAC / AAC / ALAC / WAV / WMA) i data pliku, z nagłówkiem kolumn,
- **sortowanie wg nazwy** (A → Z / Z → A, każdy folder osobno albo cała playlista) obok sortowania wg daty – menu „Sortuj ▾”, wybór jest też stosowany po dodaniu plików,
- **pasek z nazwą folderu** na playliście – nad pierwszym utworem każdego folderu, z **nazwą folderu i podfolderów** (np. „📁 Rock › 90s”; pełna ścieżka w podpowiedzi),
- **okno**: minimalna wysokość 750 px; program zapamiętuje rozmiar, położenie i stan „zmaksymalizowane” okna (gdy zapisane położenie wypada poza ekranami, np. po odłączeniu monitora, okno startuje na środku),
- **limit odtworzeń utworu** (pod playlistą): „dziennie, max N” (dzień od północy) i/lub „tygodniowo, max N” (tydzień od poniedziałku) – utwór z playlisty, który osiągnął limit, jest pomijany do końca okresu (przy zwykłej i losowej kolejności; w podglądzie „Następny” też). Nie dotyczy utworów z kolejki ani wskazanych dwuklikiem (te się jednak liczą). Gdy wszystkie utwory wyczerpią limit, program go pomija, żeby antena nie zamilkła (komunikat w dzienniku). Liczniki są w `%AppData%\RadioBroadcaster\plays.json` (przeżywają restart), przycisk „Wyzeruj liczniki” zeruje je ręcznie,
- **„Bez duplikatów”** (pod playlistą): nie dodaje ponownie plików, które już są na liście (playlisty i dżingle),
- jeden ciągły strumień MP3 (LAME), AAC albo FLAC – bez przerw i rozłączeń między utworami; **częstotliwość nadawania 44,1 lub 48 kHz** wybierana osobno dla każdego serwera (zakładka „Serwery”, obok bitrate),
- **wiele serwerów nadawania**: zakładka „Serwery” – dodajesz kolejne serwery Icecast (przycisk „＋ Dodaj serwer”, „Duplikuj”), a ten sam strumień idzie jednocześnie na wszystkie zaznaczone. Każdy serwer ma własne połączenie, własny bitrate, nazwę stacji i automatyczne łączenie ponowne – awaria albo wolne łącze jednego nie przerywa nadawania na pozostałe; na liście widać status każdego serwera,
- **dżingle**: co *N* minut i/lub co *N* odtworzonych utworów (dżingiel wchodzi po zakończeniu utworu, nie ucina go),
- **wyrównywanie głośności** (normalizacja LUFS wg BS.1770 + limiter): każdy utwór i dżingiel jest mierzony i dopasowywany do docelowej głośności (domyślnie -16 LUFS, regulowana **suwakiem loudness** w zakładce „Dźwięk”, od -30 do -8 LUFS),
- **korektor 5-pasmowy** (zakładka „Korektor”: 60 Hz, 250 Hz, 1 kHz, 4 kHz, 12 kHz, ±12 dB, zmiany na żywo, dwuklik na suwaku zeruje pasmo),
- **imager / poszerzanie stereo** (zakładka „Stereo”): suwak szerokości obrazu stereo **0–200 %** (0 % = mono, 100 % = bez zmian, dwuklik na suwaku = 100 %), działa na żywo i płynnie, na całym sygnale (utwory, dżingle, odsłuch lokalny); przetwarzanie Mid/Side zmienia tylko część boczną, więc środek miksu (wokal, bas) zostaje na miejscu. Opcja **mono basu** (częstotliwość graniczna 80 / 120 / 160 / 200 Hz, filtr 24 dB/okt.) zostawia niskie tony w środku – lepsza zgodność z mono i czystszy bas przy poszerzaniu. Efekt działa po korektorze, a szczyty podniesione przez poszerzanie łagodzi limiter,
- **uruchamianie z Windows**: menu „Ustawienia” → „Uruchom z Windows” dodaje program do autostartu systemu (wpis w rejestrze bieżącego użytkownika, bez uprawnień administratora; stan jest czytany z rejestru, więc uwzględnia też wyłączenie w Menedżerze zadań, a po przeniesieniu programu do innego folderu wpis sam się poprawia). Razem z „Autostart nadawania” radio rusza samo po włączeniu komputera,
- **przycinanie ciszy** na początku i na końcu utworów (zakładka „Dźwięk”): program z wyprzedzeniem, w tle, szuka pierwszego i ostatniego dźwięku w pliku (**próg dobierany automatycznie dla każdego pliku** – wg poziomu utworu i równego szumu tła na początku/końcu – albo ręcznie w dBFS po wyłączeniu przełącznika „Automatycznie wykrywaj ciszę”; blok uznawany jest za dźwięk wg wartości skutecznej, więc pojedynczy trzask lub szum nie blokuje przycinania) i pomija ciszę ponad ustawiony limit (pole „Ile ciszy usunąć na początku i końcu utworu (s)”: „całą” (domyślnie; zostaje ok. 0,05 s), „nic” albo 0,5–5 s co 0,5 s – usuwana jest tyle ciszy, ile ustawiono, nie więcej, niż jej jest; zostawiany odcinek jest wycinany dokładnie, a cięcie na końcu ma krótkie wyciszenie bez trzasku). Miks (crossfade) i fade out liczą się od ostatniego dźwięku, więc następny utwór wchodzi od razu od pierwszego dźwięku, a nie po ciszy z końca pliku. Cisza w środku utworu nie jest ruszana. Domyślnie wyłączone,
- **osobna opcja przycinania ciszy w dżinglach** („Przycinaj ciszę w dżinglach i na styku z nimi”, domyślnie włączona): dżingle wchodzą bez ciszy na początku i na końcu, a utwór przed dżinglem i po nim jest skracany do ok. 0,05 s ciszy – niezależnie od opcji przycinania ciszy w utworach; kilka najbliższych utworów jest mierzonych (głośność, cisza) w tle z wyprzedzeniem, żeby po krótkim dżinglu nie było ciszy,
- **szybsze wczytywanie playlist**: tagi i czasy utworów są zapamiętywane na dysku (`%AppData%\RadioBroadcaster\tracks.json`, klucz: ścieżka + rozmiar + data pliku), więc kolejne uruchomienia nie otwierają każdego pliku; nowe pliki są czytane równolegle, a istnienie plików sprawdzane w tle, bez blokowania okna,
- **przewijanie utworu**: kliknij albo przeciągnij na pasku postępu pod nazwą utworu – bieżący utwór przeskakuje w wybrane miejsce (z krótkim wyciszeniem w miejscu cięcia, bez trzasku); w podpowiedzi widać czas, do którego przewiniesz. Działa, gdy gra muzyka i utwór ma znaną długość; w trakcie miksu z następnym utworem przewinięcie jest ignorowane,
- **styl przenikania** (zakładka „Dźwięk”): płynne (equal-power) albo **nakładanie bez wyciszania i narastania** – następny utwór (lub dżingiel) wchodzi od razu na pełnej głośności, a poprzedni gra do własnego końca; osobny wariant „tylko z dżinglami” zostawia utwory na płynnym przenikaniu,
- **fade in / fade out** utworów (0,5–10 s, osobno wejście i wyjście; zakładka „Dźwięk”) na przejściach bez miksu: początek utworu narasta od ciszy, koniec wycisza się do ciszy. Opcjonalnie także dla dżingli oraz przy ręcznym pominięciu utworu („Pomiń”). Przy miksowanym przejściu (crossfade) fade nie jest dodatkowo stosowany,
- **miks utworów** (crossfade 0,5–12 s, co 0,5 s, opcjonalnie także z dżinglami) – płynne przejścia bez ciszy między utworami,
- **podsumowania**: pod playlistą widać liczbę plików i łączny czas bieżącej zakładki, a w kolejce – liczbę utworów i łączny czas (także w nagłówku zakładki „Kolejka”),
- **kolejka utworów** (zakładka „Kolejka”): dodajesz utwory z playlisty przyciskiem „➕ Do kolejki” albo prawym przyciskiem myszy (także „jako następny”), grają zaraz po bieżącym, potem playlista wraca tam, gdzie była,
- **automatyczny zapis** playlist (oraz dżingli i kolejki) zaraz po dodaniu plików – przez przycisk, folder albo przeciągnięcie; lista nie ginie po awarii programu (dotąd zapis następował tylko przy zamknięciu i starcie nadawania),
- **wyszukiwarka utworów i folderów** nad playlistami (lista obok pola wybiera zakres: „Utwory i foldery”, „Tylko utwory” albo „Tylko foldery” – wybór jest zapamiętywany; szukanie folderów dopasowuje nazwy folderów i podfolderów, więc wpisanie „rock 90s” pokaże wszystkie utwory z takiego folderu): wpisujesz fragment tytułu, wykonawcy, nazwy pliku albo folderu (kilka słów = utwór musi zawierać każde z nich; wielkość liter i polskie znaki nie mają znaczenia, np. „zolc” znajdzie „Żółć”). Szuka we wszystkich playlistach naraz – lista pokazuje tylko trafienia, a w nagłówkach zakładek widać liczbę trafień. Wyszukiwarka tylko ukrywa wiersze: **nie zmienia tego, co i w jakiej kolejności gra na antenie**. Skróty: Ctrl+F – kursor do pola, Enter / ↓ – przejście do wyników, Esc albo ✕ – wyczyszczenie. Przy włączonym wyszukiwaniu zmiana kolejności (▲▼) jest wyłączona, a „Wyczyść” pyta o potwierdzenie (usunęłoby też ukryte utwory),
- **edycja tagów plików MP3 i FLAC**: przycisk „🏷 Tagi…” (albo prawy przycisk myszy → „Edytuj tagi…”) na playliście, w kolejce i w dżinglach. Pola: tytuł, wykonawca, album, wykonawca albumu, rok, nr utworu, gatunek, komentarz. Można edytować kilka plików naraz (zmieniane są tylko pola, które wpiszesz). Domyślnie data modyfikacji pliku zostaje bez zmian, żeby nie psuć sortowania playlisty po dacie. Tagi można zapisać także w pliku, który właśnie gra na antenie (albo jest przygotowywany do emisji): MP3 i FLAC są dekodowane z kopii w pamięci, więc plik na dysku nie jest zablokowany (większe niż 150 MB pliki są czytane bezpośrednio z dysku i wtedy zapis zajętego pliku się nie powiedzie – program pokaże komunikat); to, co już gra, nie zmienia się w trakcie utworu – nowe tagi obowiązują przy następnym odtworzeniu,
- **historia emisji**: zakładka „Historia” pokazuje, co i kiedy (data + godzina) poszło na antenę; pełny log trafia do `%APPDATA%\RadioBroadcaster\history.csv` (otwiera się w Excelu; plik ma limit **4 MB** – po jego osiągnięciu najstarsze wpisy są automatycznie usuwane),
- shuffle, zapętlanie, dwuklik = zagraj następny, „Następny”, „Zagraj dżingiel teraz”,
- aktualizacja „Now playing” na serwerze (artysta – tytuł z tagów),
- automatyczne łączenie ponowne po zerwaniu połączenia,
- **głośność wyjścia strumienia** – suwak przy przyciskach nadawania (0–100 %, zmiana na żywo, bez trzasków),
- odsłuch lokalny (to, co leci na antenę, słyszysz też w głośnikach),
- ustawienia i playlisty zapisywane w `%APPDATA%\RadioBroadcaster\settings.json` (hasła serwerów szyfrowane DPAPI; ustawienia z wcześniejszych wersji z jednym serwerem są przenoszone automatycznie).

## Budowanie na GitHub

1. Utwórz repozytorium na GitHub i wrzuć całą zawartość tego folderu (razem z `.github/workflows/build.yml`).
2. Każdy push na `main`/`master` uruchamia **GitHub Actions** → w zakładce *Actions* pobierzesz artefakt
   `RadioBroadcaster-win-x64` (zip z gotową aplikacją, nie wymaga instalowania .NET).
3. Wydanie (Release): 
   ```
   git tag v1.0.0
   git push origin v1.0.0
   ```
   Workflow sam utworzy Release z plikiem `RadioBroadcaster-win-x64.zip`.

Lokalnie: `dotnet publish -c Release -r win-x64 --self-contained true -o out`

## Użycie

1. Rozpakuj zip, uruchom `RadioBroadcaster.exe`.
2. Zakładka **Serwery**: host, port, mountpoint (np. `/radio`), użytkownik (`source`), hasło źródła, bitrate.
   - Metoda **PUT** działa na Icecast 2.4+, **SOURCE** na starszych.
   - Kolejny serwer: **＋ Dodaj serwer** (albo **Duplikuj**, np. ten sam serwer z innym mountpointem / bitratem). Pole wyboru przy serwerze decyduje, czy w danej chwili na niego nadajesz.
   - Dwa serwery nie mogą wskazywać tego samego hosta, portu i mountpointu (Icecast przyjmuje jedno źródło na mountpoint) – aplikacja ostrzeże przed startem.
3. Dodaj utwory (przycisk, folder albo przeciągnij pliki na listę). Przyciski utworów (Dodaj pliki / Dodaj folder / Usuń / Wyczyść / ▲ ▼ / Tagi / Do kolejki) są pod listą, a przyciski całej playlisty (Nowa, Zmień nazwę, Usuń playlistę, Ustaw na antenę, Sortuj, M3U) – w kolumnie po prawej. Playlisty to zakładki: grana jest ta oznaczona ▶ –
   przełączysz ją przyciskiem „Ustaw na antenę” (od następnego utworu) albo dwuklikiem na utworze w dowolnej zakładce.
   Przycisk „Sortuj ▾” porządkuje bieżącą playlistę wg daty modyfikacji plików – albo w każdym folderze osobno (foldery zostają w dotychczasowej kolejności), albo całość razem.
4. Zakładka **Dżingle**: dodaj pliki dżingli, zaznacz kiedy mają grać:
   - „co X minut” – dżingiel wchodzi po pierwszym utworze, który skończy się po upływie X minut od poprzedniego dżingla,
   - „co X utworów” – dżingiel po każdych X odtworzonych utworach,
   - oba warunki naraz – wygrywa ten, który nastąpi pierwszy.
   - opcja „Nie przekazuj tagów (ID3) dżingli na serwer” – tytuł dżingla nie trafia do „Now playing” na serwerach; słuchacze nadal widzą opis poprzedniego utworu aż do następnego.
5. **▶ Play** zaczyna odtwarzanie, **📡 Włącz nadawanie** łączy z zaznaczonymi serwerami (to dwa niezależne przyciski – kolejność dowolna; przy włączaniu obu naraz najpierw włącz nadawanie, żeby pierwszy utwór nie zaczął się przed połączeniem). Słuchacze łączą się pod `http://host:port/mountpoint` (każdy serwer ma swój adres).
   Kontrolka **ON AIR** świeci, gdy połączony jest choć jeden serwer; gdy część serwerów jest rozłączona, status pokazuje np. „Na antenie (1/2 serwerów)”.
   Aby zmienić ustawienia jednego serwera bez przerywania muzyki, odznacz go na liście w zakładce „Serwery”, zmień dane i zaznacz z powrotem – pozostałe serwery nadają przez ten czas bez przerwy.

## Wymagania / ograniczenia

- Windows 10/11 x64 (dekodowanie FLAC/MP3 przez Media Foundation – wersje „N” Windows wymagają Media Feature Pack).
- Serwer: Icecast 2.x (Shoutcast nie jest obsługiwany).
- Kodeki AAC (AAC-LC, ADTS, `audio/aac`) i FLAC (Ogg FLAC, `application/ogg`) wymagają `ffmpeg.exe` – wydania z GitHub Actions mają go w zipie obok `RadioBroadcaster.exe`; przy budowaniu lokalnym wrzuć `ffmpeg.exe` do folderu programu (albo do PATH). Bez niego serwer z AAC/FLAC nie nadaje (komunikat w dzienniku), serwery z MP3 działają normalnie.
- Strumień wyjściowy: MP3, AAC albo FLAC (bezstratny), 44,1 lub 48 kHz stereo (wybór per serwer w zakładce „Serwery”), CBR (96 / 128 / 160 / 192 / 224 / 256 / 320 kbps) albo VBR (jakość V0–V9). Przy VBR transfer zmienia się z muzyką – dla łącza o stałej przepustowości lepszy jest CBR.
- Ustawienia serwera (host, mountpoint, bitrate, kodek, próbkowanie…) zmienia się, gdy ten serwer jest wyłączony (odznaczony) – nie trzeba zatrzymywać odtwarzania ani pozostałych serwerów. Częstotliwość pracy silnika (44,1 / 48 kHz) jest wybierana przy jego uruchomieniu (według serwerów zaznaczonych w tym momencie); serwer włączony później o innej częstotliwości dostaje strumień przeliczony (resampling).
- Przy włączonym nadawaniu, gdy żaden serwer nie jest połączony, kolejny utwór nie startuje – antena czeka na pierwsze połączenie. Utwór, który już gra, gra do końca. Przy wyłączonym nadawaniu (albo bez włączonych serwerów) muzyka gra bez czekania.
- Play bez nadawania i bez zaznaczonego „Odsłuchu lokalnego” nic nie wydaje z głośników – program zapisze o tym wpis w dzienniku.
- Każdy serwer jest kodowany osobno (osobny enkoder LAME), więc więcej serwerów = nieco więcej pracy procesora.
- Silnik gra w 48 kHz, gdy choć jeden włączony serwer nadaje w 48 kHz (inaczej w 44,1 kHz); serwery o innej częstotliwości dostają strumień przeliczony (resampling) – dla najlepszej jakości ustaw wszystkim tę samą.
- Opóźnienie przycisku „Następny” ok. 1 s (bufor czasu rzeczywistego).
- Kodowanie MP3 używa biblioteki LAME (LGPL) w pakiecie NAudio.Lame.

## Pomysły na rozbudowę

normalizacja głośności (ReplayGain), harmonogram godzinowy, Opus / HE-AAC, Shoutcast v1/v2, tryb działania w tle (tray).

## Język interfejsu

Menu **Ustawienia → Język / Language** przełącza interfejs między polskim a angielskim; wybór jest zapamiętywany (domyślnie według języka systemu). Teksty w programie są polskie, a angielskie wersje leżą w `LocEn.cs` (klucz = polski tekst; wpisy z `{0}`, `{1}` to szablony dla tekstów z liczbami i nazwami). Brak wpisu = tekst zostaje po polsku. Aby dodać nowy tekst lub język, wystarczy dopisać wpis do słownika (`Loc.cs` tłumaczy statyczne teksty okna, dzienniki i komunikaty).
