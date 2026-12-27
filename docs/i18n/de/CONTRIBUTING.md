## Richtlinien für Beiträge zu Beutl

[English](../../../CONTRIBUTING.md) / [日本語](../ja-JP/CONTRIBUTING.md) / [简体中文](../zh-CN/CONTRIBUTING.md) / [한국어](../ko-KR/CONTRIBUTING.md) / [Español](../es/CONTRIBUTING.md) / __Deutsch__ / [Français](../fr/CONTRIBUTING.md) / [Italiano](../it/CONTRIBUTING.md) / [Polski](../pl/CONTRIBUTING.md) / [Português (Brasil)](../pt-BR/CONTRIBUTING.md) / [Русский](../ru/CONTRIBUTING.md) / [Türkçe](../tr/CONTRIBUTING.md) / [Tiếng Việt](../vi/CONTRIBUTING.md)

Vielen Dank für Ihr Interesse an einem Beitrag! Diese Anleitung beschreibt, wie
Sie einen lokalen Build einrichten, wie Sie Ihre Änderungen testen und
formatieren und welche Konventionen wir befolgen.

### Voraussetzungen

- **.NET SDK** – In [`global.json`](../../../global.json) ist Version `11.0.100`
  oder neuer festgelegt (`rollForward: latestFeature`). Installieren Sie das
  passende SDK, damit der Build dieselbe Version verwendet wie die CI.
- **Git** mit der Möglichkeit, einen Feature-Branch zu pushen.
- **Node.js 24** oder neuer mit **pnpm** oder **npm** im `PATH`, um die
  Anwendung zu bauen (siehe [Laufzeit für externe Agenten](../../development/external-agents.md)).
- FFmpeg ist **keine** Voraussetzung für den Build: Es läuft als separater
  Prozess `Beutl.FFmpegWorker`, der über IPC angesprochen wird, und wird zur
  Laufzeit installiert.

Beutl hat zwei Zielframeworks, `net11.0` und `net11.0-windows`. Ziele nur für
Windows werden unter Windows gebaut; verwenden Sie unter Linux/macOS `-f net11.0`,
wenn ein einzelnes Framework benötigt wird.

### Build / Test / Formatierung

```bash
dotnet build Beutl.slnx                                            # build
dotnet test Beutl.slnx -f net11.0 --settings coverlet.runsettings  # test
dotnet run build/format.cs                                         # format
./build.sh <Target>                                                # Nuke (same as CI)
```

`dotnet run build/format.cs` wird in der CI erzwungen ([Format check](../../../.github/workflows/format-check.yml)),
führen Sie es daher vor dem Pushen aus.

### Ausführen / Debuggen

Der Einstiegspunkt der Anwendung ist das Projekt `src/Beutl`. Starten Sie es mit
`./build.sh dev` (`.\build.ps1 dev` unter Windows), das das Zielframework für die
aktuelle Plattform auswählt, oder mit
`dotnet run --project src/Beutl -f net11.0` (`-f net11.0-windows` unter Windows).
Sie können es auch in Ihrer IDE als Startprojekt festlegen.

### Pull Request

Um doppelte Arbeit zu vermeiden, die möglicherweise bereits im Gange ist, wird
empfohlen, vor dem Einreichen eines PRs ein Issue zu eröffnen. Bei kleinen
Änderungen ist ein Issue unter Umständen nicht nötig.

Um den Verlauf sauber zu halten, **vergessen Sie nicht, zu rebasen und einen
Force-Push durchzuführen.**

Die PR-Vorlage fragt nach einer Beschreibung, den betroffenen Bereichen, einem
Testplan und etwaigen inkompatiblen Änderungen – bitte füllen Sie sie aus. Einige
Regeln, die CI und Reviewer durchsetzen:

- **Neue Logik wird mit einem NUnit-Test geliefert** unter `tests/` (z. B.
  `tests/Beutl.UnitTests/`, `tests/SourceGeneratorTest/`).
- **Neues XAML verwendet kompilierte Bindungen** (`x:CompileBindings="True"` +
  `x:DataType`).
- **Überschreiten Sie nicht die Grenze zwischen GPL und MIT**: MIT-Projekte dürfen
  keine `ProjectReference` auf `Beutl.FFmpegWorker` haben; sie erreichen es nur
  über IPC.
- **Geben Sie an, wenn bestehende Dateien anders aussehen oder klingen.** Eine
  solche Änderung ist erlaubt; beschreiben Sie sie unter den inkompatiblen
  Änderungen der Vorlage, damit die Versionshinweise sie erwähnen.

Die vollständigen Anforderungen an Build, Tests, Abdeckung und Architektur sind in
den [Qualitätskriterien der Entwicklung](../../development/quality-gates.md)
aufgeführt. Änderungen am Packaging, die den FFmpeg-Worker einschließen, müssen
außerdem den [Anforderungen an die GPL/MIT-Verteilung](../../development/gpl-mit-boundary.md)
folgen.

### Design der öffentlichen API

Bevorzugen Sie ein eindeutig besseres Design, statt eine unglückliche API
standardmäßig beizubehalten. Halten Sie öffentliche Abstraktionen orthogonal und
bevorzugen Sie Schnittstellen, virtuelle Hooks und zusammensetzbare Primitive, mit
denen Plugin-Autoren Anwendungsfälle außerhalb der aktuellen Anwendung unterstützen
können.

Fügen Sie keine `[Obsolete]`-Shims, doppelten `V2`-Typen, Legacy-Parameter oder
Kompatibilitäts-Wrapper hinzu, nur um zu vermeiden, dass Aufrufstellen angepasst
werden müssen. Passen Sie Aufrufstellen im Repository in derselben Änderung an.
Ein veröffentlichter Erweiterungsvertrag darf nur dann eine Auslauffrist
verwenden, wenn die Maintainer dies ausdrücklich entscheiden und der PR das
Entfernungsziel dokumentiert. Wenn der Zielkonflikt nicht offensichtlich ist,
erläutern Sie ihn im PR, statt stillschweigend entweder Kompatibilität oder eine
umfassende Neufassung zu wählen.

Ein zu einer öffentlichen Schnittstelle hinzugefügtes Member ist abstrakt, ohne
Standardimplementierung: Passen Sie die Implementierungen im Repository in
derselben Änderung an. `PackageApiChecker` meldet beim Laden eine für eine andere
Beutl-Version gebaute Erweiterung, der das Member fehlt.
Übergeben Sie Host-Dienste wie Decoder und Schriftarten als erforderliche
Parameter, niemals als optionale. Wenn eine Methode einen Dienst zu benötigen
beginnt, ändern Sie ihre Signatur, statt eine Form beizubehalten, die ohne den
Dienst läuft.

### Wohin neuer Code gehört

- **`Beutl.Editor`**: Bearbeitungslogik ohne Oberfläche, die ein Headless-Host
  oder ein Test ohne die Shell verwenden kann. Sie wird mit dem Erweiterungs-SDK
  ausgeliefert, daher sind ihre öffentlichen Typen öffentliche API. Ihre einzige
  Art von View-Model ist die Avalonia-freie Basis der Eigenschaftseditoren
  (`PropertyEditors/`), von der Erweiterungen ableiten.
- **`Beutl.Editor.Components`**: Werkzeug-Tabs, Editoransichten und ihre
  View-Models. Das SDK enthält sie nicht.
- **`Beutl`** (die App): Zusammensetzung der oben genannten Teile und was nur die
  App verwendet.

Werkzeug-Tabs und Editoren fragen bei `IEditorContext` nach Capability-Schnittstellen,
etwa `IHistoryNavigator`, statt `EditViewModel` zu verwenden. `EditViewModel`
registriert sie in seiner Service-Registry (`EditViewModel.Services.cs`). Fügen
Sie eine neue Capability zunächst als `internal` hinzu; eine öffentliche in
`Beutl.Editor` wird zur SDK-API.

Wenn Sie einen Typ verschieben, dessen Name gespeichert wird, etwa eine Erweiterung
oder einen serialisierten Typ, fügen Sie `[FormerPersistedName]` mit seinem alten
Namen hinzu, damit gespeicherte Layouts, Einstellungen und Dateien ihn weiterhin
laden.

### Umfang der Änderung und Branch-Sicherheit

Beheben Sie Fehler und Regressionen, die zur angegebenen Änderung gehören. Wenn
Arbeit tatsächlich getrennt ist oder durch Informationen blockiert wird, die nur
ein Maintainer liefern kann, beschreiben Sie diese Grenze ausdrücklich, statt ein
undokumentiertes TODO zu hinterlassen.

Ändern Sie bestehende Dateien unter `.github/workflows/` nicht ohne ausdrückliche
Genehmigung eines Maintainers. Pushen Sie niemals mit Force auf `main` oder
`master`; verwenden Sie einen Feature-Branch.

### Commit-Nachrichten

Wir folgen [Conventional Commits](https://www.conventionalcommits.org/):

- `fix:` – Fehlerbehebung
- `feat:` – neue Funktion
- `refactor:` – Refactoring, das das Verhalten erhält
- `docs:` – Dokumentation

Inkompatible Änderungen verwenden einen Betreff mit `feat!:` / `refactor!:` und
eine Fußzeile `BREAKING CHANGE:`, die die Migration beschreibt.

### Code-Richtlinien

Wir verwenden den [.NET Coding Style](https://github.com/dotnet/runtime/blob/main/docs/coding-guidelines/coding-style.md).

**UI-Implementierung**
- Wenn der Ereignishandler eines UserControls komplex wird, lagern Sie ihn in ein Behavior aus oder teilen Sie die Datei mit `partial` auf.

XAML-Dateien
- Verwenden Sie vier Leerzeichen zur Einrückung.
- Wenn Sie einem Steuerelement Eigenschaften hinzufügen, setzen Sie die erste Eigenschaft in dieselbe Zeile wie das Element und richten Sie alle weiteren Eigenschaften in eigenen Zeilen an der ersten Eigenschaft aus.
- Wenn Sie `Binding` verwenden, nutzen Sie [kompilierte Bindungen](https://docs.avaloniaui.net/docs/data-binding/compiled-bindings).
```xaml
<UserControl x:CompileBindings="True"
             x:DataType="viewModel:MyViewModel">
    <TextBox Foreground="White"
             MaxWidth="240"
             Text="{Binding Text.Value}" />
</UserControl>
```

### Weitere Dokumentation

- Die [Anleitung zur Projektstruktur](../../development/project-structure.md)
  beschreibt die Zuständigkeiten der Module und die Abhängigkeitsgrenzen.
- Die [Gestaltungsregeln für die Oberfläche](../../development/ui-design.md) und die
  [Textkonventionen der Oberfläche](../../development/ui-text-conventions.md) gelten
  für jede Änderung an der Benutzeroberfläche.
- Die [Anleitungen für Erweiterungsautoren](../../extension-authoring/README.md)
  behandeln Rendering, Werkzeug-Tabs, MCP-Werkzeuge und Migrationen bei
  inkompatiblen Änderungen. Lesen Sie die passende Anleitung, bevor Sie eine
  Erweiterung implementieren oder aktualisieren.
- Das Packaging von Materialien oder Objektvorlagen für den Store wird unter
  [Datenpakete](../../data-packages.md) beschrieben.
