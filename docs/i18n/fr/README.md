# 🎬 Beutl

[English](../../../README.md) / [日本語](../ja-JP/README.md) / [简体中文](../zh-CN/README.md) / [한국어](../ko-KR/README.md) / [Español](../es/README.md) / [Deutsch](../de/README.md) / __Français__ / [Italiano](../it/README.md) / [Polski](../pl/README.md) / [Português (Brasil)](../pt-BR/README.md) / [Русский](../ru/README.md) / [Türkçe](../tr/README.md) / [Tiếng Việt](../vi/README.md)

![](https://img.shields.io/github/issues/b-editor/beutl)
![](https://img.shields.io/github/forks/b-editor/beutl)
![](https://img.shields.io/github/stars/b-editor/beutl)
![](https://img.shields.io/github/license/b-editor/beutl)
![](https://img.shields.io/github/downloads/b-editor/beutl/total)
![](https://img.shields.io/github/v/release/b-editor/beutl)
![](https://img.shields.io/github/repo-size/b-editor/beutl)
[![Daily build](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml/badge.svg)](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml)
[![Discord](https://img.shields.io/discord/868076100511760385.svg?label=&logo=discord&logoColor=ffffff&color=7389D8&labelColor=6A7EC2)](https://discord.gg/Bm3pnVc928)

**Créez. Animez. Faites-le vôtre.**

Beutl (prononcé /bjútəl/) est un logiciel libre et open source de montage et de compositing vidéo pour **Windows, macOS et Linux**. Réunissez vidéo, formes, texte et audio grâce aux images clés, aux graphes de nœuds, aux effets et aux shaders.

[Télécharger](https://beutl.beditor.net/en#download) · [Site web](https://beutl.beditor.net/en) · [Documentation](https://docs.beutl.beditor.net) · [Extensions](https://beutl.beditor.net/en/store)

https://github.com/user-attachments/assets/fb259985-06c1-48a4-8e35-baf43ec21ea9

_L'éditeur Beutl : une animation typographique préparée est affinée avec une révélation par rognage, des images clés, des poignées de spline symétriques, un zoom avec accélération et l'alignement du texte, puis le résultat final est lu._

## 📖 Fonctionnalités

![Éditeur Beutl affichant l'aperçu d'une animation typographique et sa timeline par calques](../../../assets/screenshots/screenshot-light-dark.png)

_Une animation typographique dans Beutl. L'image provient d'une version de développement._

### Timeline et compositing

Organisez vidéo, formes, texte et audio sous forme de calques distincts sur la timeline. Imbriquez des scènes pour garder les compositions complexes bien rangées, et profitez d'un montage non destructif avec annulation.

### Graphes de nœuds

Connectez formes, effets, valeurs aléatoires et commutateurs pour construire des visuels procéduraux. Ajustez une valeur et laissez les nœuds connectés répercuter la modification dans toute votre composition.

### Images clés et accélération

Animez chaque objet, des fondus et glissements à la typographie cinétique. Façonnez le rythme avec des fonctions d'accélération (easing) comme Back, Bounce et Elastic, ou affinez le mouvement avec des courbes spline.

### Effets, shaders et scripts

Empilez des effets intégrés comme le flou, les ombres, les LUT, l'incrustation chroma, le tri de pixels (pixel sorting) et les cartes de déplacement. Écrivez des shaders SKSL ou GLSL et des scripts C# lorsque vous avez besoin d'un effet personnalisé.

### Audio et visualiseurs

Mixez musique et effets sonores avec égaliseur, compresseur, limiteur et retard. Transformez l'audio en images avec des visualiseurs de forme d'onde, de spectre et de spectrogramme.

### Texte et typographie

Mettez le texte en forme avec des balises pour la graisse, l'italique, la taille, la couleur et l'espacement des lettres. Créez des sous-titres et des légendes, ou divisez le texte en caractères individuels et animez-les avec des images clés.

### Rendu GPU et exportation

Profitez du rendu GPU basé sur Vulkan, avec MoltenVK sur macOS et un repli logiciel lorsqu'aucun GPU n'est disponible. Travaillez avec des aperçus à échelle réduite, puis exportez avec suréchantillonnage. Les formats de sortie pris en charge incluent MP4, MOV, MKV et WebM.

### Plus d'outils créatifs

- **Formes et pinceaux :** courbes de Bézier, arcs, dégradés, et pinceaux d'image, de mosaïque et de bruit.
- **Particules :** émetteurs pour des effets comme le feu, la fumée et les étincelles.
- **Étalonnage :** courbes de tonalité, LUT `.cube` et gestion des couleurs HDR / à large gamut.
- **Expressions :** reliez des propriétés et calculez des paramètres à partir d'autres valeurs.
- **Scènes 3D :** combinez des compositions 2D avec des caméras, des lumières, des maillages et des matériaux PBR.

### Agents d'IA

Un agent d'IA peut construire un montage dans le projet que vous avez ouvert pendant que vous regardez. Tout ce qu'il crée arrive sur la timeline sous forme de calques, d'images clés et d'effets ordinaires, ce qui vous permet de reprendre la main à tout moment et de continuer. Ses modifications et les vôtres partagent un seul historique d'annulation.

https://github.com/user-attachments/assets/ba4720a7-014f-4b61-9cfd-6c88c66a425c

_L'onglet Agent de Beutl rejouant en accéléré des modifications enregistrées d'un agent. L'agent corrige un défaut qu'il a repéré dans son propre rendu, puis le même projet est affiné à la main._

Pour utiliser un agent en dehors de l'onglet Agent, choisissez **Install** à côté de votre client dans **Settings → AI Agents → External agents** pour enregistrer `beutl-agent`. Si votre client n'y figure pas, utilisez **Choose where to install**. Beutl ne peut pas enregistrer le serveur auprès de certains clients, comme OpenCode : ajoutez-le dans les paramètres du client, avec la commande affichée sous **Choose where to install → Advanced**. Les clients qui prennent en charge les Skills via MCP découvrent les skills fournies grâce à cette connexion. L'outil `get_started` fournit les URI des ressources, et l'option **Skills** installe des copies locales. [MCP Skills extension](https://github.com/modelcontextprotocol/ext-skills)

### Extensions

Ajoutez des effets, des objets, des codecs et de l'interface utilisateur depuis la [boutique d'extensions](https://beutl.beditor.net/en/store). Vous pouvez aussi développer et publier vos propres extensions.

### Gestion de versions

Suivez l'historique de montage d'un projet avec Git, restaurez des versions antérieures, créez des branches expérimentales et sauvegardez votre travail sur un dépôt distant sans quitter Beutl.

## 📥 Installation

Choisissez le téléchargement correspondant à votre système d'exploitation sur le [site web](https://beutl.beditor.net/en#download), puis suivez le [guide d'installation](https://docs.beutl.beditor.net/get-started/install). Les notes de version et les versions précédentes sont disponibles sur [GitHub Releases](https://github.com/b-editor/beutl/releases).

## Développement

Lancez l'application depuis la racine du dépôt avec les scripts fournis, qui ne nécessitent pas l'outil global Nuke.

macOS/Linux :

```sh
./build.sh dev
```

Windows (PowerShell) :

```powershell
.\build.ps1 dev
```

Cela exécute `src/Beutl` en configuration Debug, en sélectionnant automatiquement `net11.0-windows` sous Windows et `net11.0` sous macOS/Linux. Si l'outil global Nuke est déjà installé, vous pouvez aussi utiliser `nuke dev`.

[Code source de l'ancienne version (BEditor)](https://github.com/b-editor/beutl/tree/old/develop)

## Licence

Ce projet est distribué sous **licence MIT** ([LICENSE](https://github.com/b-editor/beutl/blob/main/LICENSE)).

**Beutl.FFmpegWorker** est un exécutable distinct qui se lie à FFmpeg, placé sous licence GPL, et il est distribué sous la **GNU General Public License v3** ([LICENSE.GPL](https://github.com/b-editor/beutl/blob/main/LICENSE.GPL)). Il s'exécute comme un processus indépendant et communique avec l'application principale par IPC ; la GPL ne s'applique donc pas au reste du code.

## Mécènes

- ozero
- [darthaunty1](https://www.patreon.com/user/creators?u=89848438)
- [calloc134](https://github.com/calloc134)
- [Bony_Chops](https://github.com/BonyChops)
- [Hayashi Tomonari](https://www.patreon.com/user/creators?u=62872137)
