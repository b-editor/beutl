## Beutl 기여 가이드라인

[English](../../../CONTRIBUTING.md) / [日本語](../ja-JP/CONTRIBUTING.md) / [简体中文](../zh-CN/CONTRIBUTING.md) / __한국어__ / [Español](../es/CONTRIBUTING.md) / [Deutsch](../de/CONTRIBUTING.md) / [Français](../fr/CONTRIBUTING.md) / [Italiano](../it/CONTRIBUTING.md) / [Polski](../pl/CONTRIBUTING.md) / [Português (Brasil)](../pt-BR/CONTRIBUTING.md) / [Русский](../ru/CONTRIBUTING.md) / [Türkçe](../tr/CONTRIBUTING.md) / [Tiếng Việt](../vi/CONTRIBUTING.md)

기여에 관심을 가져 주셔서 감사합니다! 이 가이드에서는 로컬 빌드를 준비하는 방법, 변경 사항을 테스트하고 포맷하는 방법, 그리고 우리가 따르는 규칙을 설명합니다.

### 사전 준비

- **.NET SDK** — [`global.json`](../../../global.json)에 `11.0.100` 이상 버전으로 고정되어 있습니다(`rollForward: latestFeature`). 빌드가 CI와 같은 버전을 사용하도록 이에 맞는 SDK를 설치하세요.
- 기능 브랜치를 푸시할 수 있는 **Git**.
- 앱을 빌드하려면 `PATH`에 **Node.js 24** 이상과 **pnpm** 또는 **npm**이 있어야 합니다([외부 에이전트 런타임](../../development/external-agents.md) 참고).
- FFmpeg는 빌드에 필요하지 **않습니다**. FFmpeg는 IPC로 통신하는 별도의 `Beutl.FFmpegWorker` 프로세스에서 실행되며, 런타임에 설치됩니다.

Beutl은 `net11.0`과 `net11.0-windows`를 함께 대상으로 합니다. Windows 전용 대상은 Windows에서 빌드되며, Linux/macOS에서 단일 프레임워크가 필요한 경우에는 `-f net11.0`을 사용하세요.

### 빌드 / 테스트 / 포맷

```bash
dotnet build Beutl.slnx                                            # build
dotnet test Beutl.slnx -f net11.0 --settings coverlet.runsettings  # test
dotnet run build/format.cs                                         # format
./build.sh <Target>                                                # Nuke (same as CI)
```

`dotnet run build/format.cs`는 CI([Format check](../../../.github/workflows/format-check.yml))에서 검사하므로 푸시하기 전에 실행하세요.

### 실행 / 디버깅

애플리케이션의 진입점은 `src/Beutl` 프로젝트입니다. 현재 플랫폼에 맞는 대상 프레임워크를 선택해 주는 `./build.sh dev`(Windows에서는 `.\build.ps1 dev`)로 실행하거나, `dotnet run --project src/Beutl -f net11.0`(Windows에서는 `-f net11.0-windows`)으로 실행하세요. IDE에서 시작 프로젝트로 지정해도 됩니다.

### 풀 리퀘스트

이미 진행 중일 수 있는 작업과 중복되지 않도록, PR을 제출하기 전에 이슈를 먼저 여는 것을 권장합니다. 변경 사항이 사소하다면 이슈를 열지 않아도 됩니다.

커밋 기록을 깔끔하게 유지하기 위해 **리베이스와 강제 푸시(force push)를 잊지 마세요.**

PR 템플릿에는 설명, 영향을 받는 영역, 테스트 계획, 호환성을 깨는 변경 사항(breaking changes)을 적는 항목이 있으니 빠짐없이 작성해 주세요. CI와 리뷰어가 확인하는 몇 가지 규칙은 다음과 같습니다.

- **새 로직에는 NUnit 테스트를 함께 추가합니다.** 테스트는 `tests/` 아래(예: `tests/Beutl.UnitTests/`, `tests/SourceGeneratorTest/`)에 둡니다.
- **새 XAML에는 컴파일된 바인딩을 사용합니다**(`x:CompileBindings="True"` + `x:DataType`).
- **GPL/MIT 경계를 넘지 마세요.** MIT 프로젝트는 `Beutl.FFmpegWorker`에 대한 `ProjectReference`를 가져서는 안 되며, IPC로만 접근해야 합니다.
- **기존 파일의 모양이나 소리가 달라진다면 밝혀 주세요.** 이러한 변경 자체는 허용되지만, 릴리스 노트에 언급될 수 있도록 템플릿의 breaking changes 항목에 설명해야 합니다.

빌드, 테스트, 커버리지, 아키텍처에 관한 전체 요구 사항은 [개발 품질 게이트](../../development/quality-gates.md)에 정리되어 있습니다. FFmpeg 워커를 포함하는 패키징 변경은 [GPL/MIT 배포 요구 사항](../../development/gpl-mit-boundary.md)도 따라야 합니다.

### 공개 API 설계

어색한 API를 관성적으로 유지하기보다는 확실히 더 나은 설계를 택하세요. 공개 추상화는 서로 직교하도록 유지하고, 플러그인 작성자가 현재 애플리케이션 밖의 사용 사례까지 지원할 수 있도록 인터페이스, 가상 훅, 조합 가능한 기본 요소를 우선적으로 사용하세요.

호출 지점을 고치는 수고를 피하려는 목적만으로 `[Obsolete]` 심, 중복된 `V2` 타입, 레거시 매개변수, 호환성 래퍼를 추가하지 마세요. 저장소 안의 호출 지점은 같은 변경에서 함께 수정하세요. 이미 공개된 확장성 계약은 메인테이너가 명시적으로 결정하고 PR에 제거 시점을 문서화한 경우에만 사용 중단(deprecation) 기간을 둘 수 있습니다. 트레이드오프가 명확하지 않을 때는 호환성 유지나 대대적인 재작성 중 하나를 말없이 택하지 말고 PR에서 설명하세요.

공개 인터페이스에 추가하는 멤버는 기본 구현이 없는 추상 멤버로 만듭니다. 저장소 안의 구현은 같은 변경에서 함께 수정하세요. 다른 Beutl 버전용으로 빌드되어 해당 멤버가 없는 확장 기능은 로드될 때 `PackageApiChecker`가 보고합니다.
디코더나 폰트 같은 호스트 서비스는 선택적 매개변수가 아닌 필수 매개변수로 전달하세요. 메서드에 서비스가 필요해지면, 서비스 없이도 동작하는 형태를 남겨 두지 말고 시그니처를 변경하세요.

### 새 코드를 둘 위치

- **`Beutl.Editor`**: UI가 없는 편집 로직으로, 헤드리스 호스트나 셸 없이 실행되는 테스트에서 사용할 수 있습니다. 확장 SDK에 포함되므로 이 프로젝트의 공개 타입은 공개 API입니다. 여기에 두는 유일한 뷰 모델은 확장 기능이 상속하는, Avalonia에 의존하지 않는 속성 편집기의 기반 클래스(`PropertyEditors/`)입니다.
- **`Beutl.Editor.Components`**: 도구 탭, 편집기 뷰와 그 뷰 모델. SDK에는 포함되지 않습니다.
- **`Beutl`**(앱): 위 프로젝트들의 조합과 앱에서만 사용하는 것.

도구 탭과 편집기는 `EditViewModel`을 사용하는 대신 `IEditorContext`에 `IHistoryNavigator` 같은 기능 인터페이스를 요청합니다. `EditViewModel`은 이러한 인터페이스를 서비스 레지스트리(`EditViewModel.Services.cs`)에 등록합니다. 새 기능은 우선 `internal`로 추가하세요. `Beutl.Editor`의 공개 기능은 SDK API가 됩니다.

확장 기능이나 직렬화되는 타입처럼 이름이 저장되는 타입을 옮길 때는, 저장된 레이아웃, 설정, 파일에서 계속 불러올 수 있도록 이전 이름을 담은 `[FormerPersistedName]`을 추가하세요.

### 변경 범위와 브랜치 안전

명시한 변경에 속하는 결함과 회귀는 끝까지 해결하세요. 작업이 실제로 별개이거나 메인테이너만 제공할 수 있는 정보 때문에 막혀 있다면, 문서화되지 않은 TODO를 남기지 말고 그 경계를 명확히 설명하세요.

메인테이너의 명시적인 승인 없이 `.github/workflows/` 아래의 기존 파일을 변경하지 마세요. `main`이나 `master`에는 절대 강제 푸시하지 말고 기능 브랜치를 사용하세요.

### 커밋 메시지

[Conventional Commits](https://www.conventionalcommits.org/)를 따릅니다.

- `fix:` — 버그 수정
- `feat:` — 새 기능
- `refactor:` — 동작을 유지하는 리팩터링
- `docs:` — 문서

호환성을 깨는 변경은 `feat!:` / `refactor!:` 제목을 사용하고, 마이그레이션 방법을 설명하는 `BREAKING CHANGE:` 푸터를 붙입니다.

### 코드 가이드라인

[.NET 코딩 스타일](https://github.com/dotnet/runtime/blob/main/docs/coding-guidelines/coding-style.md)을 사용합니다.

**UI 구현**
- UserControl의 이벤트 핸들러가 복잡해지면 Behavior로 분리하거나 `partial`을 사용해 파일을 나누세요.

XAML 파일
- 들여쓰기에는 공백 4칸을 사용하세요.
- 컨트롤에 속성을 추가할 때는 첫 번째 속성을 요소와 같은 줄에 두고, 이후의 속성은 각각 별도의 줄에 첫 번째 속성과 정렬해 배치하세요.
- `Binding`을 사용할 때는 [컴파일된 바인딩](https://docs.avaloniaui.net/docs/data-binding/compiled-bindings)을 사용하세요.
```xaml
<UserControl x:CompileBindings="True"
             x:DataType="viewModel:MyViewModel">
    <TextBox Foreground="White"
             MaxWidth="240"
             Text="{Binding Text.Value}" />
</UserControl>
```

### 추가 문서

- [프로젝트 구조 가이드](../../development/project-structure.md)에서는 각 모듈의 책임과 의존성 경계를 설명합니다.
- 화면을 변경할 때는 [UI 디자인 규칙](../../development/ui-design.md)과 [UI 텍스트 규칙](../../development/ui-text-conventions.md)을 따라 주세요.
- [확장 기능 작성 가이드](../../extension-authoring/README.md)에서는 렌더링, 도구 탭, MCP 도구, 호환성을 깨는 변경에 대한 마이그레이션을 다룹니다. 확장 기능을 구현하거나 업데이트하기 전에 해당하는 가이드를 읽어 주세요.
- 스토어용 소재나 오브젝트 템플릿을 패키징하는 방법은 [데이터 패키지](../../data-packages.md)에서 설명합니다.
