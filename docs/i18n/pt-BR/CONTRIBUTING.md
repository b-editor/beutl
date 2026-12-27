## Diretrizes para contribuir com o Beutl

[English](../../../CONTRIBUTING.md) / [日本語](../ja-JP/CONTRIBUTING.md) / [简体中文](../zh-CN/CONTRIBUTING.md) / [한국어](../ko-KR/CONTRIBUTING.md) / [Español](../es/CONTRIBUTING.md) / [Deutsch](../de/CONTRIBUTING.md) / [Français](../fr/CONTRIBUTING.md) / [Italiano](../it/CONTRIBUTING.md) / [Polski](../pl/CONTRIBUTING.md) / __Português (Brasil)__ / [Русский](../ru/CONTRIBUTING.md) / [Türkçe](../tr/CONTRIBUTING.md) / [Tiếng Việt](../vi/CONTRIBUTING.md)

Obrigado pelo seu interesse em contribuir! Este guia explica como configurar uma
compilação local, como testar e formatar suas alterações e quais convenções seguimos.

### Pré-requisitos

- **SDK do .NET**: a versão `11.0.100` ou mais recente está fixada em
  [`global.json`](../../../global.json) (`rollForward: latestFeature`). Instale o
  SDK correspondente para que a compilação resolva a mesma versão que a CI usa.
- **Git** com a capacidade de enviar (push) um branch de funcionalidade.
- **Node.js 24** ou mais recente, com **pnpm** ou **npm** no `PATH`, para
  compilar o aplicativo (veja o [runtime de agentes externos](../../development/external-agents.md)).
- O FFmpeg **não** é um pré-requisito de compilação: ele é executado como um
  processo separado, `Beutl.FFmpegWorker`, acessado por IPC, e é instalado em
  tempo de execução.

O Beutl tem dois destinos, `net11.0` e `net11.0-windows`. Os destinos exclusivos do
Windows são compilados no Windows; no Linux/macOS, use `-f net11.0` quando for
necessário um único framework.

### Compilar / Testar / Formatar

```bash
dotnet build Beutl.slnx                                            # compilar
dotnet test Beutl.slnx -f net11.0 --settings coverlet.runsettings  # testar
dotnet run build/format.cs                                         # formatar
./build.sh <Target>                                                # Nuke (igual à CI)
```

O `dotnet run build/format.cs` é exigido na CI ([verificação de formato](../../../.github/workflows/format-check.yml)),
então execute-o antes de enviar.

### Executar / Depurar

O ponto de entrada do aplicativo é o projeto `src/Beutl`. Execute-o com
`./build.sh dev` (`.\build.ps1 dev` no Windows), que seleciona o framework de
destino da plataforma atual, ou com
`dotnet run --project src/Beutl -f net11.0` (`-f net11.0-windows` no Windows).
Você também pode defini-lo como projeto de inicialização na sua IDE.

### Pull request

Para evitar duplicar um trabalho que talvez já esteja em andamento, recomenda-se
abrir uma issue antes de enviar um PR. Se as alterações forem pequenas, talvez
não seja necessário abrir uma issue.

Para manter o histórico limpo, **não se esqueça de fazer rebase e force push.**

O modelo de PR pede uma descrição, as áreas afetadas, um plano de testes e
quaisquer alterações incompatíveis. Preencha-o. Algumas regras que a CI e os
revisores aplicam:

- **Toda lógica nova vem com um teste NUnit** em `tests/` (por exemplo,
  `tests/Beutl.UnitTests/`, `tests/SourceGeneratorTest/`).
- **Todo XAML novo usa bindings compilados** (`x:CompileBindings="True"` +
  `x:DataType`).
- **Não cruze a fronteira GPL/MIT**: os projetos MIT não devem ter um
  `ProjectReference` para `Beutl.FFmpegWorker`; acesse-o apenas por IPC.
- **Avise quando arquivos existentes ficarem com aparência ou texto diferente.**
  Esse tipo de alteração é permitido; descreva-a na seção de alterações
  incompatíveis do modelo para que as notas de versão a mencionem.

Os requisitos completos de compilação, testes, cobertura e arquitetura estão
listados nos [critérios de qualidade do desenvolvimento](../../development/quality-gates.md).
Alterações de empacotamento que incluam o worker do FFmpeg também devem seguir os
[requisitos de distribuição GPL/MIT](../../development/gpl-mit-boundary.md).

### Design da API pública

Prefira um design claramente melhor a preservar por padrão uma API desajeitada.
Mantenha as abstrações públicas ortogonais e dê preferência a interfaces, hooks
virtuais e primitivas combináveis que permitam aos autores de plugins oferecer
suporte a casos de uso fora do aplicativo atual.

Não adicione shims `[Obsolete]`, tipos `V2` duplicados, parâmetros legados nem
wrappers de compatibilidade apenas para evitar atualizar os pontos de chamada.
Atualize os pontos de chamada do próprio repositório na mesma alteração. Um
contrato de extensibilidade publicado só pode usar uma janela de descontinuação
quando os mantenedores a escolherem explicitamente e o PR documentar o alvo da
remoção. Quando o trade-off não for óbvio, explique-o no PR em vez de escolher
em silêncio entre compatibilidade e uma reescrita ampla.

Um membro adicionado a uma interface pública é abstrato, sem implementação
padrão: atualize as implementações do próprio repositório na mesma alteração.
O `PackageApiChecker` informa quando uma extensão compilada para outra versão do
Beutl não tem o membro ao ser carregada.
Passe serviços do host, como decodificadores e fontes, como parâmetros
obrigatórios, nunca opcionais. Quando um método passar a precisar de um serviço,
altere a assinatura dele em vez de manter uma forma que funciona sem o serviço.

### Onde vai o código novo

- **`Beutl.Editor`**: lógica de edição sem interface, que um host sem interface
  ou um teste sem o shell pode usar. Ele é distribuído no SDK de extensões, então
  seus tipos públicos são API pública. O único tipo de view model dele é a base
  dos editores de propriedades (`PropertyEditors/`) livre de Avalonia, da qual as
  extensões derivam.
- **`Beutl.Editor.Components`**: abas de ferramentas, views de editor e seus view
  models. O SDK não o inclui.
- **`Beutl`** (o aplicativo): composição dos itens acima e o que só o aplicativo usa.

As abas de ferramentas e os editores pedem ao `IEditorContext` interfaces de
capacidade, como `IHistoryNavigator`, em vez de usar o `EditViewModel`. O
`EditViewModel` as registra no registro de serviços dele (`EditViewModel.Services.cs`).
Adicione uma nova capacidade primeiro como `internal`; uma capacidade pública em
`Beutl.Editor` passa a ser API do SDK.

Quando você mover um tipo cujo nome é salvo, como uma extensão ou um tipo
serializado, adicione `[FormerPersistedName]` com o nome antigo para que layouts,
configurações e arquivos salvos ainda o carreguem.

### Escopo da alteração e segurança dos branches

Conclua os defeitos e as regressões que pertencem à alteração declarada. Se o
trabalho for realmente separado ou estiver bloqueado por informações que só um
mantenedor pode fornecer, descreva esse limite explicitamente em vez de deixar um
TODO sem documentação.

Não altere arquivos existentes em `.github/workflows/` sem a aprovação explícita
de um mantenedor. Nunca faça force push em `main` ou `master`; use um branch de
funcionalidade.

### Mensagens de commit

Seguimos o [Conventional Commits](https://www.conventionalcommits.org/):

- `fix:` — correção de bug
- `feat:` — nova funcionalidade
- `refactor:` — refatoração que preserva o comportamento
- `docs:` — documentação

Alterações incompatíveis usam um assunto `feat!:` / `refactor!:` e um rodapé
`BREAKING CHANGE:` que descreve a migração.

### Diretrizes de código

Usamos o [Estilo de codificação do .NET](https://github.com/dotnet/runtime/blob/main/docs/coding-guidelines/coding-style.md).

**Implementação de UI**
- Se o manipulador de eventos de um UserControl ficar complexo, separe-o em um Behavior ou divida o arquivo usando `partial`.

Arquivos XAML
- Use quatro espaços para a indentação.
- Ao adicionar propriedades a um controle, coloque a primeira propriedade na mesma linha do elemento e alinhe todas as seguintes em linhas separadas com a primeira propriedade.
- Ao usar `Binding`, use [bindings compilados](https://docs.avaloniaui.net/docs/data-binding/compiled-bindings).
```xaml
<UserControl x:CompileBindings="True"
             x:DataType="viewModel:MyViewModel">
    <TextBox Foreground="White"
             MaxWidth="240"
             Text="{Binding Text.Value}" />
</UserControl>
```

### Mais documentação

- O [guia da estrutura do projeto](../../development/project-structure.md) descreve
  as responsabilidades dos módulos e as fronteiras de dependência.
- As [regras de design da interface](../../development/ui-design.md) e as
  [convenções de texto da interface](../../development/ui-text-conventions.md) valem
  para qualquer alteração na interface do usuário.
- Os [guias de criação de extensões](../../extension-authoring/README.md) abordam
  renderização, abas de ferramentas, ferramentas MCP e migrações para alterações
  incompatíveis. Leia o guia correspondente antes de implementar ou atualizar uma extensão.
- O empacotamento de materiais ou de modelos de objetos para a loja é descrito em
  [pacotes de dados](../../data-packages.md).
