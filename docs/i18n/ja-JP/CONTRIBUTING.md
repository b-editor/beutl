## Beutlへの貢献についてのガイドライン

[English](../../../CONTRIBUTING.md) / __日本語__ / [简体中文](../zh-CN/CONTRIBUTING.md) / [한국어](../ko-KR/CONTRIBUTING.md) / [Español](../es/CONTRIBUTING.md) / [Deutsch](../de/CONTRIBUTING.md) / [Français](../fr/CONTRIBUTING.md) / [Italiano](../it/CONTRIBUTING.md) / [Polski](../pl/CONTRIBUTING.md) / [Português (Brasil)](../pt-BR/CONTRIBUTING.md) / [Русский](../ru/CONTRIBUTING.md) / [Türkçe](../tr/CONTRIBUTING.md) / [Tiếng Việt](../vi/CONTRIBUTING.md)

貢献に興味を持っていただきありがとうございます。このガイドでは、ローカルでのビルド方法、テストとフォーマットの手順、そして従っている規約について説明します。

### 前提条件

- **.NET SDK** — [`global.json`](../../../global.json) で `11.0.100` 以上に固定されています（`rollForward: latestFeature`）。CI と同じバージョンが解決されるよう、対応する SDK をインストールしてください。
- 機能ブランチをプッシュできる **Git**。
- アプリのビルドには、`PATH` 上の **Node.js 24** 以上と **pnpm** または **npm** が必要です（詳しくは[外部エージェントのランタイム](../../development/external-agents.md)を参照してください）。
- FFmpeg はビルドの前提条件では**ありません**。`Beutl.FFmpegWorker` という別プロセスとして IPC 経由で動作し、実行時にインストールされます。

Beutl は `net11.0` と `net11.0-windows` をデュアルターゲットにしています。Windows 専用ターゲットは Windows でビルドされます。Linux/macOS で単一フレームワークが必要な場合は `-f net11.0` を使ってください。

### ビルド / テスト / フォーマット

```bash
dotnet build Beutl.slnx                                            # ビルド
dotnet test Beutl.slnx -f net11.0 --settings coverlet.runsettings  # テスト
dotnet run build/format.cs                                         # フォーマット
./build.sh <Target>                                                # Nuke (CI と同等)
```

`dotnet run build/format.cs` は CI ([Format check](../../../.github/workflows/format-check.yml)) で強制されるため、プッシュ前に実行してください。

### 実行 / デバッグ

アプリのエントリーポイントは `src/Beutl` プロジェクトです。現在のプラットフォームに合うターゲットフレームワークを選ぶ `./build.sh dev`（Windows では `.\build.ps1 dev`）、または `dotnet run --project src/Beutl -f net11.0`（Windows では `-f net11.0-windows`）で実行できます。IDE でスタートアッププロジェクトに設定することもできます。

### Pull request

既に作業中である可能性もあるので、PRを送る前にIssueを開くことをおすすめします。変更内容が少ない場合はIssueを開かなくても良いです。

履歴を見やすくするために**リベースと強制プッシュを忘れないで下さい。**

PRテンプレートでは概要・影響範囲・テスト計画・破壊的変更の記入を求めています。CI とレビュアーが強制するルールは以下の通りです。

- **新しいロジックには NUnit テストを付ける** — `tests/` 配下（例: `tests/Beutl.UnitTests/`、`tests/SourceGeneratorTest/`）。
- **新しい XAML はコンパイル済みバインディングを使う**（`x:CompileBindings="True"` + `x:DataType`）。
- **GPL/MIT の境界を越えない** — MIT プロジェクトは `Beutl.FFmpegWorker` への `ProjectReference` を持たず、IPC 経由でのみアクセスします。
- **既存のファイルの見た目や音が変わる場合は書く** — そうした変更は認めます。リリースノートに載るよう、テンプレートの破壊的変更の欄に書いてください。

ビルド、テスト、カバレッジ、アーキテクチャに関する要件は、
[開発品質ゲート](../../development/quality-gates.md)にまとめています。
FFmpeg worker を含む配布物を変更する場合は、
[GPL/MIT 配布要件](../../development/gpl-mit-boundary.md)にも従ってください。

### 公開 API の設計

明確に優れた設計がある場合、扱いにくい API の互換性維持を既定の選択にはしません。
公開抽象は直交性を保ち、現在のアプリケーションが想定していない用途にもプラグイン作者が
対応できるよう、インターフェイス、仮想フック、合成可能なプリミティブを優先してください。

既存の呼び出し元を更新しないためだけに、`[Obsolete]` shim、重複した `V2` 型、
legacy パラメーター、互換ラッパーを追加しないでください。ツリー内の呼び出し元は同じ変更で
更新します。公開済みの拡張契約に廃止猶予を設ける場合は、メンテナーが明示的に選択し、
PR に削除時期を記載する必要があります。判断が自明でない場合は、互換性維持または大規模な
書き換えを黙って選ばず、PR でトレードオフを説明してください。

公開インターフェイスに足すメンバーは、既定の実装を持たない抽象メンバーにし、
ツリー内の実装を同じ変更で更新します。別のバージョンの Beutl 向けにビルドされ、
そのメンバーを実装していない拡張機能は、読み込むときに `PackageApiChecker` が報告します。デコーダーやフォントのような
ホストのサービスは、省略可能な引数ではなく必須の引数で受け取ります。メソッドが
新しくサービスを必要とするときは、サービスなしで動く形を残さずにシグネチャを変えます。

### 新しいコードの置き場所

- **`Beutl.Editor`**: UI を持たない編集ロジックです。ヘッドレスのホストや、シェルを使わないテストからも
  使えます。拡張機能の SDK に含まれるため、public の型は公開 API になります。ビューモデルは、拡張機能が
  継承するプロパティエディターの基底（`PropertyEditors/`、Avalonia を使いません）だけを置きます。
- **`Beutl.Editor.Components`**: ツールタブ、エディターのビュー、それらのビューモデルです。SDK には含まれません。
- **`Beutl`**（アプリ）: これらの組み立てと、アプリだけが使うものです。

ツールタブやエディターは、`EditViewModel` を使わずに、`IEditorContext` から `IHistoryNavigator` のような
能力インターフェイスを受け取ります。能力は `EditViewModel` がサービスのレジストリ（`EditViewModel.Services.cs`）に
登録します。新しい能力はまず `internal` で追加してください。`Beutl.Editor` で public にすると SDK の API に加わります。

名前が保存される型（拡張機能やシリアライズされる型）を移すときは、古い名前を `[FormerPersistedName]` で
付けてください。保存済みのレイアウト、設定、ファイルから引き続き読み込めます。

### 変更範囲とブランチの安全性

変更範囲に含まれる欠陥や回帰は同じ変更内で完了してください。別の機能に属する作業、または
メンテナーだけが提供できる情報によってブロックされている作業は、未説明の TODO として残さず、
その境界を明記してください。

`.github/workflows/` 配下の既存ファイルは、メンテナーの明示的な承認なしに変更しないでください。
`main` または `master` を force-push せず、feature branch を使用してください。

### コミットメッセージ

[Conventional Commits](https://www.conventionalcommits.org/) に従います。

- `fix:` — バグ修正
- `feat:` — 新機能
- `refactor:` — 挙動を変えないリファクタリング
- `docs:` — ドキュメント

破壊的変更は `feat!:` / `refactor!:` のサブジェクトと、移行方法を記した `BREAKING CHANGE:` フッターを使います。

### コードガイドライン

[.NETのコードスタイル](https://github.com/dotnet/runtime/blob/main/docs/coding-guidelines/coding-style.md)を使います。

**UIの実装**
- UserControlのイベントハンドラが複雑になる場合は、Behaviorに分けるか、
  `partial`でファイルを分割してください。

XAMLファイル
- インデントは4つのスペースにして下さい。
- コントロールにプロパティを追加する場合、
  最初のプロパティは項目と同じ行に配置し、
  残りのすべてのプロパティは最初のプロパティに合わせて別の行に配置します。
- `Binding`を使う場合、[コンパイル済みのバインディング](https://docs.avaloniaui.net/docs/data-binding/compiled-bindings)を使用して下さい。
```xaml
<UserControl x:CompileBindings="True"
             x:DataType="viewModel:MyViewModel">
    <TextBox Foreground="White"
             MaxWidth="240"
             Text="{Binding Text.Value}" />
</UserControl>
```

### その他のドキュメント

- [プロジェクト構成ガイド](../../development/project-structure.md)には、各モジュールの責務と依存境界をまとめています。
- 画面を変更するときは、[UI デザインルール](../../development/ui-design.md)と
  [UI テキスト規約](../../development/ui-text-conventions.md)に従ってください。
- [拡張機能作者向けガイド](../../extension-authoring/README.md)では、レンダリング、ツールタブ、MCP ツール、
  破壊的変更に伴う移行を扱っています。拡張機能を実装または更新する前に、該当するガイドを確認してください。
- ストア向けの素材パッケージやオブジェクトテンプレートのパッケージ化は、
  [データパッケージ](../../data-packages.md)で説明しています。
