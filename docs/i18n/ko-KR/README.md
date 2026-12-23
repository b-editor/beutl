# 🎬 Beutl

[English](../../../README.md) / [日本語](../ja-JP/README.md) / [简体中文](../zh-CN/README.md) / __한국어__ / [Español](../es/README.md) / [Deutsch](../de/README.md) / [Français](../fr/README.md) / [Italiano](../it/README.md) / [Polski](../pl/README.md) / [Português (Brasil)](../pt-BR/README.md) / [Русский](../ru/README.md) / [Türkçe](../tr/README.md) / [Tiếng Việt](../vi/README.md)

![](https://img.shields.io/github/issues/b-editor/beutl)
![](https://img.shields.io/github/forks/b-editor/beutl)
![](https://img.shields.io/github/stars/b-editor/beutl)
![](https://img.shields.io/github/license/b-editor/beutl)
![](https://img.shields.io/github/downloads/b-editor/beutl/total)
![](https://img.shields.io/github/v/release/b-editor/beutl)
![](https://img.shields.io/github/repo-size/b-editor/beutl)
[![Daily build](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml/badge.svg)](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml)
[![Discord](https://img.shields.io/discord/868076100511760385.svg?label=&logo=discord&logoColor=ffffff&color=7389D8&labelColor=6A7EC2)](https://discord.gg/Bm3pnVc928)

**만들고, 움직이고, 나만의 영상으로.**

Beutl(발음: /bjútəl/)은 **Windows, macOS, Linux**에서 사용할 수 있는 무료 오픈 소스 동영상 편집·합성 소프트웨어입니다. 키프레임, 노드 그래프, 이펙트, 셰이더를 활용해 영상, 도형, 텍스트, 오디오를 하나로 엮을 수 있습니다.

[다운로드](https://beutl.beditor.net/en#download) · [웹사이트](https://beutl.beditor.net/en) · [문서](https://docs.beutl.beditor.net) · [확장 기능](https://beutl.beditor.net/en/store)

https://github.com/user-attachments/assets/fb259985-06c1-48a4-8e35-baf43ec21ea9

_Beutl 편집 화면: 미리 준비한 타이포그래피 애니메이션에 클리핑 리빌, 키프레임, 대칭 스플라인 핸들, 이징이 적용된 줌, 텍스트 정렬을 더해 다듬은 뒤 완성된 결과를 재생하는 모습입니다._

## 📖 기능

![타이포그래피 애니메이션 미리보기와 레이어로 구성된 타임라인이 보이는 Beutl 편집 화면](../../../assets/screenshots/screenshot-light-dark.png)

_Beutl로 만든 타이포그래피 애니메이션. 이미지는 개발 중인 버전입니다._

### 타임라인과 합성

영상, 도형, 텍스트, 오디오를 타임라인 위의 개별 레이어로 배치하세요. 씬을 중첩해 복잡한 합성을 깔끔하게 정리하고, 비파괴 편집과 실행 취소로 마음껏 실험할 수 있습니다.

### 노드 그래프

도형, 이펙트, 난수, 스위치를 연결해 절차적(procedural) 비주얼을 만드세요. 값 하나를 조정하면 연결된 노드가 그 변화를 컴포지션 전체에 전달합니다.

### 키프레임과 이징

페이드와 슬라이드부터 키네틱 타이포그래피까지, 개별 오브젝트에 애니메이션을 적용하세요. Back, Bounce, Elastic 같은 이징 함수로 타이밍을 다듬거나, 스플라인 커브로 움직임을 세밀하게 조정할 수 있습니다.

### 이펙트, 셰이더, 스크립트

블러, 그림자, LUT, 크로마 키, 픽셀 소팅, 디스플레이스먼트 맵 같은 내장 이펙트를 겹겹이 쌓아 보세요. 나만의 이펙트가 필요하다면 SKSL 또는 GLSL 셰이더와 C# 스크립트를 직접 작성할 수 있습니다.

### 오디오와 비주얼라이저

EQ, 컴프레서, 리미터, 딜레이로 음악과 효과음을 믹싱하세요. 파형, 스펙트럼, 스펙트로그램 비주얼라이저로 오디오를 영상으로 바꿀 수 있습니다.

### 텍스트와 타이포그래피

굵기, 기울임꼴, 크기, 색상, 자간을 태그로 지정해 텍스트를 꾸미세요. 자막과 캡션을 만들거나, 텍스트를 글자 단위로 나눠 키프레임으로 애니메이션을 적용할 수 있습니다.

### GPU 렌더링과 내보내기

Vulkan 기반 GPU 렌더링을 사용하며, macOS에서는 MoltenVK를, GPU가 없는 환경에서는 소프트웨어 폴백을 사용합니다. 축소된 해상도의 미리보기로 작업한 뒤 슈퍼샘플링으로 내보낼 수 있습니다. 지원하는 출력 형식은 MP4, MOV, MKV, WebM 등입니다.

### 그 밖의 크리에이티브 도구

- **도형과 브러시:** 베지어 곡선, 호, 그라디언트, 그리고 이미지·타일·노이즈 브러시.
- **파티클:** 불, 연기, 반짝임 같은 효과를 위한 이미터.
- **색 보정:** 톤 커브, `.cube` LUT, HDR / 광색역 색 관리.
- **익스프레션:** 속성을 서로 연결하고 다른 값으로부터 매개변수를 계산합니다.
- **3D 씬:** 카메라, 조명, 메시, PBR 머티리얼과 2D 컴포지션을 결합합니다.

### AI 에이전트

AI 에이전트가 지켜보는 앞에서 지금 열려 있는 프로젝트의 편집을 진행합니다. 에이전트가 만든 모든 결과물은 평범한 레이어, 키프레임, 이펙트로 타임라인에 올라가므로, 언제든 이어받아 작업을 계속할 수 있습니다. 에이전트의 편집과 사용자의 편집은 하나의 실행 취소 기록을 공유합니다.

https://github.com/user-attachments/assets/ba4720a7-014f-4b61-9cfd-6c88c66a425c

_기록된 에이전트의 편집을 빠르게 재생하는 Beutl의 Agent 탭. 에이전트가 직접 렌더링한 결과에서 발견한 결함을 고친 뒤, 같은 프로젝트를 사람이 손으로 다듬습니다._

Agent 탭 밖에서 에이전트를 사용하려면 **Settings → AI Agents → External agents**에서 사용 중인 클라이언트 옆의 **Install**을 선택해 `beutl-agent`를 등록하세요. 목록에 없는 클라이언트는 **Choose where to install**에서 설치할 수 있습니다. OpenCode처럼 Beutl이 서버를 등록할 수 없는 클라이언트에서는 **Choose where to install → Advanced**에 표시된 명령을 클라이언트 설정에 직접 추가하세요. Skills over MCP를 지원하는 클라이언트는 이 연결을 통해 번들된 스킬을 찾아냅니다. `get_started` 도구가 리소스 URI를 알려 주며, **Skills** 옵션을 사용하면 로컬 사본을 설치할 수 있습니다. [MCP Skills extension](https://github.com/modelcontextprotocol/ext-skills)

### 확장 기능

[확장 기능 스토어](https://beutl.beditor.net/en/store)에서 이펙트, 오브젝트, 코덱, UI를 추가할 수 있습니다. 직접 확장 기능을 개발해 공개할 수도 있습니다.

### 버전 관리

Beutl 안에서 Git으로 프로젝트의 편집 기록을 추적하고, 이전 버전을 복원하고, 실험용 브랜치를 만들고, 원격 저장소에 작업을 백업할 수 있습니다.

## 📥 설치

[웹사이트](https://beutl.beditor.net/en#download)에서 사용 중인 운영체제에 맞는 파일을 내려받은 뒤 [설치 가이드](https://docs.beutl.beditor.net/get-started/install)를 따르세요. 릴리스 노트와 이전 버전은 [GitHub Releases](https://github.com/b-editor/beutl/releases)에서 확인할 수 있습니다.

## 개발

저장소 루트에서 포함된 스크립트로 애플리케이션을 실행하세요. 이 스크립트는 전역 Nuke 도구가 없어도 동작합니다.

macOS/Linux:

```sh
./build.sh dev
```

Windows (PowerShell):

```powershell
.\build.ps1 dev
```

이 명령은 `src/Beutl`을 Debug 구성으로 실행하며, Windows에서는 `net11.0-windows`를, macOS/Linux에서는 `net11.0`을 자동으로 선택합니다. 전역 Nuke 도구가 이미 설치되어 있다면 `nuke dev`를 사용해도 됩니다.

[이전 버전(BEditor)의 소스 코드](https://github.com/b-editor/beutl/tree/old/develop)

## 라이선스

이 프로젝트는 **MIT 라이선스**([LICENSE](https://github.com/b-editor/beutl/blob/main/LICENSE))로 배포됩니다.

**Beutl.FFmpegWorker**는 GPL 라이선스인 FFmpeg와 링크되는 별도의 실행 파일로, **GNU General Public License v3**([LICENSE.GPL](https://github.com/b-editor/beutl/blob/main/LICENSE.GPL))로 배포됩니다. 독립된 프로세스로 실행되어 IPC로 메인 애플리케이션과 통신하므로, 나머지 코드베이스에는 GPL이 적용되지 않습니다.

## 후원자

- ozero
- [darthaunty1](https://www.patreon.com/user/creators?u=89848438)
- [calloc134](https://github.com/calloc134)
- [Bony_Chops](https://github.com/BonyChops)
- [Hayashi Tomonari](https://www.patreon.com/user/creators?u=62872137)
