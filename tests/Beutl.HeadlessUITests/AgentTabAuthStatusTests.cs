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
            HeadlessCapture.SaveIfRequested(window, string.Empty, "before");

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
            HeadlessCapture.SaveIfRequested(window, string.Empty, "after");
            foreach (int width in new[] { 390, 290 })
            {
                window.Width = width;
                HeadlessTestHelpers.Render(6);
                if (width == 290)
                    HeadlessCapture.SaveIfRequested(window, string.Empty, "auth-narrow");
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
}
