# 🎬 Beutl

[English](../../../README.md) / [日本語](../ja-JP/README.md) / [简体中文](../zh-CN/README.md) / [한국어](../ko-KR/README.md) / __Español__ / [Deutsch](../de/README.md) / [Français](../fr/README.md) / [Italiano](../it/README.md) / [Polski](../pl/README.md) / [Português (Brasil)](../pt-BR/README.md) / [Русский](../ru/README.md) / [Türkçe](../tr/README.md) / [Tiếng Việt](../vi/README.md)

![](https://img.shields.io/github/issues/b-editor/beutl)
![](https://img.shields.io/github/forks/b-editor/beutl)
![](https://img.shields.io/github/stars/b-editor/beutl)
![](https://img.shields.io/github/license/b-editor/beutl)
![](https://img.shields.io/github/downloads/b-editor/beutl/total)
![](https://img.shields.io/github/v/release/b-editor/beutl)
![](https://img.shields.io/github/repo-size/b-editor/beutl)
[![Daily build](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml/badge.svg)](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml)
[![Discord](https://img.shields.io/discord/868076100511760385.svg?label=&logo=discord&logoColor=ffffff&color=7389D8&labelColor=6A7EC2)](https://discord.gg/Bm3pnVc928)

**Crea. Anima. Hazlo tuyo.**

Beutl (se pronuncia /bjútəl/) es un software libre y de código abierto de edición y composición de vídeo para **Windows, macOS y Linux**. Combina vídeo, formas, texto y audio con fotogramas clave, grafos de nodos, efectos y shaders.

[Descargar](https://beutl.beditor.net/en#download) · [Sitio web](https://beutl.beditor.net/en) · [Documentación](https://docs.beutl.beditor.net) · [Extensiones](https://beutl.beditor.net/en/store)

https://github.com/user-attachments/assets/fb259985-06c1-48a4-8e35-baf43ec21ea9

_El editor de Beutl: se pule una animación tipográfica ya preparada con una aparición mediante recorte, fotogramas clave, manejadores de spline simétricos, un zoom con suavizado y la alineación del texto, y después se reproduce el resultado final._

## 📖 Características

![Editor de Beutl con la vista previa de una animación tipográfica y su línea de tiempo por capas](../../../assets/screenshots/screenshot-light-dark.png)

_Una animación tipográfica en Beutl. La imagen corresponde a una versión en desarrollo._

### Línea de tiempo y composición

Organiza vídeo, formas, texto y audio como capas independientes en la línea de tiempo. Anida escenas para mantener ordenadas las composiciones complejas y experimenta con la edición no destructiva y la función de deshacer.

### Grafos de nodos

Conecta formas, efectos, valores aleatorios e interruptores para crear visuales procedurales. Ajusta un valor y deja que los nodos conectados propaguen el cambio por toda tu composición.

### Fotogramas clave y suavizado

Anima objetos individuales, desde fundidos y deslizamientos hasta tipografía cinética. Da forma al ritmo con funciones de suavizado (easing) como Back, Bounce y Elastic, o afina el movimiento con curvas spline.

### Efectos, shaders y scripts

Apila efectos integrados como desenfoque, sombras, LUT, chroma key, ordenación de píxeles (pixel sorting) y mapas de desplazamiento. Escribe shaders en SKSL o GLSL y scripts en C# cuando necesites un efecto personalizado.

### Audio y visualizadores

Mezcla música y efectos de sonido con ecualizador, compresor, limitador y retardo. Convierte el audio en imágenes con visualizadores de forma de onda, espectro y espectrograma.

### Texto y tipografía

Da estilo al texto con etiquetas de grosor, cursiva, tamaño, color y espaciado entre letras. Crea subtítulos y rótulos, o divide el texto en caracteres individuales y anímalos con fotogramas clave.

### Renderizado por GPU y exportación

Usa el renderizado por GPU basado en Vulkan, con MoltenVK en macOS y una alternativa por software cuando no hay GPU disponible. Trabaja con vistas previas a escala reducida y luego exporta con supermuestreo. Los formatos de salida compatibles incluyen MP4, MOV, MKV y WebM.

### Más herramientas creativas

- **Formas y pinceles:** curvas de Bézier, arcos, degradados y pinceles de imagen, mosaico y ruido.
- **Partículas:** emisores para efectos como fuego, humo y destellos.
- **Corrección de color:** curvas de tono, LUT `.cube` y gestión de color HDR / de gama amplia.
- **Expresiones:** vincula propiedades y calcula parámetros a partir de otros valores.
- **Escenas 3D:** combina composiciones 2D con cámaras, iluminación, mallas y materiales PBR.

### Agentes de IA

Un agente de IA puede montar una edición en el proyecto que tienes abierto mientras tú lo observas. Todo lo que crea llega a la línea de tiempo como capas, fotogramas clave y efectos normales, así que puedes tomar el control en cualquier momento y seguir trabajando. Sus ediciones y las tuyas comparten un único historial de deshacer.

https://github.com/user-attachments/assets/ba4720a7-014f-4b61-9cfd-6c88c66a425c

_La pestaña Agent de Beutl reproduciendo a velocidad acelerada ediciones grabadas de un agente. El agente corrige un defecto que encontró en su propio renderizado y, después, el mismo proyecto se pule a mano._

Para usar un agente fuera de la pestaña Agent, elige **Install** junto a tu cliente en **Settings → AI Agents → External agents** para registrar `beutl-agent`. Si tu cliente no aparece ahí, usa **Choose where to install**. Beutl no puede registrar el servidor en algunos clientes, como OpenCode: añádelo en la configuración del propio cliente con el comando que aparece en **Choose where to install → Advanced**. Los clientes compatibles con Skills sobre MCP descubren las skills incluidas a través de esa conexión. La herramienta `get_started` proporciona las URI de los recursos, y la opción **Skills** instala copias locales. [MCP Skills extension](https://github.com/modelcontextprotocol/ext-skills)

### Extensiones

Añade efectos, objetos, códecs e interfaz de usuario desde la [tienda de extensiones](https://beutl.beditor.net/en/store). También puedes desarrollar y publicar tus propias extensiones.

### Control de versiones

Registra el historial de edición de un proyecto con Git, restaura versiones anteriores, crea ramas experimentales y haz copias de seguridad de tu trabajo en un repositorio remoto sin salir de Beutl.

## 📥 Instalación

Elige la descarga para tu sistema operativo en el [sitio web](https://beutl.beditor.net/en#download) y sigue la [guía de instalación](https://docs.beutl.beditor.net/get-started/install). Las notas de la versión y las versiones anteriores están disponibles en [GitHub Releases](https://github.com/b-editor/beutl/releases).

## Desarrollo

Ejecuta la aplicación desde la raíz del repositorio con los scripts incluidos, que no requieren la herramienta global de Nuke.

macOS/Linux:

```sh
./build.sh dev
```

Windows (PowerShell):

```powershell
.\build.ps1 dev
```

Esto ejecuta `src/Beutl` en la configuración Debug, seleccionando automáticamente `net11.0-windows` en Windows y `net11.0` en macOS/Linux. Si ya tienes instalada la herramienta global de Nuke, también puedes usar `nuke dev`.

[Código fuente de la versión antigua (BEditor)](https://github.com/b-editor/beutl/tree/old/develop)

## Licencia

Este proyecto está bajo la **Licencia MIT** ([LICENSE](https://github.com/b-editor/beutl/blob/main/LICENSE)).

**Beutl.FFmpegWorker** es un ejecutable independiente que se enlaza con FFmpeg, con licencia GPL, y se distribuye bajo la **GNU General Public License v3** ([LICENSE.GPL](https://github.com/b-editor/beutl/blob/main/LICENSE.GPL)). Se ejecuta como un proceso independiente y se comunica con la aplicación principal mediante IPC, por lo que la GPL no se aplica al resto del código base.

## Mecenas

- ozero
- [darthaunty1](https://www.patreon.com/user/creators?u=89848438)
- [calloc134](https://github.com/calloc134)
- [Bony_Chops](https://github.com/BonyChops)
- [Hayashi Tomonari](https://www.patreon.com/user/creators?u=62872137)
