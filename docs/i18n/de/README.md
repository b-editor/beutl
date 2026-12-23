# 🎬 Beutl

[English](../../../README.md) / [日本語](../ja-JP/README.md) / [简体中文](../zh-CN/README.md) / [한국어](../ko-KR/README.md) / [Español](../es/README.md) / __Deutsch__ / [Français](../fr/README.md) / [Italiano](../it/README.md) / [Polski](../pl/README.md) / [Português (Brasil)](../pt-BR/README.md) / [Русский](../ru/README.md) / [Türkçe](../tr/README.md) / [Tiếng Việt](../vi/README.md)

![](https://img.shields.io/github/issues/b-editor/beutl)
![](https://img.shields.io/github/forks/b-editor/beutl)
![](https://img.shields.io/github/stars/b-editor/beutl)
![](https://img.shields.io/github/license/b-editor/beutl)
![](https://img.shields.io/github/downloads/b-editor/beutl/total)
![](https://img.shields.io/github/v/release/b-editor/beutl)
![](https://img.shields.io/github/repo-size/b-editor/beutl)
[![Daily build](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml/badge.svg)](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml)
[![Discord](https://img.shields.io/discord/868076100511760385.svg?label=&logo=discord&logoColor=ffffff&color=7389D8&labelColor=6A7EC2)](https://discord.gg/Bm3pnVc928)

**Gestalten. Animieren. Zu Ihrem Werk machen.**

Beutl (ausgesprochen /bjútəl/) ist eine freie und quelloffene Software zum Schneiden und Compositing von Videos für **Windows, macOS und Linux**. Bringen Sie Video, Formen, Text und Audio mit Keyframes, Knotengraphen, Effekten und Shadern zusammen.

[Download](https://beutl.beditor.net/en#download) · [Website](https://beutl.beditor.net/en) · [Dokumentation](https://docs.beutl.beditor.net) · [Erweiterungen](https://beutl.beditor.net/en/store)

https://github.com/user-attachments/assets/fb259985-06c1-48a4-8e35-baf43ec21ea9

_Der Beutl-Editor: Eine vorbereitete Typografie-Animation wird mit einer Beschneidungs-Einblendung, Keyframes, symmetrischen Spline-Griffen, einem Zoom mit Easing und Textausrichtung verfeinert, anschließend wird das fertige Ergebnis abgespielt._

## 📖 Funktionen

![Beutl-Editor mit der Vorschau einer Typografie-Animation und ihrer Zeitleiste mit mehreren Ebenen](../../../assets/screenshots/screenshot-light-dark.png)

_Eine Typografie-Animation in Beutl. Das Bild stammt aus einer Entwicklungsversion._

### Zeitleiste & Compositing

Ordnen Sie Video, Formen, Text und Audio als getrennte Ebenen auf der Zeitleiste an. Verschachteln Sie Szenen, um komplexe Kompositionen übersichtlich zu halten, und experimentieren Sie mit zerstörungsfreier Bearbeitung und Rückgängig-Funktion.

### Knotengraphen

Verbinden Sie Formen, Effekte, Zufallswerte und Schalter, um prozedurale Visuals zu erstellen. Ändern Sie einen Wert und lassen Sie die verbundenen Knoten die Änderung durch Ihre gesamte Komposition tragen.

### Keyframes & Easing

Animieren Sie einzelne Objekte, von Ein- und Ausblendungen und Verschiebungen bis hin zu kinetischer Typografie. Gestalten Sie das Timing mit Easing-Funktionen wie Back, Bounce und Elastic oder feilen Sie mit Spline-Kurven an der Bewegung.

### Effekte, Shader & Skripte

Stapeln Sie integrierte Effekte wie Weichzeichner, Schatten, LUTs, Chroma-Key, Pixel Sorting und Verschiebungsmaps. Schreiben Sie SKSL- oder GLSL-Shader und C#-Skripte, wenn Sie einen eigenen Effekt benötigen.

### Audio & Visualisierungen

Mischen Sie Musik und Soundeffekte mit EQ, Kompressor, Limiter und Delay. Verwandeln Sie Audio mit Visualisierungen für Wellenform, Spektrum und Spektrogramm in Bilder.

### Text & Typografie

Gestalten Sie Text mit Tags für Schriftstärke, Kursivschrift, Größe, Farbe und Zeichenabstand. Erstellen Sie Untertitel und Einblendungen oder teilen Sie Text in einzelne Zeichen auf und animieren Sie diese mit Keyframes.

### GPU-Rendering & Export

Nutzen Sie GPU-Rendering auf Vulkan-Basis, mit MoltenVK unter macOS und einem Software-Fallback, wenn keine GPU verfügbar ist. Arbeiten Sie mit verkleinerten Vorschauen und exportieren Sie anschließend mit Supersampling. Zu den unterstützten Ausgabeformaten gehören MP4, MOV, MKV und WebM.

### Weitere kreative Werkzeuge

- **Formen und Pinsel:** Bézierkurven, Bögen, Verläufe sowie Bild-, Kachel- und Rauschpinsel.
- **Partikel:** Emitter für Effekte wie Feuer, Rauch und Funkeln.
- **Color Grading:** Tonwertkurven, `.cube`-LUTs und HDR- bzw. Wide-Gamut-Farbverwaltung.
- **Ausdrücke:** Eigenschaften verknüpfen und Parameter aus anderen Werten berechnen.
- **3D-Szenen:** 2D-Kompositionen mit Kameras, Beleuchtung, Meshes und PBR-Materialien kombinieren.

### KI-Agenten

Ein KI-Agent kann in dem Projekt, das Sie geöffnet haben, einen Schnitt aufbauen, während Sie zuschauen. Alles, was er erstellt, landet als gewöhnliche Ebenen, Keyframes und Effekte auf der Zeitleiste, sodass Sie jederzeit übernehmen und weitermachen können. Seine Änderungen und Ihre teilen sich einen gemeinsamen Rückgängig-Verlauf.

https://github.com/user-attachments/assets/ba4720a7-014f-4b61-9cfd-6c88c66a425c

_Der Agent-Tab von Beutl spielt aufgezeichnete Änderungen eines Agenten im Zeitraffer ab. Der Agent behebt einen Mangel, den er in seinem eigenen Render gefunden hat, danach wird dasselbe Projekt von Hand verfeinert._

Um einen Agenten außerhalb des Agent-Tabs zu verwenden, wählen Sie **Install** neben Ihrem Client unter **Settings → AI Agents → External agents**, um `beutl-agent` zu registrieren. Ist Ihr Client dort nicht aufgeführt, verwenden Sie **Choose where to install**. Bei manchen Clients, etwa OpenCode, kann Beutl den Server nicht registrieren: Tragen Sie ihn in den Einstellungen des Clients selbst ein, mit dem unter **Choose where to install → Advanced** angezeigten Befehl. Clients, die Skills über MCP unterstützen, entdecken die mitgelieferten Skills über diese Verbindung. Das Werkzeug `get_started` liefert die Ressourcen-URIs, und die Option **Skills** installiert lokale Kopien. [MCP Skills extension](https://github.com/modelcontextprotocol/ext-skills)

### Erweiterungen

Fügen Sie Effekte, Objekte, Codecs und Benutzeroberfläche über den [Erweiterungs-Store](https://beutl.beditor.net/en/store) hinzu. Sie können auch eigene Erweiterungen entwickeln und veröffentlichen.

### Versionskontrolle

Zeichnen Sie den Bearbeitungsverlauf eines Projekts mit Git auf, stellen Sie frühere Versionen wieder her, erstellen Sie experimentelle Branches und sichern Sie Ihre Arbeit direkt aus Beutl heraus in einem Remote-Repository.

## 📥 Installation

Wählen Sie auf der [Website](https://beutl.beditor.net/en#download) den Download für Ihr Betriebssystem und folgen Sie dann der [Installationsanleitung](https://docs.beutl.beditor.net/get-started/install). Versionshinweise und frühere Versionen finden Sie auf [GitHub Releases](https://github.com/b-editor/beutl/releases).

## Entwicklung

Starten Sie die Anwendung aus dem Stammverzeichnis des Repositorys mit den mitgelieferten Skripten, die das globale Nuke-Werkzeug nicht benötigen.

macOS/Linux:

```sh
./build.sh dev
```

Windows (PowerShell):

```powershell
.\build.ps1 dev
```

Dadurch wird `src/Beutl` in der Debug-Konfiguration ausgeführt, wobei unter Windows automatisch `net11.0-windows` und unter macOS/Linux `net11.0` gewählt wird. Wenn das globale Nuke-Werkzeug bereits installiert ist, können Sie auch `nuke dev` verwenden.

[Quellcode der alten Version (BEditor)](https://github.com/b-editor/beutl/tree/old/develop)

## Lizenz

Dieses Projekt steht unter der **MIT-Lizenz** ([LICENSE](https://github.com/b-editor/beutl/blob/main/LICENSE)).

**Beutl.FFmpegWorker** ist eine separate ausführbare Datei, die mit dem GPL-lizenzierten FFmpeg gelinkt ist und unter der **GNU General Public License v3** ([LICENSE.GPL](https://github.com/b-editor/beutl/blob/main/LICENSE.GPL)) vertrieben wird. Sie läuft als eigenständiger Prozess und kommuniziert über IPC mit der Hauptanwendung, sodass die GPL nicht für den Rest der Codebasis gilt.

## Unterstützer

- ozero
- [darthaunty1](https://www.patreon.com/user/creators?u=89848438)
- [calloc134](https://github.com/calloc134)
- [Bony_Chops](https://github.com/BonyChops)
- [Hayashi Tomonari](https://www.patreon.com/user/creators?u=62872137)
