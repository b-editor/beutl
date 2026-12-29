using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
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
    // decided from the room there is: the mode's name gives way first, then the scene context's, then the words of the hint,
    // which leaves its icon, and the model's name last.
    [AvaloniaTest]
    public async Task TheRowWithTheSignInHintGivesWayByTheRoomThereIs()
    {
        using var theme = AgentTabViewTests.UseDockTheme(ThemeVariant.Dark);
        CultureInfo culture = CultureInfo.CurrentCulture, uiCulture = CultureInfo.CurrentUICulture;
        CultureInfo? defaultCulture = CultureInfo.DefaultThreadCurrentCulture;
        CultureInfo? defaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
        foreach (string name in new[] { "en-US", "de-DE", "es-ES", "fr-FR", "it-IT", "ja-JP", "ko-KR", "pl-PL", "pt-BR",
            "ru-RU", "tr-TR", "vi-VN", "zh-CN" })
        {
            var language = CultureInfo.GetCultureInfo(name);
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = language;
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = language;
            var posted = await AgentTabNodeTests.SetCultureOfPostedJobsAsync(language);
            try
            {
                await CheckRowAsync(name);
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
    }

    private static async Task CheckRowAsync(string language)
    {
        var provider = new AgentProviderDescriptor("acp", AgentProviderKind.Acp, "Gemini CLI", Environment.ProcessPath!);
        await using var workspace = new AgentTabTestWorkspace
        {
            ProviderDescriptors = [provider],
            DefaultProviderId = provider.Id
        };
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        model.Prompt = "Test";
        await model.SendAsync();
        var view = new AgentTabView { DataContext = model };
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 290, 610);
        window.Show();
        try
        {
            workspace.Bridge.Emit(new AgentAuthStatusChanged(
                workspace.Bridge.OpenedSession!.ThreadId, null, DateTimeOffset.UtcNow, AgentAuthState.Unauthenticated));
            await HeadlessTestHelpers.WaitUntilAsync(() => model.ShowProviderSignInHint);
            HeadlessTestHelpers.Render(4);
            var composer = view.GetVisualDescendants().OfType<AgentComposerView>().Single();
            var leading = composer.FindControl<AgentPermissionModePicker>("PermissionPicker")!.GetVisualParent<StackPanel>()!;
            var scene = composer.FindControl<TextBlock>("SceneContextLabel")!;
            var button = composer.FindControl<Button>("ModelButton")!;
            var modelName = composer.FindControl<TextBlock>("ShortModelLabel")!;
            var hint = composer.FindControl<Grid>("ProviderSignInHint")!;
            var words = composer.FindControl<TextBlock>("ProviderSignInHintText")!;
            var send = composer.FindControl<Button>("SendButton")!;
            Assert.That(words.Text, Is.EqualTo(AgentStrings.ProviderSignInRequired), language);
            double Left(Control control) => control.TranslatePoint(default, composer)!.Value.X;
            var probe = new TextBlock
            {
                Text = words.Text,
                FontFamily = words.FontFamily,
                FontSize = words.FontSize,
                FontWeight = words.FontWeight
            };
            probe.Measure(Size.Infinity);
            double wordsRoom = probe.DesiredSize.Width + hint.ColumnSpacing;

            (bool Mode, bool Scene, bool Words, double Model) previous = default;
            for (int width = 290; width <= 700; width += 10)
            {
                window.Width = width;
                HeadlessTestHelpers.Render(3);
                string at = $"{language} at {width}";
                bool mode = composer.FindControl<AgentPermissionModePicker>("PermissionPicker")!.GetVisualDescendants()
                    .OfType<TextBlock>().Single(block => block.Classes.Contains("agent-permission-label")).IsEffectivelyVisible;
                var shown = (Mode: mode, Scene: scene.IsEffectivelyVisible, Words: words.IsEffectivelyVisible,
                    Model: modelName.Bounds.Width);
                bool nameCut = modelName.TextLayout.TextLines.Any(line => line.HasCollapsed);

                Assert.That(shown.Words && words.TextLayout.TextLines.Any(line => line.HasCollapsed), Is.False, $"{at}: cut words");
                double room = Left(button) - (Left(leading) + leading.Bounds.Width) - 4;
                if (!shown.Words)
                    Assert.That(room, Is.LessThan(wordsRoom + 1), $"{at}: there is room for the words");
                Assert.That(!shown.Mode || (shown.Scene && shown.Words), Is.True, $"{at}: the mode's name gives way first");
                Assert.That(!shown.Scene || shown.Words, Is.True, $"{at}: the scene context's name gives way before the words");
                Assert.That(!nameCut || !shown.Words, Is.True, $"{at}: the model's name is shortened last");
                Assert.That(shown.Mode || !previous.Mode, Is.True, $"{at}: shows less than a narrower tab");
                Assert.That(shown.Scene || !previous.Scene, Is.True, $"{at}: shows less than a narrower tab");
                Assert.That(shown.Words || !previous.Words, Is.True, $"{at}: shows less than a narrower tab");
                Assert.That(shown.Model, Is.GreaterThanOrEqualTo(previous.Model - 0.5), $"{at}: shows less than a narrower tab");
                Assert.That(Left(leading) + leading.Bounds.Width, Is.LessThanOrEqualTo(Left(button) + 0.5), at);
                Assert.That(Left(button) + button.Bounds.Width, Is.LessThanOrEqualTo(Left(hint) + 0.5), at);
                Assert.That(Left(hint) + hint.Bounds.Width, Is.LessThanOrEqualTo(Left(send) + 0.5), at);
                previous = shown;
            }
            Assert.That(previous.Words, Is.True, $"{language}: the words fit the widest tab");
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }
}
