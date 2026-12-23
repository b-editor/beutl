# 🎬 Beutl

[English](../../../README.md) / [日本語](../ja-JP/README.md) / __简体中文__ / [한국어](../ko-KR/README.md) / [Español](../es/README.md) / [Deutsch](../de/README.md) / [Français](../fr/README.md) / [Italiano](../it/README.md) / [Polski](../pl/README.md) / [Português (Brasil)](../pt-BR/README.md) / [Русский](../ru/README.md) / [Türkçe](../tr/README.md) / [Tiếng Việt](../vi/README.md)

![](https://img.shields.io/github/issues/b-editor/beutl)
![](https://img.shields.io/github/forks/b-editor/beutl)
![](https://img.shields.io/github/stars/b-editor/beutl)
![](https://img.shields.io/github/license/b-editor/beutl)
![](https://img.shields.io/github/downloads/b-editor/beutl/total)
![](https://img.shields.io/github/v/release/b-editor/beutl)
![](https://img.shields.io/github/repo-size/b-editor/beutl)
[![Daily build](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml/badge.svg)](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml)
[![Discord](https://img.shields.io/discord/868076100511760385.svg?label=&logo=discord&logoColor=ffffff&color=7389D8&labelColor=6A7EC2)](https://discord.gg/Bm3pnVc928)

**创作。动起来。做出你的风格。**

Beutl（读作 /bjútəl/）是一款免费、开源的视频编辑与合成软件，支持 **Windows、macOS 和 Linux**。你可以借助关键帧、节点图、特效和着色器，把视频、图形、文字和音频组合在一起。

[下载](https://beutl.beditor.net/en#download) · [官网](https://beutl.beditor.net/en) · [文档](https://docs.beutl.beditor.net) · [扩展](https://beutl.beditor.net/en/store)

https://github.com/user-attachments/assets/fb259985-06c1-48a4-8e35-baf43ec21ea9

_Beutl 编辑器：为一段已准备好的文字动画加上裁切显现、关键帧、对称样条手柄、带缓动的缩放和文本对齐调整，然后播放完成的效果。_

## 📖 功能

![Beutl 编辑器，显示文字动画的预览及其分层时间轴](../../../assets/screenshots/screenshot-light-dark.png)

_在 Beutl 中制作的文字动画。图片来自开发中的版本。_

### 时间轴与合成

将视频、图形、文字和音频作为独立的图层排列在时间轴上。通过嵌套场景让复杂的合成保持条理清晰，并借助非破坏性编辑和撤销功能放心尝试。

### 节点图

连接图形、特效、随机值和开关等节点，构建程序化的视觉效果。调整一个值，相连的节点就会把这一变化传递到整个合成中。

### 关键帧与缓动

为单个对象制作动画，从淡入淡出、滑动到动态文字排版（kinetic typography）都不在话下。可以用 Back、Bounce、Elastic 等缓动函数调整节奏，也可以用样条曲线精细打磨运动。

### 特效、着色器与脚本

叠加使用内置特效，例如模糊、阴影、LUT、色度键（抠像）、像素排序和置换贴图。需要自定义特效时，可以编写 SKSL 或 GLSL 着色器以及 C# 脚本。

### 音频与可视化

使用均衡器、压缩器、限制器和延迟来混合音乐与音效。通过波形、频谱和频谱图可视化器，把声音转化为画面。

### 文字与排版

用标签设置文字的字重、斜体、字号、颜色和字间距。可以制作字幕和说明文字，也可以把文本拆分成单个字符并用关键帧为其添加动画。

### GPU 渲染与导出

采用基于 Vulkan 的 GPU 渲染，在 macOS 上通过 MoltenVK 运行，没有可用 GPU 时则回退到软件渲染。编辑时可使用缩小比例的预览，导出时再进行超采样。支持的输出格式包括 MP4、MOV、MKV 和 WebM。

### 更多创作工具

- **图形与画刷：** 贝塞尔曲线、圆弧、渐变，以及图像、平铺和噪波画刷。
- **粒子：** 用发射器制作火焰、烟雾、闪光等效果。
- **调色：** 色调曲线、`.cube` LUT，以及 HDR / 广色域色彩管理。
- **表达式：** 关联属性，并根据其他值计算参数。
- **3D 场景：** 将 2D 合成与摄像机、灯光、网格和 PBR 材质结合。

### AI 代理

AI 代理可以在你打开的项目中当着你的面完成剪辑。它做出的一切都会以普通的图层、关键帧和特效出现在时间轴上，因此你可以随时接手继续编辑。它的编辑和你的编辑共用同一个撤销历史。

https://github.com/user-attachments/assets/ba4720a7-014f-4b61-9cfd-6c88c66a425c

_Beutl 的 Agent 标签页正在加速回放录制下来的代理编辑。代理修复了它在自己的渲染结果中发现的缺陷，随后由人手动对同一项目进行精修。_

如果要在 Agent 标签页之外使用代理，请在 **Settings → AI Agents → External agents** 中点击客户端旁边的 **Install** 注册 `beutl-agent`。如果列表中没有你的客户端，请使用 **Choose where to install**。对于 OpenCode 等 Beutl 无法注册服务器的客户端，请使用 **Choose where to install → Advanced** 中显示的命令，在客户端自己的设置中添加服务器。支持 Skills over MCP 的客户端会通过该连接发现内置的技能。`get_started` 工具会提供资源 URI，**Skills** 选项则会安装技能的本地副本。[MCP Skills extension](https://github.com/modelcontextprotocol/ext-skills)

### 扩展

通过[扩展商店](https://beutl.beditor.net/en/store)添加特效、对象、编解码器和 UI。你也可以开发并发布自己的扩展。

### 版本控制

使用 Git 跟踪项目的编辑历史，直接在 Beutl 中恢复早期版本、创建实验性分支，并将工作备份到远程仓库。

## 📥 安装

在[官网](https://beutl.beditor.net/en#download)上选择适合你操作系统的下载项，然后按照[安装指南](https://docs.beutl.beditor.net/get-started/install)进行安装。发行说明和历史版本可以在 [GitHub Releases](https://github.com/b-editor/beutl/releases) 上找到。

## 开发

在仓库根目录下使用附带的脚本运行应用程序，无需安装全局 Nuke 工具。

macOS/Linux：

```sh
./build.sh dev
```

Windows（PowerShell）：

```powershell
.\build.ps1 dev
```

这会以 Debug 配置运行 `src/Beutl`，并自动选择目标框架：Windows 上为 `net11.0-windows`，macOS/Linux 上为 `net11.0`。如果已经安装了全局 Nuke 工具，也可以使用 `nuke dev`。

[旧版本（BEditor）的源代码](https://github.com/b-editor/beutl/tree/old/develop)

## 许可证

本项目采用 **MIT License**（[LICENSE](https://github.com/b-editor/beutl/blob/main/LICENSE)）授权。

**Beutl.FFmpegWorker** 是一个独立的可执行文件，它链接了以 GPL 授权的 FFmpeg，并依据 **GNU General Public License v3**（[LICENSE.GPL](https://github.com/b-editor/beutl/blob/main/LICENSE.GPL)）分发。它作为独立进程运行，并通过 IPC 与主应用程序通信，因此 GPL 不适用于代码库的其他部分。

## 赞助者

- ozero
- [darthaunty1](https://www.patreon.com/user/creators?u=89848438)
- [calloc134](https://github.com/calloc134)
- [Bony_Chops](https://github.com/BonyChops)
- [Hayashi Tomonari](https://www.patreon.com/user/creators?u=62872137)
