## Wytyczne dotyczące współtworzenia Beutl

[English](../../../CONTRIBUTING.md) / [日本語](../ja-JP/CONTRIBUTING.md) / [简体中文](../zh-CN/CONTRIBUTING.md) / [한국어](../ko-KR/CONTRIBUTING.md) / [Español](../es/CONTRIBUTING.md) / [Deutsch](../de/CONTRIBUTING.md) / [Français](../fr/CONTRIBUTING.md) / [Italiano](../it/CONTRIBUTING.md) / __Polski__ / [Português (Brasil)](../pt-BR/CONTRIBUTING.md) / [Русский](../ru/CONTRIBUTING.md) / [Türkçe](../tr/CONTRIBUTING.md) / [Tiếng Việt](../vi/CONTRIBUTING.md)

Dziękujemy za zainteresowanie współtworzeniem! Ten przewodnik opisuje, jak
przygotować lokalną kompilację, jak testować i formatować zmiany oraz jakich
konwencji przestrzegamy.

### Wymagania wstępne

- **.NET SDK** — wersja `11.0.100` lub nowsza jest przypięta w
  [`global.json`](../../../global.json) (`rollForward: latestFeature`). Zainstaluj
  odpowiedni SDK, aby kompilacja korzystała z tej samej wersji co CI.
- **Git** z możliwością wypchnięcia gałęzi funkcji.
- **Node.js 24** lub nowszy oraz **pnpm** lub **npm** w zmiennej `PATH` do
  zbudowania aplikacji (zobacz [środowisko uruchomieniowe zewnętrznych agentów](../../development/external-agents.md)).
- FFmpeg **nie** jest wymaganiem do kompilacji: działa jako osobny proces
  `Beutl.FFmpegWorker`, z którym komunikacja odbywa się przez IPC, i jest
  instalowany w czasie działania.

Beutl ma dwa cele platformowe: `net11.0` i `net11.0-windows`. Cele tylko dla
systemu Windows kompilują się w systemie Windows; w systemach Linux/macOS użyj
`-f net11.0` tam, gdzie potrzebna jest jedna platforma docelowa.

### Kompilacja / testy / formatowanie

```bash
dotnet build Beutl.slnx                                            # build
dotnet test Beutl.slnx -f net11.0 --settings coverlet.runsettings  # test
dotnet run build/format.cs                                         # format
./build.sh <Target>                                                # Nuke (same as CI)
```

`dotnet run build/format.cs` jest wymuszany w CI ([Format check](../../../.github/workflows/format-check.yml)),
więc uruchom go przed wypchnięciem zmian.

### Uruchamianie / debugowanie

Punktem wejścia aplikacji jest projekt `src/Beutl`. Uruchom go poleceniem
`./build.sh dev` (`.\build.ps1 dev` w systemie Windows), które wybiera platformę
docelową dla bieżącego systemu, lub poleceniem
`dotnet run --project src/Beutl -f net11.0` (`-f net11.0-windows` w systemie Windows).
Możesz też ustawić go jako projekt startowy w swoim IDE.

### Pull request

Aby uniknąć dublowania pracy, która może być już w toku, zalecamy otwarcie
zgłoszenia (issue) przed wysłaniem PR. Jeśli zmiany są drobne, zgłoszenie może
nie być potrzebne.

Aby historia pozostała czytelna, **nie zapomnij o rebase i force push.**

Szablon PR wymaga opisu, dotkniętych obszarów, planu testów oraz ewentualnych
zmian niezgodnych wstecz — wypełnij go. Kilka zasad egzekwowanych przez CI i
recenzentów:

- **Nowa logika jest dostarczana z testem NUnit** w `tests/` (np.
  `tests/Beutl.UnitTests/`, `tests/SourceGeneratorTest/`).
- **Nowy XAML używa powiązań skompilowanych** (`x:CompileBindings="True"` +
  `x:DataType`).
- **Nie przekraczaj granicy GPL/MIT**: projekty MIT nie mogą mieć
  `ProjectReference` do `Beutl.FFmpegWorker`; komunikuj się z nim tylko przez IPC.
- **Zaznacz, gdy istniejące pliki wyglądają lub brzmią inaczej.** Taka zmiana
  jest dozwolona; opisz ją w sekcji szablonu dotyczącej zmian niezgodnych wstecz,
  aby informacje o wydaniu ją uwzględniły.

Pełne wymagania dotyczące kompilacji, testów, pokrycia i architektury są
wymienione w [bramkach jakości rozwoju](../../development/quality-gates.md).
Zmiany w pakowaniu, które obejmują proces roboczy FFmpeg, muszą także spełniać
[wymagania dystrybucji GPL/MIT](../../development/gpl-mit-boundary.md).

### Projektowanie publicznego API

Wybieraj wyraźnie lepszy projekt zamiast domyślnego zachowywania niewygodnego
API. Utrzymuj publiczne abstrakcje ortogonalne i preferuj interfejsy, wirtualne
punkty zaczepienia oraz składane prymitywy, które pozwalają autorom wtyczek
obsłużyć przypadki użycia wykraczające poza bieżącą aplikację.

Nie dodawaj nakładek `[Obsolete]`, zduplikowanych typów `V2`, starszych
parametrów ani opakowań zgodności tylko po to, aby uniknąć aktualizowania
miejsc wywołań. Zaktualizuj miejsca wywołań w repozytorium w tej samej zmianie.
Opublikowany kontrakt rozszerzalności może używać okresu wycofywania tylko wtedy,
gdy opiekunowie wyraźnie go wybiorą, a PR dokumentuje docelowy termin usunięcia.
Gdy kompromis nie jest oczywisty, wyjaśnij go w PR, zamiast po cichu wybierać
zgodność lub gruntowne przepisanie.

Składowa dodana do interfejsu publicznego jest abstrakcyjna, bez domyślnej
implementacji: zaktualizuj implementacje w repozytorium w tej samej zmianie.
`PackageApiChecker` zgłasza podczas wczytywania rozszerzenie zbudowane dla innej
wersji Beutl, w którym brakuje tej składowej.
Usługi hosta, takie jak dekodery i czcionki, przekazuj jako parametry wymagane,
nigdy opcjonalne. Gdy metoda zaczyna potrzebować usługi, zmień jej sygnaturę,
zamiast zachowywać postać działającą bez tej usługi.

### Gdzie trafia nowy kod

- **`Beutl.Editor`**: logika edycji bez interfejsu użytkownika, z której może
  korzystać host bez interfejsu (headless) lub test bez powłoki. Jest dostarczany
  w SDK rozszerzeń, więc jego typy publiczne są publicznym API. Jedynym rodzajem
  modelu widoku (view model) jest tu niezależna od Avalonia baza edytorów
  właściwości (`PropertyEditors/`), po której dziedziczą rozszerzenia.
- **`Beutl.Editor.Components`**: karty narzędzi, widoki edytora i ich modele
  widoku. SDK go nie zawiera.
- **`Beutl`** (aplikacja): złożenie powyższych elementów oraz to, czego używa
  tylko aplikacja.

Karty narzędzi i edytory pytają `IEditorContext` o interfejsy możliwości, takie
jak `IHistoryNavigator`, zamiast korzystać z `EditViewModel`. `EditViewModel`
rejestruje je w swoim rejestrze usług (`EditViewModel.Services.cs`). Nową
możliwość dodawaj najpierw jako `internal`; publiczna w `Beutl.Editor` staje się
częścią API SDK.

Gdy przenosisz typ, którego nazwa jest zapisywana, taki jak rozszerzenie lub typ
serializowany, dodaj `[FormerPersistedName]` z jego starą nazwą, aby zapisane
układy, ustawienia i pliki nadal go wczytywały.

### Zakres zmiany i bezpieczeństwo gałęzi

Dokończ defekty i regresje, które należą do deklarowanej zmiany. Jeśli praca jest
naprawdę odrębna lub zablokowana informacjami, które może dostarczyć tylko
opiekun, opisz tę granicę wprost, zamiast zostawiać nieudokumentowany TODO.

Nie zmieniaj istniejących plików w `.github/workflows/` bez wyraźnej zgody
opiekuna. Nigdy nie wykonuj force push do `main` ani `master`; używaj gałęzi
funkcji.

### Komunikaty commitów

Stosujemy [Conventional Commits](https://www.conventionalcommits.org/):

- `fix:` — poprawka błędu
- `feat:` — nowa funkcja
- `refactor:` — refaktoryzacja zachowująca działanie
- `docs:` — dokumentacja

Zmiany niezgodne wstecz używają tematu `feat!:` / `refactor!:` i stopki
`BREAKING CHANGE:` opisującej migrację.

### Wytyczne dotyczące kodu

Stosujemy [.NET Coding Style](https://github.com/dotnet/runtime/blob/main/docs/coding-guidelines/coding-style.md).

**Implementacja interfejsu użytkownika**
- Jeśli procedura obsługi zdarzeń UserControl staje się złożona, wydziel ją do Behavior lub podziel plik za pomocą `partial`.

Pliki XAML
- Używaj czterech spacji do wcięć.
- Dodając właściwości do kontrolki, umieść pierwszą właściwość w tym samym wierszu co element, a wszystkie kolejne wyrównaj w osobnych wierszach do pierwszej.
- Używając `Binding`, stosuj [powiązania skompilowane](https://docs.avaloniaui.net/docs/data-binding/compiled-bindings).
```xaml
<UserControl x:CompileBindings="True"
             x:DataType="viewModel:MyViewModel">
    <TextBox Foreground="White"
             MaxWidth="240"
             Text="{Binding Text.Value}" />
</UserControl>
```

### Dalsza dokumentacja

- [Przewodnik po strukturze projektu](../../development/project-structure.md)
  opisuje odpowiedzialności modułów i granice zależności.
- [Zasady projektowania interfejsu](../../development/ui-design.md) i
  [konwencje tekstów interfejsu](../../development/ui-text-conventions.md) dotyczą
  każdej zmiany w interfejsie użytkownika.
- [Przewodniki dla autorów rozszerzeń](../../extension-authoring/README.md)
  obejmują renderowanie, karty narzędzi, narzędzia MCP i migracje przy zmianach
  niezgodnych wstecz. Przeczytaj odpowiedni przewodnik przed implementacją lub
  aktualizacją rozszerzenia.
- Pakowanie materiałów lub szablonów obiektów dla sklepu jest opisane w
  [pakietach danych](../../data-packages.md).
