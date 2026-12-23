# 🎬 Beutl

[English](../../../README.md) / [日本語](../ja-JP/README.md) / [简体中文](../zh-CN/README.md) / [한국어](../ko-KR/README.md) / [Español](../es/README.md) / [Deutsch](../de/README.md) / [Français](../fr/README.md) / [Italiano](../it/README.md) / [Polski](../pl/README.md) / __Português (Brasil)__ / [Русский](../ru/README.md) / [Türkçe](../tr/README.md) / [Tiếng Việt](../vi/README.md)

![](https://img.shields.io/github/issues/b-editor/beutl)
![](https://img.shields.io/github/forks/b-editor/beutl)
![](https://img.shields.io/github/stars/b-editor/beutl)
![](https://img.shields.io/github/license/b-editor/beutl)
![](https://img.shields.io/github/downloads/b-editor/beutl/total)
![](https://img.shields.io/github/v/release/b-editor/beutl)
![](https://img.shields.io/github/repo-size/b-editor/beutl)
[![Daily build](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml/badge.svg)](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml)
[![Discord](https://img.shields.io/discord/868076100511760385.svg?label=&logo=discord&logoColor=ffffff&color=7389D8&labelColor=6A7EC2)](https://discord.gg/Bm3pnVc928)

**Crie. Anime. Faça do seu jeito.**

O Beutl (pronuncia-se /bjútəl/) é um software livre e de código aberto de edição e composição de vídeo para **Windows, macOS e Linux**. Ele combina vídeo, formas, texto e áudio com quadros-chave, grafos de nós, efeitos e shaders.

[Baixar](https://beutl.beditor.net/en#download) · [Site](https://beutl.beditor.net/en) · [Documentação](https://docs.beutl.beditor.net) · [Extensões](https://beutl.beditor.net/en/store)

https://github.com/user-attachments/assets/fb259985-06c1-48a4-8e35-baf43ec21ea9

_O editor do Beutl: uma animação tipográfica já pronta é refinada com uma revelação por recorte, quadros-chave, alças de spline simétricas, um zoom com suavização e o alinhamento do texto, e depois o resultado final é reproduzido._

## 📖 Recursos

![Editor do Beutl com a pré-visualização de uma animação tipográfica e sua linha do tempo em camadas](../../../assets/screenshots/screenshot-light-dark.png)

_Uma animação tipográfica no Beutl. A imagem é de uma versão em desenvolvimento._

### Linha do tempo e composição

Organize vídeo, formas, texto e áudio como camadas independentes na linha do tempo. Aninhe cenas para manter composições complexas em ordem e experimente com a edição não destrutiva e o recurso de desfazer.

### Grafos de nós

Conecte formas, efeitos, valores aleatórios e chaves para criar visuais procedurais. Ajuste um valor e deixe os nós conectados propagarem a alteração por toda a sua composição.

### Quadros-chave e suavização

Anime objetos individuais, de fades e deslizamentos a tipografia cinética. Dê forma ao ritmo com funções de suavização (easing) como Back, Bounce e Elastic, ou refine o movimento com curvas spline.

### Efeitos, shaders e scripts

Empilhe efeitos integrados como desfoque, sombras, LUT, chroma key, ordenação de pixels (pixel sorting) e mapas de deslocamento. Escreva shaders em SKSL ou GLSL e scripts em C# quando precisar de um efeito personalizado.

### Áudio e visualizadores

Mixe música e efeitos sonoros com equalizador, compressor, limitador e atraso. Transforme o áudio em imagens com visualizadores de forma de onda, espectro e espectrograma.

### Texto e tipografia

Estilize o texto com tags de peso, itálico, tamanho, cor e espaçamento entre letras. Crie legendas e títulos, ou divida o texto em caracteres individuais e anime-os com quadros-chave.

### Renderização por GPU e exportação

Use a renderização por GPU baseada em Vulkan, com MoltenVK no macOS e uma alternativa por software quando não há GPU disponível. Trabalhe com pré-visualizações em escala reduzida e depois exporte com supersampling. Os formatos de saída compatíveis incluem MP4, MOV, MKV e WebM.

### Mais ferramentas criativas

- **Formas e pincéis:** curvas de Bézier, arcos, gradientes e pincéis de imagem, ladrilho e ruído.
- **Partículas:** emissores para efeitos como fogo, fumaça e faíscas.
- **Correção de cor:** curvas de tons, LUTs `.cube` e gerenciamento de cor HDR / de gama ampla.
- **Expressões:** vincule propriedades e calcule parâmetros a partir de outros valores.
- **Cenas 3D:** combine composições 2D com câmeras, iluminação, malhas e materiais PBR.

### Agentes de IA

Um agente de IA pode montar uma edição no projeto que você tem aberto enquanto você acompanha. Tudo o que ele cria chega à linha do tempo como camadas, quadros-chave e efeitos normais, então você pode assumir o controle a qualquer momento e continuar trabalhando. As edições dele e as suas compartilham um único histórico de desfazer.

https://github.com/user-attachments/assets/ba4720a7-014f-4b61-9cfd-6c88c66a425c

_A aba Agent do Beutl reproduzindo em velocidade acelerada edições gravadas de um agente. O agente corrige um defeito que encontrou na própria renderização e, depois, o mesmo projeto é refinado manualmente._

Para usar um agente fora da aba Agent, escolha **Install** ao lado do seu cliente em **Settings → AI Agents → External agents** para registrar o `beutl-agent`. Se o seu cliente não estiver na lista, use **Choose where to install**. Em alguns clientes, como o OpenCode, o Beutl não consegue registrar o servidor: adicione-o nas configurações do próprio cliente, com o comando exibido em **Choose where to install → Advanced**. Os clientes compatíveis com Skills sobre MCP descobrem as skills incluídas por meio dessa conexão. A ferramenta `get_started` fornece as URIs dos recursos, e a opção **Skills** instala cópias locais. [MCP Skills extension](https://github.com/modelcontextprotocol/ext-skills)

### Extensões

Adicione efeitos, objetos, codecs e interface de usuário a partir da [loja de extensões](https://beutl.beditor.net/en/store). Você também pode desenvolver e publicar suas próprias extensões.

### Controle de versão

Registre o histórico de edição de um projeto com o Git, restaure versões anteriores, crie branches experimentais e faça backup do seu trabalho em um repositório remoto sem sair do Beutl.

## 📥 Instalação

Escolha o download para o seu sistema operacional no [site](https://beutl.beditor.net/en#download) e siga o [guia de instalação](https://docs.beutl.beditor.net/get-started/install). As notas de versão e as versões anteriores estão disponíveis em [GitHub Releases](https://github.com/b-editor/beutl/releases).

## Desenvolvimento

Execute o aplicativo a partir da raiz do repositório com os scripts incluídos, que não exigem a ferramenta global do Nuke.

macOS/Linux:

```sh
./build.sh dev
```

Windows (PowerShell):

```powershell
.\build.ps1 dev
```

Isso executa `src/Beutl` na configuração Debug, selecionando automaticamente `net11.0-windows` no Windows e `net11.0` no macOS/Linux. Se você já tem a ferramenta global do Nuke instalada, também pode usar `nuke dev`.

[Código-fonte da versão antiga (BEditor)](https://github.com/b-editor/beutl/tree/old/develop)

## Licença

Este projeto está sob a **Licença MIT** ([LICENSE](https://github.com/b-editor/beutl/blob/main/LICENSE)).

O **Beutl.FFmpegWorker** é um executável independente que se vincula ao FFmpeg, licenciado sob a GPL, e é distribuído sob a **GNU General Public License v3** ([LICENSE.GPL](https://github.com/b-editor/beutl/blob/main/LICENSE.GPL)). Ele é executado como um processo separado e se comunica com o aplicativo principal por IPC, de modo que a GPL não se aplica ao restante da base de código.

## Apoiadores

- ozero
- [darthaunty1](https://www.patreon.com/user/creators?u=89848438)
- [calloc134](https://github.com/calloc134)
- [Bony_Chops](https://github.com/BonyChops)
- [Hayashi Tomonari](https://www.patreon.com/user/creators?u=62872137)
