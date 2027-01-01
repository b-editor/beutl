using System.Reactive.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// What cannot be shown says what it needs, and has a button for that.
[TestFixture]
public sealed class MissingContentTests
{
    private const string Sparkle = "[Sparkle.Extension]Sparkle:Title";
    private const string Hexagon = "[Beutl.Engine]Beutl.Graphics.Shapes:Hexagon";

    [Test]
    public async Task An_extension_goes_by_the_name_that_the_store_has_for_it()
    {
        var finder = new Finder();
        using var content = new MissingContentViewModel(MissingContent.OfType(Sparkle), finder);
        Assert.That((content.Message.Value, content.ActionText.Value), Is.EqualTo((UndisplayableDataStrings.NeedsUnknownExtension, (string?)null)));

        await finder.AnswerAsync("Sparkle");
        Assert.Multiple(() =>
        {
            Assert.That(content.Message.Value, Is.EqualTo(string.Format(UndisplayableDataStrings.NeedsExtension, "Sparkle")));
            Assert.That(content.Title.Value, Is.EqualTo(string.Format(UndisplayableDataStrings.Group_NeedsExtension, "Sparkle")));
            Assert.That(content.ActionText.Value, Is.EqualTo(UndisplayableDataStrings.ShowExtension));
        });
        content.Act();
        Assert.That(finder.Shown, Is.EqualTo("Sparkle.Extension"));
    }

    [Test]
    public async Task An_extension_that_the_store_does_not_have_has_no_button()
    {
        var finder = new Finder();
        using var content = new MissingContentViewModel(MissingContent.OfType(Sparkle), finder);
        await finder.AnswerAsync(null);
        Assert.That((content.Message.Value, content.ActionText.Value), Is.EqualTo((UndisplayableDataStrings.ExtensionNotFound, (string?)null)));
    }

    // A store that does not answer in time cancels the request.
    [Test]
    public async Task Without_the_store_an_extension_goes_by_its_id([Values] bool isSlow)
    {
        var finder = new Finder();
        using var content = new MissingContentViewModel(MissingContent.OfType(Sparkle), finder);
        await finder.FailAsync(isSlow ? new TaskCanceledException() : new HttpRequestException("offline"));
        Assert.That((content.Message.Value, content.ActionText.Value),
            Is.EqualTo((string.Format(UndisplayableDataStrings.NeedsExtension, "Sparkle.Extension"), UndisplayableDataStrings.ShowExtension)));
    }

    [Test]
    public void An_extension_on_this_computer_is_not_looked_for()
    {
        var finder = new Finder { Installed = "Sparkle" };
        using var content = new MissingContentViewModel(MissingContent.OfType(Sparkle), finder);
        Assert.That(content.Message.Value, Is.EqualTo(string.Format(UndisplayableDataStrings.ExtensionCannotShow, "Sparkle")));
        Assert.That(finder.IsAsked, Is.False);
    }

    [Test]
    public void A_type_that_Beutl_does_not_have_yet_asks_for_an_update()
    {
        var finder = new Finder();
        using var content = new MissingContentViewModel(MissingContent.OfType(Hexagon), finder);
        Assert.That((content.Message.Value, content.ActionText.Value),
            Is.EqualTo((UndisplayableDataStrings.NeedsNewerBeutl, UndisplayableDataStrings.CheckForUpdates)));
        content.Act();
        Assert.That(finder.ChecksForUpdates, Is.True);
    }

    [Test]
    public void A_type_of_Beutl_that_is_made_of_one_of_an_extension_asks_for_the_extension()
        => Assert.That(MissingContent.OfType("[Beutl.Engine]Beutl.Graphics.Shapes:Hexagon<[Sparkle.Extension]Sparkle:Title>"),
            Is.EqualTo(new MissingContent(MissingContentCause.Extension, "Sparkle.Extension")));

    [Test]
    public void Nodes_of_Beutl_1_ask_for_no_update()
    {
        var nodes = new FallbackEngineObject { Reason = FallbackReason.TypeNotFound, Json = new JsonObject { ["$type"] = ElementMigration.LegacyNodeTreeTypeName } };
        Assert.That(MissingContent.Of(nodes).Cause, Is.EqualTo(MissingContentCause.Beutl1));
    }

    [TestCase(@"[\\server\share\x]Sparkle:Title")]
    [TestCase("[../x]Sparkle:Title")]
    [TestCase("[C:/x]Sparkle:Title")]
    public void A_path_in_place_of_an_assembly_is_asked_for_nowhere(string typeName)
    {
        var finder = new Finder();
        using var content = new MissingContentViewModel(MissingContent.OfType(typeName), finder);
        Assert.That((content.Content, finder.IsAsked), Is.EqualTo((new MissingContent(MissingContentCause.Extension), false)));
    }

    [AvaloniaTest]
    public async Task The_button_is_above_the_details_and_data_that_is_broken_has_none()
    {
        var finder = new Finder();
        var shown = new Fallback(finder, new FallbackDrawable { Reason = FallbackReason.TypeNotFound, Json = new JsonObject { ["$type"] = Sparkle } });
        var view = new FallbackObjectView { DataContext = shown };
        var window = new Window { Content = view, Width = 360, Height = 400 };
        window.Show();
        try
        {
            await finder.AnswerAsync("Sparkle");
            HeadlessTestHelpers.Render(3);
            var button = view.FindControl<Button>("actionButton")!;
            Assert.That(button.IsEffectivelyVisible, Is.True);
            Assert.That(view.FindControl<Control>("details")!.IsVisible, Is.False);
            HeadlessTestHelpers.Click(button);
            Assert.That(finder.Shown, Is.EqualTo("Sparkle.Extension"));

            shown.Object.Value = new FallbackDrawable { Reason = FallbackReason.DeserializationFailed, ErrorMessage = "Width is no number." };
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(view.FindControl<TextBlock>("messageText")!.Text, Is.EqualTo(UndisplayableDataStrings.Broken));
                Assert.That(button.IsEffectivelyVisible, Is.False);
                Assert.That(view.FindControl<SelectableTextBlock>("errorText")!.Text, Is.EqualTo("Width is no number."));
            });
        }
        finally
        {
            window.Close();
        }
    }

    internal sealed class Finder : IExtensionFinder
    {
        private readonly TaskCompletionSource<string?> _name = new();

        public string? Installed { get; init; }

        public bool IsAsked { get; private set; }

        public string? Shown { get; private set; }

        public bool ChecksForUpdates { get; private set; }

        public async Task AnswerAsync(string? name)
        {
            _name.SetResult(name);
            await Task.Yield();
        }

        public async Task FailAsync(Exception exception)
        {
            _name.SetException(exception);
            await Task.Yield();
        }

        public void Find(string keyword) => throw new NotSupportedException();

        public string? FindInstalledName(string packageId) => Installed;

        public Task<string?> FindNameAsync(string packageId, CancellationToken cancellationToken)
        {
            IsAsked = true;
            return _name.Task;
        }

        public void Show(string packageId) => Shown = packageId;

        public void CheckForUpdates() => ChecksForUpdates = true;
    }

    private sealed class Fallback(IExtensionFinder finder, EngineObject first) : IFallbackObjectViewModel, IServiceProvider
    {
        public ReactivePropertySlim<EngineObject> Object { get; } = new(first);

        public IReadOnlyReactiveProperty<bool> IsFallback { get; } = new ReactivePropertySlim<bool>(true);

        public IReadOnlyReactiveProperty<string> ActualTypeName { get; } = new ReactivePropertySlim<string>(Sparkle);

        public IReadOnlyReactiveProperty<string> FallbackMessage { get; } = new ReactivePropertySlim<string>(string.Empty);

        public IObservable<IFallback?> GetFallback() => Object.Select(item => item as IFallback);

        public IObservable<string?> GetJsonString() => Observable.Return<string?>(null);

        public void SetJsonString(string? json) => throw new NotSupportedException();

        public object? GetService(Type serviceType) => serviceType == typeof(IExtensionFinder) ? finder : null;
    }
}
