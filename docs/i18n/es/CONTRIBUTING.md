## Guía para contribuir a Beutl

[English](../../../CONTRIBUTING.md) / [日本語](../ja-JP/CONTRIBUTING.md) / [简体中文](../zh-CN/CONTRIBUTING.md) / [한국어](../ko-KR/CONTRIBUTING.md) / __Español__ / [Deutsch](../de/CONTRIBUTING.md) / [Français](../fr/CONTRIBUTING.md) / [Italiano](../it/CONTRIBUTING.md) / [Polski](../pl/CONTRIBUTING.md) / [Português (Brasil)](../pt-BR/CONTRIBUTING.md) / [Русский](../ru/CONTRIBUTING.md) / [Türkçe](../tr/CONTRIBUTING.md) / [Tiếng Việt](../vi/CONTRIBUTING.md)

¡Gracias por tu interés en contribuir! Esta guía explica cómo preparar una
compilación local, cómo probar y formatear tus cambios, y las convenciones que
seguimos.

### Requisitos previos

- **.NET SDK**: la versión `11.0.100` o posterior está fijada en
  [`global.json`](../../../global.json) (`rollForward: latestFeature`). Instala el
  SDK correspondiente para que la compilación resuelva la misma versión que usa
  la CI.
- **Git**, con la posibilidad de hacer push de una rama de funcionalidad.
- **Node.js 24** o posterior, con **pnpm** o **npm** en el `PATH`, para compilar
  la aplicación (consulta el [runtime de agentes externos](../../development/external-agents.md)).
- FFmpeg **no** es un requisito para compilar: se ejecuta como un proceso
  `Beutl.FFmpegWorker` independiente al que se accede mediante IPC, y se instala
  en tiempo de ejecución.

Beutl tiene dos frameworks de destino: `net11.0` y `net11.0-windows`. Los
destinos exclusivos de Windows se compilan en Windows; en Linux/macOS usa
`-f net11.0` cuando se necesite un único framework.

### Compilar / Probar / Formatear

```bash
dotnet build Beutl.slnx                                            # build
dotnet test Beutl.slnx -f net11.0 --settings coverlet.runsettings  # test
dotnet run build/format.cs                                         # format
./build.sh <Target>                                                # Nuke (same as CI)
```

`dotnet run build/format.cs` es obligatorio en la CI ([Format check](../../../.github/workflows/format-check.yml)),
así que ejecútalo antes de hacer push.

### Ejecución / Depuración

El punto de entrada de la aplicación es el proyecto `src/Beutl`. Ejecútalo con
`./build.sh dev` (`.\build.ps1 dev` en Windows), que selecciona el framework de
destino para la plataforma actual, o con
`dotnet run --project src/Beutl -f net11.0` (`-f net11.0-windows` en Windows).
También puedes establecerlo como proyecto de inicio en tu IDE.

### Pull request

Para evitar duplicar trabajo que quizá ya esté en curso, se recomienda abrir un
issue antes de enviar un PR. Si los cambios son menores, puede que no haga falta
abrir un issue.

Para mantener el historial limpio, **no olvides hacer rebase y force push.**

La plantilla de PR pide una descripción, las áreas afectadas, un plan de pruebas
y los cambios incompatibles, si los hay; por favor, rellénala. Algunas reglas que
la CI y los revisores hacen cumplir:

- **La lógica nueva se entrega con una prueba de NUnit** en `tests/` (por
  ejemplo, `tests/Beutl.UnitTests/`, `tests/SourceGeneratorTest/`).
- **El XAML nuevo usa enlaces compilados** (`x:CompileBindings="True"` +
  `x:DataType`).
- **No cruces la frontera GPL/MIT**: los proyectos MIT no deben tener un
  `ProjectReference` a `Beutl.FFmpegWorker`; solo se accede a él mediante IPC.
- **Indica cuándo los archivos existentes se ven o suenan distinto.** Ese tipo de
  cambio está permitido; descríbelo en la sección de cambios incompatibles de la
  plantilla para que las notas de la versión lo mencionen.

Los requisitos completos de compilación, pruebas, cobertura y arquitectura se
enumeran en los [controles de calidad de desarrollo](../../development/quality-gates.md).
Los cambios de empaquetado que incluyan el worker de FFmpeg también deben seguir
los [requisitos de distribución GPL/MIT](../../development/gpl-mit-boundary.md).

### Diseño de la API pública

Prefiere un diseño claramente mejor antes que conservar por defecto una API
incómoda. Mantén las abstracciones públicas ortogonales y favorece las
interfaces, los puntos de extensión virtuales y las primitivas componibles que
permitan a los autores de plugins cubrir casos de uso fuera de la aplicación
actual.

No añadas adaptadores `[Obsolete]`, tipos `V2` duplicados, parámetros heredados
ni envoltorios de compatibilidad solo para evitar actualizar los puntos de
llamada. Actualiza los puntos de llamada del propio repositorio en el mismo
cambio. Un contrato de extensibilidad ya publicado puede usar un periodo de
obsolescencia solo cuando los mantenedores lo decidan explícitamente y el PR
documente cuándo se eliminará. Cuando la decisión no sea obvia, explícala en el
PR en lugar de elegir en silencio la compatibilidad o una reescritura amplia.

Un miembro añadido a una interfaz pública es abstracto, sin implementación
predeterminada: actualiza las implementaciones del propio repositorio en el
mismo cambio. `PackageApiChecker` informa, al cargarla, de una extensión
compilada para otra versión de Beutl a la que le falte el miembro.
Pasa los servicios del host, como los decodificadores y las fuentes, como
parámetros obligatorios, nunca opcionales. Cuando un método empiece a necesitar
un servicio, cambia su firma en lugar de mantener una forma que funcione sin el
servicio.

### Dónde va el código nuevo

- **`Beutl.Editor`**: lógica de edición sin interfaz de usuario, que puede usar
  un host headless o una prueba sin el shell. Se distribuye en el SDK de
  extensiones, por lo que sus tipos públicos son API pública. Su único tipo de
  view model es la base sin Avalonia de los editores de propiedades
  (`PropertyEditors/`), de la que derivan las extensiones.
- **`Beutl.Editor.Components`**: pestañas de herramientas, vistas del editor y
  sus view models. El SDK no la incluye.
- **`Beutl`** (la aplicación): la composición de lo anterior y lo que solo usa la
  aplicación.

Las pestañas de herramientas y los editores piden a `IEditorContext` interfaces
de capacidad, como `IHistoryNavigator`, en lugar de usar `EditViewModel`.
`EditViewModel` las registra en su registro de servicios
(`EditViewModel.Services.cs`). Añade una capacidad nueva primero como
`internal`; una pública en `Beutl.Editor` pasa a formar parte de la API del SDK.

Cuando muevas un tipo cuyo nombre se guarda, como una extensión o un tipo
serializado, añade `[FormerPersistedName]` con su nombre anterior para que los
diseños, ajustes y archivos guardados lo sigan cargando.

### Alcance del cambio y seguridad de las ramas

Termina los defectos y regresiones que pertenezcan al cambio declarado. Si un
trabajo es realmente independiente o está bloqueado por información que solo
un mantenedor puede proporcionar, describe ese límite explícitamente en lugar de
dejar un TODO sin documentar.

No modifiques archivos existentes en `.github/workflows/` sin la aprobación
explícita de un mantenedor. Nunca hagas force push a `main` ni a `master`; usa
una rama de funcionalidad.

### Mensajes de commit

Seguimos [Conventional Commits](https://www.conventionalcommits.org/):

- `fix:`: corrección de errores
- `feat:`: nueva funcionalidad
- `refactor:`: refactorización que conserva el comportamiento
- `docs:`: documentación

Los cambios incompatibles usan un asunto `feat!:` / `refactor!:` y un pie
`BREAKING CHANGE:` que describe la migración.

### Guía de código

Usamos el [.NET Coding Style](https://github.com/dotnet/runtime/blob/main/docs/coding-guidelines/coding-style.md).

**Implementación de la interfaz de usuario**
- Si el controlador de eventos de un UserControl se vuelve complejo, sepáralo en un Behavior o divide el archivo usando `partial`.

Archivos XAML
- Usa cuatro espacios para la sangría.
- Al añadir propiedades a un control, coloca la primera propiedad en la misma línea que el elemento y alinea todas las propiedades siguientes, en líneas separadas, con la primera.
- Al usar `Binding`, utiliza [enlaces compilados](https://docs.avaloniaui.net/docs/data-binding/compiled-bindings).
```xaml
<UserControl x:CompileBindings="True"
             x:DataType="viewModel:MyViewModel">
    <TextBox Foreground="White"
             MaxWidth="240"
             Text="{Binding Text.Value}" />
</UserControl>
```

### Más documentación

- La [guía de estructura del proyecto](../../development/project-structure.md)
  describe las responsabilidades de los módulos y los límites de dependencias.
- Las [reglas de diseño de la interfaz](../../development/ui-design.md) y las
  [convenciones de texto de la interfaz](../../development/ui-text-conventions.md)
  se aplican a cualquier cambio en la interfaz de usuario.
- Las [guías para autores de extensiones](../../extension-authoring/README.md)
  cubren el renderizado, las pestañas de herramientas, las herramientas MCP y las
  migraciones ante cambios incompatibles. Lee la guía correspondiente antes de
  implementar o actualizar una extensión.
- El empaquetado de materiales o plantillas de objetos para la tienda se
  describe en [paquetes de datos](../../data-packages.md).
