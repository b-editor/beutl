## Guide de contribution à Beutl

[English](../../../CONTRIBUTING.md) / [日本語](../ja-JP/CONTRIBUTING.md) / [简体中文](../zh-CN/CONTRIBUTING.md) / [한국어](../ko-KR/CONTRIBUTING.md) / [Español](../es/CONTRIBUTING.md) / [Deutsch](../de/CONTRIBUTING.md) / __Français__ / [Italiano](../it/CONTRIBUTING.md) / [Polski](../pl/CONTRIBUTING.md) / [Português (Brasil)](../pt-BR/CONTRIBUTING.md) / [Русский](../ru/CONTRIBUTING.md) / [Türkçe](../tr/CONTRIBUTING.md) / [Tiếng Việt](../vi/CONTRIBUTING.md)

Merci de votre intérêt pour la contribution ! Ce guide explique comment mettre
en place une compilation locale, comment tester et formater vos modifications,
et les conventions que nous suivons.

### Prérequis

- **.NET SDK** : la version `11.0.100` ou ultérieure est fixée dans
  [`global.json`](../../../global.json) (`rollForward: latestFeature`). Installez
  le SDK correspondant pour que la compilation utilise la même version que la CI.
- **Git**, avec la possibilité de pousser une branche de fonctionnalité.
- **Node.js 24** ou ultérieur, avec **pnpm** ou **npm** dans le `PATH`, pour
  compiler l'application (voir le [runtime des agents externes](../../development/external-agents.md)).
- FFmpeg n'est **pas** un prérequis de compilation : il s'exécute comme un
  processus `Beutl.FFmpegWorker` distinct, joint par IPC, et il est installé à
  l'exécution.

Beutl cible à la fois `net11.0` et `net11.0-windows`. Les cibles réservées à
Windows se compilent sous Windows ; sous Linux/macOS, utilisez `-f net11.0`
lorsqu'un seul framework est nécessaire.

### Compiler / Tester / Formater

```bash
dotnet build Beutl.slnx                                            # build
dotnet test Beutl.slnx -f net11.0 --settings coverlet.runsettings  # test
dotnet run build/format.cs                                         # format
./build.sh <Target>                                                # Nuke (same as CI)
```

`dotnet run build/format.cs` est imposé par la CI ([Format check](../../../.github/workflows/format-check.yml)),
exécutez-le donc avant de pousser.

### Exécution / Débogage

Le point d'entrée de l'application est le projet `src/Beutl`. Lancez-le avec
`./build.sh dev` (`.\build.ps1 dev` sous Windows), qui sélectionne le framework
cible de la plateforme actuelle, ou avec
`dotnet run --project src/Beutl -f net11.0` (`-f net11.0-windows` sous Windows).
Vous pouvez aussi le définir comme projet de démarrage dans votre IDE.

### Pull request

Pour éviter de dupliquer un travail peut-être déjà en cours, il est recommandé
d'ouvrir une issue avant de soumettre une PR. Si les modifications sont mineures,
l'ouverture d'une issue peut ne pas être nécessaire.

Pour garder un historique propre, **n'oubliez pas de faire un rebase et un force
push.**

Le modèle de PR demande une description, les zones concernées, un plan de test
et les éventuelles modifications incompatibles ; veuillez le remplir. Voici
quelques règles imposées par la CI et les relecteurs :

- **Toute nouvelle logique est livrée avec un test NUnit** sous `tests/` (par
  exemple `tests/Beutl.UnitTests/`, `tests/SourceGeneratorTest/`).
- **Le nouveau XAML utilise des bindings compilés** (`x:CompileBindings="True"` +
  `x:DataType`).
- **Ne franchissez pas la frontière GPL/MIT** : les projets MIT ne doivent pas
  avoir de `ProjectReference` vers `Beutl.FFmpegWorker` ; on n'y accède que par
  IPC.
- **Signalez quand des fichiers existants ont un aspect ou un son différent.**
  Une telle modification est permise ; décrivez-la dans la section des
  modifications incompatibles du modèle afin que les notes de version la
  mentionnent.

Les exigences complètes de compilation, de test, de couverture et d'architecture
sont énumérées dans les [contrôles qualité du développement](../../development/quality-gates.md).
Les modifications de packaging qui incluent le worker FFmpeg doivent aussi
respecter les [exigences de distribution GPL/MIT](../../development/gpl-mit-boundary.md).

### Conception de l'API publique

Préférez une conception nettement meilleure plutôt que de conserver par défaut
une API malcommode. Gardez les abstractions publiques orthogonales, et
privilégiez les interfaces, les points d'extension virtuels et les primitives
composables qui permettent aux auteurs de plugins de prendre en charge des cas
d'usage extérieurs à l'application actuelle.

N'ajoutez pas de couches `[Obsolete]`, de types `V2` dupliqués, de paramètres
hérités ni d'enveloppes de compatibilité dans le seul but d'éviter de mettre à
jour les sites d'appel. Mettez à jour les sites d'appel du dépôt dans la même
modification. Un contrat d'extensibilité déjà publié ne peut recourir à une
période de dépréciation que si les mainteneurs la choisissent explicitement et
que la PR documente la cible de suppression. Lorsque le compromis n'est pas
évident, expliquez-le dans la PR au lieu de choisir silencieusement la
compatibilité ou une réécriture de grande ampleur.

Un membre ajouté à une interface publique est abstrait, sans implémentation par
défaut : mettez à jour les implémentations du dépôt dans la même modification.
`PackageApiChecker` signale, au chargement, une extension compilée pour une
autre version de Beutl à laquelle ce membre manque.
Passez les services de l'hôte, comme les décodeurs et les polices, en paramètres
obligatoires, jamais facultatifs. Lorsqu'une méthode commence à avoir besoin
d'un service, modifiez sa signature plutôt que de conserver une forme qui
fonctionne sans le service.

### Où placer le nouveau code

- **`Beutl.Editor`** : la logique d'édition sans interface utilisateur, utilisable
  par un hôte headless ou par un test sans le shell. Elle est livrée dans le SDK
  d'extensions, ses types publics font donc partie de l'API publique. Son seul
  type de view model est la base sans Avalonia des éditeurs de propriétés
  (`PropertyEditors/`), dont dérivent les extensions.
- **`Beutl.Editor.Components`** : les onglets d'outils, les vues de l'éditeur et
  leurs view models. Le SDK ne l'inclut pas.
- **`Beutl`** (l'application) : la composition de ce qui précède et ce que seule
  l'application utilise.

Les onglets d'outils et les éditeurs demandent à `IEditorContext` des interfaces
de capacité, comme `IHistoryNavigator`, au lieu d'utiliser `EditViewModel`.
`EditViewModel` les enregistre dans son registre de services
(`EditViewModel.Services.cs`). Ajoutez d'abord une nouvelle capacité en
`internal` ; une capacité publique dans `Beutl.Editor` fait partie de l'API du
SDK.

Lorsque vous déplacez un type dont le nom est enregistré, comme une extension ou
un type sérialisé, ajoutez `[FormerPersistedName]` avec son ancien nom afin que
les dispositions, paramètres et fichiers enregistrés continuent de le charger.

### Périmètre des modifications et sécurité des branches

Terminez les défauts et régressions qui relèvent de la modification annoncée.
Si un travail est réellement distinct ou bloqué par une information que seul un
mainteneur peut fournir, décrivez explicitement cette limite au lieu de laisser
un TODO non documenté.

Ne modifiez pas les fichiers existants sous `.github/workflows/` sans
l'approbation explicite d'un mainteneur. Ne faites jamais de force push sur
`main` ou `master` ; utilisez une branche de fonctionnalité.

### Messages de commit

Nous suivons [Conventional Commits](https://www.conventionalcommits.org/) :

- `fix:` : correction de bug
- `feat:` : nouvelle fonctionnalité
- `refactor:` : refactorisation qui préserve le comportement
- `docs:` : documentation

Les modifications incompatibles utilisent un sujet `feat!:` / `refactor!:` et un
pied de page `BREAKING CHANGE:` décrivant la migration.

### Guide de code

Nous utilisons le [.NET Coding Style](https://github.com/dotnet/runtime/blob/main/docs/coding-guidelines/coding-style.md).

**Implémentation de l'interface utilisateur**
- Si le gestionnaire d'événements d'un UserControl devient complexe, séparez-le dans un Behavior ou scindez le fichier avec `partial`.

Fichiers XAML
- Utilisez quatre espaces pour l'indentation.
- Lorsque vous ajoutez des propriétés à un contrôle, placez la première propriété sur la même ligne que l'élément, et alignez toutes les propriétés suivantes, sur des lignes distinctes, avec la première.
- Lorsque vous utilisez `Binding`, utilisez des [bindings compilés](https://docs.avaloniaui.net/docs/data-binding/compiled-bindings).
```xaml
<UserControl x:CompileBindings="True"
             x:DataType="viewModel:MyViewModel">
    <TextBox Foreground="White"
             MaxWidth="240"
             Text="{Binding Text.Value}" />
</UserControl>
```

### Documentation complémentaire

- Le [guide de structure du projet](../../development/project-structure.md)
  décrit les responsabilités des modules et les limites de dépendances.
- Les [règles de conception de l'interface](../../development/ui-design.md) et les
  [conventions de texte de l'interface](../../development/ui-text-conventions.md)
  s'appliquent à toute modification de l'interface utilisateur.
- Les [guides pour les auteurs d'extensions](../../extension-authoring/README.md)
  couvrent le rendu, les onglets d'outils, les outils MCP et les migrations en
  cas de modifications incompatibles. Lisez le guide correspondant avant
  d'implémenter ou de mettre à jour une extension.
- L'empaquetage de matériaux ou de modèles d'objets pour la boutique est décrit
  dans [paquets de données](../../data-packages.md).
