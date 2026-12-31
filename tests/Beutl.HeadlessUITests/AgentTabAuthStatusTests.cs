using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Language;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

public sealed class AgentTabAuthStatusTests
{
    [AvaloniaTest]
    public async Task OnlyTheSelectedSignedOutProviderShowsAHint()
    {
        using var ui = new AgentTabPhase5Tests.JapaneseDock();
        var provider = new AgentProviderDescriptor("acp", AgentProviderKind.Acp, "Mock ACP", Environment.ProcessPath!);
        await using var workspace = new AgentTabTestWorkspace
        {
            ProviderDescriptors = [provider, provider with { Id = "other", DisplayName = "Other" }],
            DefaultProviderId = provider.Id
        };
        workspace.Bridge.ModelCatalog = request => [new("model", "Model", "Model", request.ProviderId, [])];
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        model.Prompt = "テスト";
        await model.SendAsync();
        var threadId = workspace.Bridge.OpenedSession!.ThreadId;
        await model.NewThreadAsync();
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 390, 610);
        window.Show();
        var culture = await AgentTabNodeTests.SetCultureOfPostedJobsAsync(CultureInfo.CurrentUICulture);
        try
        {
            HeadlessTestHelpers.Render(6);
            var composer = view.GetVisualDescendants().OfType<AgentComposerView>().Single();
            var hint = composer.FindControl<Grid>("ProviderSignInHint")!;
            var button = composer.FindControl<Button>("ModelButton")!;
            var send = composer.FindControl<Button>("SendButton")!;
            Assert.That(hint.IsEffectivelyVisible, Is.False);

            async Task Report(AgentAuthState state)
            {
                workspace.Bridge.Emit(new AgentAuthStatusChanged(threadId, null, DateTimeOffset.UtcNow, state));
                await HeadlessTestHelpers.WaitUntilAsync(() => workspace.Runtime.GetAuthState(provider.Id) == state
                    && hint.IsEffectivelyVisible == (state == AgentAuthState.Unauthenticated));
                HeadlessTestHelpers.Render(6);
            }

            await Report(AgentAuthState.Unauthenticated);
            var label = composer.FindControl<TextBlock>("ProviderSignInHintText")!;
            Assert.That(label.Text, Is.EqualTo(AgentStrings.ProviderSignInRequired));
            Assert.That(label.IsEffectivelyVisible, Is.True);
            Assert.That(ToolTip.GetTip(hint), Is.EqualTo(string.Format(CultureInfo.CurrentCulture,
                AgentStrings.ProviderSignInHintTooltip, provider.DisplayName)));
            foreach (int width in new[] { 390, 290 })
            {
                window.Width = width;
                HeadlessTestHelpers.Render(6);
                double Left(Control control) => control.TranslatePoint(default, composer)!.Value.X;
                Assert.That(button.Bounds.Width, Is.GreaterThan(40), $"Width {width}");
                Assert.That(Left(button) + button.Bounds.Width, Is.LessThanOrEqualTo(Left(hint)), $"Width {width}");
                Assert.That(Left(hint) + hint.Bounds.Width, Is.LessThanOrEqualTo(Left(send)), $"Width {width}");
            }

            foreach (var choice in model.Providers.Reverse())
            {
                await model.BrowseModelsAsync(choice);
                await model.ChooseModelAsync(model.ModelRows.First(row => row.CanSelect));
                HeadlessTestHelpers.Render(4);
                Assert.That(model.SelectedProvider, Is.EqualTo(choice));
                Assert.That(hint.IsEffectivelyVisible, Is.EqualTo(choice.Descriptor.Id == provider.Id));
            }

            foreach (var state in new[] { AgentAuthState.Unknown, AgentAuthState.Authenticated, AgentAuthState.NotRequired })
            {
                await Report(state);
                await Report(AgentAuthState.Unauthenticated);
            }
            workspace.Bridge.Emit(new AgentSessionStateChanged(threadId, null, DateTimeOffset.UtcNow, AgentSessionState.Closed));
            await HeadlessTestHelpers.WaitUntilAsync(() => !hint.IsEffectivelyVisible);
        }
        finally
        {
            await AgentTabNodeTests.SetCultureOfPostedJobsAsync(culture);
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // A narrow tab or a long language leaves the row under the prompt less room than it wants, and what it then shows is
    // decided from the room there is: the mode's name gives way first, then the scene context's, then the space around the
    // divider and inside the model's button, then the words of the hint, which leaves its icon, and the model's name last.
    // A wider tab never shows less, and never gives the name less room, however long the name is.
    [AvaloniaTest]
    public async Task TheRowWithTheSignInHintGivesWayByTheRoomThereIs()
    {
        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        CultureInfo culture = CultureInfo.CurrentCulture, uiCulture = CultureInfo.CurrentUICulture;
        CultureInfo? defaultCulture = CultureInfo.DefaultThreadCurrentCulture;
        CultureInfo? defaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
        var provider = new AgentProviderDescriptor("acp", AgentProviderKind.Acp, "Gemini CLI", Environment.ProcessPath!);
        await using var workspace = new AgentTabTestWorkspace
        {
            ProviderDescriptors = [provider],
            DefaultProviderId = provider.Id
        };
        // Every beginning of a long name, to pick one that is as long as a case asks for.
        workspace.Bridge.ModelCatalog = request => [.. Enumerable.Range(2, LongModelName.Length - 1).Select(length =>
        {
            string name = LongModelName[..length].TrimEnd();
            return new AgentModelDescriptor($"m{length}", name, name, request.ProviderId, ["high", "xhigh"], null,
                IsProviderDefault: length == 2);
        })];
        // One refused session is enough: every tab of the provider shows the hint after it.
        using var refused = workspace.CreateWorkspace(workspace.Editor);
        await refused.InitializeAsync();
        refused.Prompt = "Test";
        await refused.SendAsync();
        workspace.Bridge.Emit(new AgentAuthStatusChanged(
            workspace.Bridge.OpenedSession!.ThreadId, null, DateTimeOffset.UtcNow, AgentAuthState.Unauthenticated));
        await HeadlessTestHelpers.WaitUntilAsync(() => refused.ShowProviderSignInHint);

        string[] languages = ["en-US", "de-DE", "es-ES", "fr-FR", "it-IT", "ja-JP", "ko-KR", "pl-PL", "pt-BR", "ru-RU", "tr-TR",
            "vi-VN", "zh-CN"];
        // Every value of each condition is in several of the languages, in company that the seed draws.
        var random = new Random(6560);
        T[] Deal<T>(params T[] values)
        {
            T[] dealt = [.. languages.Select((_, index) => values[index % values.Length])];
            random.Shuffle(dealt);
            return dealt;
        }
        var names = Deal((NameLength.Short, null), (NameLength.Short, "high"), (NameLength.JustTooLong, null),
            (NameLength.JustTooLong, "xhigh"), (NameLength.FarTooLong, (string?)null), (NameLength.FarTooLong, "xhigh"));
        var sceneContexts = Deal(true, true, true, false);
        var permissionModes = Deal(0, 1, 2, 3);
        var scales = Deal(1, 1.25, 1.5, 1.75);
        var stages = new HashSet<Stage>();
        for (int i = 0; i < languages.Length; i++)
        {
            var language = CultureInfo.GetCultureInfo(languages[i]);
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = language;
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = language;
            var posted = await AgentTabNodeTests.SetCultureOfPostedJobsAsync(language);
            try
            {
                var shown = new RowCase(languages[i], names[i].Item1, names[i].Item2, sceneContexts[i], permissionModes[i], scales[i]);
                await CheckRowAsync(workspace, shown, stages);
            }
            finally
            {
                await AgentTabNodeTests.SetCultureOfPostedJobsAsync(posted);
                CultureInfo.DefaultThreadCurrentCulture = defaultCulture;
                CultureInfo.DefaultThreadCurrentUICulture = defaultUiCulture;
                CultureInfo.CurrentCulture = culture;
                CultureInfo.CurrentUICulture = uiCulture;
            }
        }
        // Each step of the row shows somewhere, so none of them is left out.
        Assert.That(stages, Is.EquivalentTo(new Stage[]
        {
            new(Mode: true, Scene: true, Tight: false, Words: true),
            new(Mode: false, Scene: true, Tight: false, Words: true),
            new(Mode: false, Scene: false, Tight: false, Words: true),
            new(Mode: false, Scene: false, Tight: true, Words: true),
            new(Mode: false, Scene: false, Tight: true, Words: false),
        }));
    }

    private const string LongModelName = "Gemini 3 Pro Preview (extended context)";

    private enum NameLength { Short, JustTooLong, FarTooLong }

    private readonly record struct RowCase(string Language, NameLength Name, string? Effort, bool SceneContext, int PermissionMode,
        double Scale);

    // What the row shows of what it can give up.
    private readonly record struct Stage(bool Mode, bool Scene, bool Tight, bool Words);

    // The row at the widths of a tab: every 24, around those where a wide tab begins to claim room, and every one around each
    // change of what the row shows.
    private static async Task CheckRowAsync(AgentTabTestWorkspace workspace, RowCase shown, HashSet<Stage> stages)
    {
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        await model.NewThreadAsync();
        model.IncludeSceneContext = shown.SceneContext;
        await model.SetPermissionModeAsync(model.PermissionModes[shown.PermissionMode]);
        await model.BrowseModelsAsync(model.Providers.Single());
        async Task ChooseAsync(int length)
        {
            await model.ChooseModelAsync(model.ModelRows.Single(row => row.Model.Id == $"m{length}"));
            if (shown.Effort is not null)
                await model.ChooseEffortAsync(model.ModelEfforts.Single(row => row.Value == shown.Effort));
        }
        await ChooseAsync(LongModelName.Length);

        var view = new AgentTabView { DataContext = model };
        // The thread bar and the empty state change nothing about the width of the row, and would be laid out at every width.
        view.FindControl<AgentThreadBar>("ThreadBar")!.IsVisible = false;
        view.FindControl<ScrollViewer>("EmptyStateScroll")!.IsVisible = false;
        view.FindControl<Grid>("EmptyStateFooter")!.IsVisible = false;
        var composer = view.FindControl<AgentComposerView>("Composer")!;
        var separator = composer.FindControl<Border>("SceneContextSeparator")!;
        var button = composer.FindControl<Button>("ModelButton")!;
        // The space around the divider and inside the model's button, before any of it is given up.
        double space = separator.Margin.Left + button.Padding.Left;
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 1100, 610);
        window.SetRenderScaling(shown.Scale);
        window.Show();
        try
        {
            Assert.That(window.RenderScaling, Is.EqualTo(shown.Scale), shown.ToString());
            var dock = (Border)window.Content!;
            dock.HorizontalAlignment = HorizontalAlignment.Left;
            var picker = composer.FindControl<AgentPermissionModePicker>("PermissionPicker")!;
            var leading = picker.GetVisualParent<StackPanel>()!;
            var scene = composer.FindControl<TextBlock>("SceneContextLabel")!;
            var modelName = composer.FindControl<TextBlock>("ShortModelLabel")!;
            var effort = composer.FindControl<TextBlock>("ReasoningEffortLabel")!;
            var hint = composer.FindControl<Grid>("ProviderSignInHint")!;
            var words = composer.FindControl<TextBlock>("ProviderSignInHintText")!;
            var send = composer.FindControl<Button>("SendButton")!;
            // The dock adds its border and padding to the width of the tab.
            void Resize(int width)
            {
                dock.Width = width + 18;
                window.UpdateLayout();
                Assert.That(view.Bounds.Width, Is.EqualTo(width).Within(1), shown.ToString());
            }
            double NaturalWidth(TextBlock like, string text)
            {
                var probe = new TextBlock
                {
                    Text = text,
                    FontFamily = like.FontFamily,
                    FontSize = like.FontSize,
                    FontWeight = like.FontWeight
                };
                probe.Measure(Size.Infinity);
                return probe.DesiredSize.Width;
            }

            // The room that the name gets, which shows in the width it was measured with, not only in how much of it is cut.
            double Room() => LayoutInformation.GetPreviousMeasureConstraint(modelName)!.Value.Width;

            // A tab far wider than anything needs gives the name all the room that the button holds.
            const int Wide = 1000;
            Resize(Wide);
            Assert.That(words.Text, Is.EqualTo(AgentStrings.ProviderSignInRequired), shown.ToString());
            double limit = Room();
            int LengthOver(double width) => Enumerable.Range(2, LongModelName.Length - 1)
                .First(length => NaturalWidth(modelName, LongModelName[..length].TrimEnd()) > width);
            int length = shown.Name switch
            {
                NameLength.Short => LengthOver(limit / 2),
                NameLength.JustTooLong => LengthOver(limit),
                _ => LongModelName.Length
            };
            await ChooseAsync(length);
            Resize(Wide);
            double natural = NaturalWidth(modelName, modelName.Text!);
            Assert.That(natural, shown.Name == NameLength.Short ? Is.LessThan(limit)
                : shown.Name == NameLength.JustTooLong ? Is.GreaterThan(limit) : Is.GreaterThan(limit + 30), shown.ToString());
            Assert.That(effort.IsVisible, Is.EqualTo(shown.Effort is not null), shown.ToString());
            double widestName = modelName.Bounds.Width;
            double wordsRoom = NaturalWidth(words, words.Text!) + hint.ColumnSpacing;
            double sceneRoom = NaturalWidth(scene, scene.Text!) + ((StackPanel)scene.Parent!).Spacing;

            var samples = new SortedDictionary<int, (Stage Stage, double Name)>();
            Stage Show(int width)
            {
                if (samples.TryGetValue(width, out var known))
                    return known.Stage;
                Resize(width);
                string at = $"{shown} at {width}";
                double Left(Control control) => control.TranslatePoint(default, composer)!.Value.X;
                bool mode = picker.GetVisualDescendants().OfType<TextBlock>()
                    .Single(block => block.Classes.Contains("agent-permission-label")).IsEffectivelyVisible;
                var stage = new Stage(mode, scene.IsEffectivelyVisible, separator.Margin.Left + button.Padding.Left < space,
                    words.IsEffectivelyVisible);
                double free = Left(button) - (Left(leading) + leading.Bounds.Width) - 4;

                Assert.That(stage.Words && words.TextLayout.TextLines.Any(line => line.HasCollapsed), Is.False, $"{at}: cut words");
                if (!stage.Words)
                    Assert.That(free, Is.LessThan(wordsRoom + 1), $"{at}: there is room for the words");
                if (stage.Words && shown.SceneContext && !stage.Scene)
                {
                    Assert.That(free, Is.LessThan(sceneRoom + composer.RoomTakenByWiderTab + 1),
                        $"{at}: there is room for the scene context's name");
                }
                Assert.That(!stage.Mode || ((stage.Scene || !shown.SceneContext) && stage.Words), Is.True,
                    $"{at}: the mode's name gives way first");
                Assert.That(!stage.Scene || stage.Words, Is.True, $"{at}: the scene context's name gives way before the words");
                Assert.That(!stage.Tight || (!stage.Mode && !stage.Scene), Is.True, $"{at}: the names give way before the space");
                Assert.That(stage.Words || stage.Tight, Is.True, $"{at}: the space gives way before the words");
                // The model's name is shortened last: while the words show, the row takes nothing of it. One that is longer than
                // the button holds is cut in every tab, so for it that means as wide as in the widest one.
                if (stage.Words)
                {
                    Assert.That(modelName.Bounds.Width, Is.GreaterThan(widestName - 0.5), $"{at}: the model's name is shortened last");
                    if (shown.Name == NameLength.Short)
                        Assert.That(modelName.TextLayout.TextLines.Any(line => line.HasCollapsed), Is.False, $"{at}: cut name");
                }
                // The room must not shrink as the tab grows, so no tab gives more of it than a wide one.
                Assert.That(Room(), Is.LessThan(limit + 0.5), $"{at}: a narrower tab gives the name more room than a wide one");
                Assert.That(Left(leading) + leading.Bounds.Width, Is.LessThanOrEqualTo(Left(button) + 0.5), at);
                Assert.That(Left(button) + button.Bounds.Width, Is.LessThanOrEqualTo(Left(hint) + 0.5), at);
                Assert.That(Left(hint) + hint.Bounds.Width, Is.LessThanOrEqualTo(Left(send) + 0.5), at);
                samples.Add(width, (stage, modelName.Bounds.Width));
                return stage;
            }
            void Between(int narrow, int wide)
            {
                if (wide - narrow < 2 || Show(narrow) == Show(wide))
                    return;
                int middle = (narrow + wide) / 2;
                Show(middle);
                Between(narrow, middle);
                Between(middle, wide);
            }

            int[] widths = [.. Enumerable.Range(0, 18).Select(step => 256 + step * 24).Concat([513, 514, 549, 550, 666])
                .Distinct().Order()];
            foreach (int width in widths)
                Show(width);
            for (int i = 1; i < widths.Length; i++)
                Between(widths[i - 1], widths[i]);

            (int Width, Stage Stage, double Name) previous = default;
            foreach (var (width, (stage, name)) in samples)
            {
                if (previous.Width > 0)
                {
                    string at = $"{shown} from {previous.Width} to {width}";
                    Assert.That(stage.Mode || !previous.Stage.Mode, Is.True, $"{at}: shows less than a narrower tab");
                    Assert.That(stage.Scene || !previous.Stage.Scene, Is.True, $"{at}: shows less than a narrower tab");
                    Assert.That(!stage.Tight || previous.Stage.Tight, Is.True, $"{at}: is tighter than a narrower tab");
                    Assert.That(stage.Words || !previous.Stage.Words, Is.True, $"{at}: shows less than a narrower tab");
                    Assert.That(name, Is.GreaterThanOrEqualTo(previous.Name - 0.5), $"{at}: the name gets less than in a narrower tab");
                }
                if (shown.SceneContext)
                    stages.Add(stage);
                previous = (width, stage, name);
            }
            Assert.That(previous.Stage.Words, Is.True, $"{shown}: the words fit the widest tab");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }
}
