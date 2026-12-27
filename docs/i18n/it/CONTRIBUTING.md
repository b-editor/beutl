## Linee guida per contribuire a Beutl

[English](../../../CONTRIBUTING.md) / [日本語](../ja-JP/CONTRIBUTING.md) / [简体中文](../zh-CN/CONTRIBUTING.md) / [한국어](../ko-KR/CONTRIBUTING.md) / [Español](../es/CONTRIBUTING.md) / [Deutsch](../de/CONTRIBUTING.md) / [Français](../fr/CONTRIBUTING.md) / __Italiano__ / [Polski](../pl/CONTRIBUTING.md) / [Português (Brasil)](../pt-BR/CONTRIBUTING.md) / [Русский](../ru/CONTRIBUTING.md) / [Türkçe](../tr/CONTRIBUTING.md) / [Tiếng Việt](../vi/CONTRIBUTING.md)

Grazie per l'interesse a contribuire! Questa guida spiega come preparare una
build locale, come testare e formattare le modifiche e quali convenzioni
seguiamo.

### Prerequisiti

- **.NET SDK**: la versione `11.0.100` o successiva è fissata in
  [`global.json`](../../../global.json) (`rollForward: latestFeature`). Installare
  l'SDK corrispondente, così la build risolve la stessa versione usata dalla CI.
- **Git**, con la possibilità di eseguire il push di un branch di funzionalità.
- **Node.js 24** o successivo, con **pnpm** o **npm** nel `PATH`, per compilare
  l'applicazione (vedere il [runtime degli agenti esterni](../../development/external-agents.md)).
- FFmpeg **non** è un prerequisito per la build: viene eseguito come processo
  `Beutl.FFmpegWorker` separato, raggiunto tramite IPC, e viene installato a
  runtime.

Beutl ha come target sia `net11.0` sia `net11.0-windows`. I target solo Windows
si compilano su Windows; su Linux/macOS usare `-f net11.0` dove serve un solo
framework.

### Build / test / formattazione

```bash
dotnet build Beutl.slnx                                            # build
dotnet test Beutl.slnx -f net11.0 --settings coverlet.runsettings  # test
dotnet run build/format.cs                                         # formattazione
./build.sh <Target>                                                # Nuke (come la CI)
```

`dotnet run build/format.cs` è imposto dalla CI ([controllo del formato](../../../.github/workflows/format-check.yml)),
quindi eseguirlo prima del push.

### Esecuzione / debug

Il punto di ingresso dell'applicazione è il progetto `src/Beutl`. Eseguirlo con
`./build.sh dev` (`.\build.ps1 dev` su Windows), che seleziona il framework di
destinazione per la piattaforma corrente, oppure con
`dotnet run --project src/Beutl -f net11.0` (`-f net11.0-windows` su Windows).
È anche possibile impostarlo come progetto di avvio nell'IDE.

### Pull request

Per evitare di duplicare un lavoro che potrebbe essere già in corso, si consiglia
di aprire una issue prima di inviare una PR. Se le modifiche sono minime, la issue
potrebbe non essere necessaria.

Per mantenere pulita la cronologia, **non dimenticare di fare il rebase e il force push.**

Il modello di PR richiede una descrizione, le aree interessate, un piano di test
ed eventuali modifiche incompatibili: compilarlo. Alcune regole imposte dalla CI
e dai revisori:

- **La nuova logica include un test NUnit** in `tests/` (ad es.
  `tests/Beutl.UnitTests/`, `tests/SourceGeneratorTest/`).
- **Il nuovo XAML usa i binding compilati** (`x:CompileBindings="True"` +
  `x:DataType`).
- **Non attraversare il confine GPL/MIT**: i progetti MIT non devono avere un
  `ProjectReference` verso `Beutl.FFmpegWorker`; raggiungerlo solo tramite IPC.
- **Segnalare quando i file esistenti hanno un aspetto o un comportamento
  diverso.** Una modifica del genere è ammessa; descriverla nella sezione del
  modello dedicata alle modifiche incompatibili, in modo che le note di rilascio
  la menzionino.

L'elenco completo dei requisiti di build, test, copertura e architettura è nei
[quality gate di sviluppo](../../development/quality-gates.md).
Anche le modifiche al packaging che includono il worker FFmpeg devono rispettare i
[requisiti di distribuzione GPL/MIT](../../development/gpl-mit-boundary.md).

### Progettazione delle API pubbliche

Preferire un design chiaramente migliore al mantenimento predefinito di un'API
scomoda. Mantenere ortogonali le astrazioni pubbliche e favorire interfacce, hook
virtuali e primitive componibili che permettano agli autori di plugin di
supportare casi d'uso al di fuori dell'applicazione attuale.

Non aggiungere shim `[Obsolete]`, tipi `V2` duplicati, parametri legacy o wrapper
di compatibilità al solo scopo di evitare l'aggiornamento dei punti di chiamata.
Aggiornare i punti di chiamata interni al repository nella stessa modifica. Un
contratto di estensibilità già pubblicato può prevedere una finestra di
deprecazione solo se i maintainer la scelgono esplicitamente e la PR documenta
la data di rimozione prevista. Quando il compromesso non è evidente, spiegarlo
nella PR invece di scegliere in silenzio tra compatibilità e riscrittura estesa.

Un membro aggiunto a un'interfaccia pubblica è astratto, senza implementazione
predefinita: aggiornare le implementazioni interne al repository nella stessa
modifica. `PackageApiChecker` segnala, al momento del caricamento, un'estensione
compilata per un'altra versione di Beutl a cui manca il membro.
Passare i servizi dell'host, come decoder e font, come parametri obbligatori e
mai opzionali. Quando un metodo inizia ad avere bisogno di un servizio, modificare
la sua firma invece di mantenere una forma che funziona anche senza il servizio.

### Dove va il nuovo codice

- **`Beutl.Editor`**: logica di editing senza UI, utilizzabile da un host headless
  o da un test senza la shell. Viene distribuito nell'SDK delle estensioni, quindi
  i suoi tipi pubblici sono API pubblica. Il suo unico tipo di view model è la
  base, priva di Avalonia, degli editor di proprietà (`PropertyEditors/`), da cui
  derivano le estensioni.
- **`Beutl.Editor.Components`**: schede degli strumenti, viste dell'editor e
  relativi view model. L'SDK non lo include.
- **`Beutl`** (l'app): composizione dei precedenti e ciò che serve solo all'app.

Le schede degli strumenti e gli editor richiedono a `IEditorContext` le interfacce
di capacità, come `IHistoryNavigator`, invece di usare `EditViewModel`.
`EditViewModel` le registra nel proprio registro dei servizi
(`EditViewModel.Services.cs`). Aggiungere una nuova capacità prima come `internal`:
una capacità pubblica in `Beutl.Editor` diventa API dell'SDK.

Quando si sposta un tipo il cui nome viene salvato, come un'estensione o un tipo
serializzato, aggiungere `[FormerPersistedName]` con il vecchio nome, in modo che
layout, impostazioni e file salvati continuino a caricarlo.

### Ambito delle modifiche e sicurezza dei branch

Completare i difetti e le regressioni che rientrano nella modifica dichiarata. Se
il lavoro è davvero separato o è bloccato da informazioni che solo un maintainer
può fornire, descrivere esplicitamente questo confine invece di lasciare un TODO
non documentato.

Non modificare i file esistenti in `.github/workflows/` senza l'approvazione
esplicita di un maintainer. Non fare mai force push su `main` o `master`; usare un
branch di funzionalità.

### Messaggi di commit

Seguiamo [Conventional Commits](https://www.conventionalcommits.org/):

- `fix:`: correzione di un bug
- `feat:`: nuova funzionalità
- `refactor:`: refactoring che preserva il comportamento
- `docs:`: documentazione

Le modifiche incompatibili usano un oggetto `feat!:` / `refactor!:` e un footer
`BREAKING CHANGE:` che descrive la migrazione.

### Linee guida sul codice

Usiamo lo [stile di codifica di .NET](https://github.com/dotnet/runtime/blob/main/docs/coding-guidelines/coding-style.md).

**Implementazione della UI**
- Se il gestore di eventi di un UserControl diventa complesso, separarlo in un Behavior o suddividere il file con `partial`.

File XAML
- Usare quattro spazi per il rientro.
- Quando si aggiungono proprietà a un controllo, collocare la prima proprietà sulla stessa riga dell'elemento e allineare tutte le successive su righe separate rispetto alla prima proprietà.
- Quando si usa `Binding`, usare i [binding compilati](https://docs.avaloniaui.net/docs/data-binding/compiled-bindings).
```xaml
<UserControl x:CompileBindings="True"
             x:DataType="viewModel:MyViewModel">
    <TextBox Foreground="White"
             MaxWidth="240"
             Text="{Binding Text.Value}" />
</UserControl>
```

### Altra documentazione

- La [guida alla struttura del progetto](../../development/project-structure.md)
  descrive le responsabilità dei moduli e i confini delle dipendenze.
- Le [regole di progettazione dell'interfaccia](../../development/ui-design.md) e le
  [convenzioni per i testi dell'interfaccia](../../development/ui-text-conventions.md)
  si applicano a ogni modifica dell'interfaccia utente.
- Le [guide alla creazione di estensioni](../../extension-authoring/README.md)
  trattano il rendering, le schede degli strumenti, gli strumenti MCP e le
  migrazioni per le modifiche incompatibili. Leggere la guida pertinente prima di
  implementare o aggiornare un'estensione.
- La preparazione dei pacchetti o dei modelli di oggetti per lo store è descritta
  nei [pacchetti di dati](../../data-packages.md).
