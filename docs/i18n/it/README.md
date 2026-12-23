# 🎬 Beutl

[English](../../../README.md) / [日本語](../ja-JP/README.md) / [简体中文](../zh-CN/README.md) / [한국어](../ko-KR/README.md) / [Español](../es/README.md) / [Deutsch](../de/README.md) / [Français](../fr/README.md) / __Italiano__ / [Polski](../pl/README.md) / [Português (Brasil)](../pt-BR/README.md) / [Русский](../ru/README.md) / [Türkçe](../tr/README.md) / [Tiếng Việt](../vi/README.md)

![](https://img.shields.io/github/issues/b-editor/beutl)
![](https://img.shields.io/github/forks/b-editor/beutl)
![](https://img.shields.io/github/stars/b-editor/beutl)
![](https://img.shields.io/github/license/b-editor/beutl)
![](https://img.shields.io/github/downloads/b-editor/beutl/total)
![](https://img.shields.io/github/v/release/b-editor/beutl)
![](https://img.shields.io/github/repo-size/b-editor/beutl)
[![Daily build](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml/badge.svg)](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml)
[![Discord](https://img.shields.io/discord/868076100511760385.svg?label=&logo=discord&logoColor=ffffff&color=7389D8&labelColor=6A7EC2)](https://discord.gg/Bm3pnVc928)

**Crea. Anima. Rendilo tuo.**

Beutl (si pronuncia /bjútəl/) è un software libero e open source per il montaggio video e la composizione per **Windows, macOS e Linux**. Riunisce video, forme, testo e audio con fotogrammi chiave, grafi di nodi, effetti e shader.

[Download](https://beutl.beditor.net/en#download) · [Sito web](https://beutl.beditor.net/en) · [Documentazione](https://docs.beutl.beditor.net) · [Estensioni](https://beutl.beditor.net/en/store)

https://github.com/user-attachments/assets/fb259985-06c1-48a4-8e35-baf43ec21ea9

_L'editor di Beutl: rifinitura di un'animazione tipografica già pronta con una rivelazione tramite ritaglio, fotogrammi chiave, maniglie spline simmetriche, uno zoom con easing e l'allineamento del testo, seguita dalla riproduzione del risultato finale._

## 📖 Caratteristiche

![Editor di Beutl con l'anteprima di un'animazione tipografica e la relativa timeline a livelli](../../../assets/screenshots/screenshot-light-dark.png)

_Un'animazione tipografica in Beutl. L'immagine proviene da una versione in sviluppo._

### Timeline e composizione

Disponi video, forme, testo e audio come livelli separati sulla timeline. Annida le scene per mantenere in ordine le composizioni complesse e sperimenta con la modifica non distruttiva e con l'annullamento.

### Grafi di nodi

Collega forme, effetti, valori casuali e interruttori per costruire visual procedurali. Modifica un valore e lascia che i nodi collegati propaghino il cambiamento in tutta la composizione.

### Fotogrammi chiave ed easing

Anima i singoli oggetti, da dissolvenze e scorrimenti fino alla tipografia cinetica. Dai forma al ritmo con funzioni di easing come Back, Bounce ed Elastic, oppure rifinisci il movimento con le curve spline.

### Effetti, shader e script

Sovrapponi effetti integrati come sfocatura, ombre, LUT, chroma key, pixel sorting e mappe di spostamento. Scrivi shader SKSL o GLSL e script C# quando serve un effetto personalizzato.

### Audio e visualizzatori

Mixa musica ed effetti sonori con equalizzatore, compressore, limiter e delay. Trasforma l'audio in immagini con i visualizzatori di forma d'onda, spettro e spettrogramma.

### Testo e tipografia

Formatta il testo con tag per spessore, corsivo, dimensione, colore e spaziatura tra le lettere. Crea sottotitoli e didascalie, oppure suddividi il testo nei singoli caratteri e animali con i fotogrammi chiave.

### Rendering GPU ed esportazione

Usa il rendering GPU basato su Vulkan, con MoltenVK su macOS e un ripiego software quando non è disponibile alcuna GPU. Lavora con anteprime a scala ridotta, quindi esporta con supercampionamento. I formati di output supportati includono MP4, MOV, MKV e WebM.

### Altri strumenti creativi

- **Forme e pennelli:** curve di Bézier, archi, gradienti e pennelli a immagine, a piastrelle e a rumore.
- **Particelle:** emettitori per effetti come fuoco, fumo e scintille.
- **Color grading:** curve tonali, LUT `.cube` e gestione del colore HDR / a gamma estesa.
- **Espressioni:** collega le proprietà e calcola i parametri a partire da altri valori.
- **Scene 3D:** combina composizioni 2D con camere, illuminazione, mesh e materiali PBR.

### Agenti IA

Un agente IA può costruire un montaggio nel progetto aperto mentre lo osservi. Tutto ciò che crea arriva sulla timeline come normali livelli, fotogrammi chiave ed effetti, così puoi subentrare in qualsiasi momento e proseguire il lavoro. Le sue modifiche e le tue condividono un'unica cronologia di annullamento.

https://github.com/user-attachments/assets/ba4720a7-014f-4b61-9cfd-6c88c66a425c

_La scheda Agent di Beutl che riproduce, in accelerato, le modifiche registrate di un agente. L'agente corregge un difetto trovato nel proprio rendering, poi lo stesso progetto viene rifinito a mano._

Per usare un agente al di fuori della scheda Agent, scegli **Install** accanto al tuo client in **Settings → AI Agents → External agents** per registrare `beutl-agent`. Se il tuo client non è elencato, usa **Choose where to install**. Con alcuni client, come OpenCode, Beutl non può registrare il server: aggiungilo nelle impostazioni del client, con il comando mostrato in **Choose where to install → Advanced**. I client che supportano le Skills tramite MCP scoprono le skill incluse attraverso questa connessione. Lo strumento `get_started` fornisce gli URI delle risorse e l'opzione **Skills** installa copie locali. [MCP Skills extension](https://github.com/modelcontextprotocol/ext-skills)

### Estensioni

Aggiungi effetti, oggetti, codec e interfaccia utente tramite lo [store delle estensioni](https://beutl.beditor.net/en/store). Puoi anche sviluppare e pubblicare le tue estensioni.

### Controllo di versione

Tieni traccia della cronologia di modifica di un progetto con Git, ripristina le versioni precedenti, crea branch sperimentali ed esegui il backup del lavoro su un repository remoto senza uscire da Beutl.

## 📥 Installazione

Scegli il download per il tuo sistema operativo sul [sito web](https://beutl.beditor.net/en#download), quindi segui la [guida all'installazione](https://docs.beutl.beditor.net/get-started/install). Le note di rilascio e le versioni precedenti sono disponibili su [GitHub Releases](https://github.com/b-editor/beutl/releases).

## Sviluppo

Esegui l'applicazione dalla radice del repository con gli script inclusi, che non richiedono lo strumento globale Nuke.

macOS/Linux:

```sh
./build.sh dev
```

Windows (PowerShell):

```powershell
.\build.ps1 dev
```

Questo esegue `src/Beutl` in configurazione Debug, selezionando automaticamente `net11.0-windows` su Windows e `net11.0` su macOS/Linux. Se lo strumento globale Nuke è già installato, puoi usare anche `nuke dev`.

[Codice sorgente della vecchia versione (BEditor)](https://github.com/b-editor/beutl/tree/old/develop)

## Licenza

Questo progetto è distribuito con **Licenza MIT** ([LICENSE](https://github.com/b-editor/beutl/blob/main/LICENSE)).

**Beutl.FFmpegWorker** è un eseguibile separato che si collega a FFmpeg, concesso con licenza GPL, ed è distribuito con **GNU General Public License v3** ([LICENSE.GPL](https://github.com/b-editor/beutl/blob/main/LICENSE.GPL)). Viene eseguito come processo indipendente e comunica con l'applicazione principale tramite IPC, quindi la GPL non si applica al resto del codice.

## Sostenitori

- ozero
- [darthaunty1](https://www.patreon.com/user/creators?u=89848438)
- [calloc134](https://github.com/calloc134)
- [Bony_Chops](https://github.com/BonyChops)
- [Hayashi Tomonari](https://www.patreon.com/user/creators?u=62872137)
