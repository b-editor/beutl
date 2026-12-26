using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Backend;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Primitives;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public class TimelineFlowInputWarningTests
{
    [AvaloniaTest]
    [TestCase("en-US", false, "There is no 3D object")]
    [TestCase("ja-JP", true, "3Dオブジェクトがありません")]
    public async Task WarningFollowsEditsAcrossNormalAndCompactClips(string culture, bool light, string hint)
    {
        CultureInfo original = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            using TimelineTestHost host = await TimelineTestHost.CreateAsync(
                "flow-warning-" + culture,
                MediaTime.FromSeconds(12),
                theme: light ? ThemeVariant.Light : ThemeVariant.Dark
            );
            ElementAddResult added = await host.Model.AddElementWithResultAsync(
                LibraryElementDescription.Create(typeof(Scene3D), MediaTime.Zero, MediaTime.FromSeconds(3), 0)
            );
            Assert.That(added.IsSuccess, Is.True);
            Element receiver = added.Items.Single().PrimaryElement;
            Element cube = added.Elements.Single(element => element != receiver);
            if (light)
                receiver.AccentColor.Value = Beutl.Media.Color.FromRgb(49, 53, 83);

            var editor = (EditViewModel)host.Model.EditorContext;
            var clock = editor.GetRequiredService<IEditorClock>();
            var structure = editor.GetRequiredService<IElementStructureService>();
            var portal = receiver.Objects.OfType<PortalObject>().Single();
            AssertWarning(false);
            int portalCount = portal.Count.Value;
            portal.Count.Value = 0;
            AssertWarning(true);
            portal.Count.Value = portalCount;
            AssertWarning(false);

            portal.IsEnabled.Value = false;
            AssertWarning(true);
            portal.IsEnabled.Value = true;
            AssertWarning(false);

            cube.Start.Value = receiver.Range.End;
            cube.Length.Value = MediaTime.FromSeconds(1);
            AssertWarning(true);
            cube.Start.Value = MediaTime.FromSeconds(1);
            AssertWarning(false);
            clock.Seek(MediaTime.FromSeconds(1));
            AssertWarning(false);
            clock.Seek(MediaTime.FromSeconds(2));
            AssertWarning(false);

            structure.Delete(host.Scene, [cube]);
            Border border = AssertWarning(true);
            HeadlessCapture.SaveIfRequested(host.Window, nameof(TimelineFlowInputWarningTests), $"{culture}-warning");
            host.Window.MouseMove(border.TranslatePoint(new Rect(border.Bounds.Size).Center, host.Window)!.Value);
            ToolTip.SetIsOpen(border, true);
            HeadlessTestHelpers.Render(3);
            if (host.Window.OpenedPopups.LastOrDefault()?.Child is { } popup)
                HeadlessCapture.SaveIfRequested(popup, nameof(TimelineFlowInputWarningTests), $"{culture}-tooltip");
            ToolTip.SetIsOpen(border, false);

            host.Model.ClearSelected();
            host.Window.MouseMove(new Point(5, 5));
            host.Model.Options.Value = host.Model.Options.Value with { Scale = 0.05f };
            AssertCompactWarning(true);
            HeadlessCapture.SaveIfRequested(host.Window, nameof(TimelineFlowInputWarningTests), $"{culture}-compact");
            Rect bounds = host.Model.GetElementBounds(receiver);
            host.Window.MouseMove(host.Timeline.TranslatePoint(bounds.Center, host.Window)!.Value);
            AssertWarning(true);

            Assert.That(await editor.UndoAsync(), Is.True);
            host.Window.MouseMove(new Point(5, 5));
            AssertCompactWarning(false);
            host.Model.Options.Value = host.Model.Options.Value with { Scale = 1 };
            AssertWarning(false);

            ElementView? FindView() =>
                host
                    .Timeline.Children.OfType<ElementView>()
                    .SingleOrDefault(view => (view.DataContext as ElementViewModel)?.Model == receiver);

            Border AssertWarning(bool expected)
            {
                HeadlessTestHelpers.Render(3);
                ElementView view = FindView()!;
                Assert.That(view, Is.Not.Null);
                Assert.That(
                    view.FindControl<Control>("flowInputWarningIcon")!.IsVisible,
                    Is.EqualTo(expected && !HasDropRow(view))
                );
                Border clip = view.FindControl<Border>("border")!;
                if (expected)
                    Assert.That(ToolTip.GetTip(clip), Does.Contain(hint));
                else
                    Assert.That(ToolTip.GetTip(clip), Is.Null);
                return clip;
            }

            void AssertCompactWarning(bool expected)
            {
                HeadlessTestHelpers.Render(3);
                Assert.That(host.Timeline.Children.OfType<CompactElementLayer>(), Is.Not.Empty);
                Assert.That(FindView(), Is.Null);

                Rect clip = host.Model.GetElementBounds(receiver);
                Point clipTop = host.Timeline.TranslatePoint(new Point(clip.Center.X, clip.Top), host.Window)!.Value;
                double scale = host.Window.RenderScaling;
                int x = (int)Math.Floor(clipTop.X * scale);
                using var frame = host.Window.CaptureRenderedFrame()!;
                // Both samples are inside the clip fill. The upper pixel is covered by the warning marker.
                var marker = HeadlessTestHelpers.ReadPixel(
                    frame,
                    new PixelPoint(x, (int)Math.Floor((clipTop.Y + 4) * scale))
                );
                var fill = HeadlessTestHelpers.ReadPixel(
                    frame,
                    new PixelPoint(x, (int)Math.Floor((clipTop.Y + 8) * scale))
                );
                Assert.That(
                    marker != fill,
                    Is.EqualTo(expected),
                    "The compact marker should be drawn while input is missing."
                );
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [AvaloniaTest]
    public async Task Scene3DWarning_AppearsWhenBackendIsUnavailable_AndFollowsSceneAndInputState()
    {
        CultureInfo originalCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        InstalledGraphics previous = RenderThread.Dispatcher.Invoke(() =>
            GraphicsContextFactory.ExchangeInstalledGraphics(
                new InstalledGraphics(null, null, null, FailedToInitialize: true)
            )
        );
        try
        {
            using TimelineTestHost host = await TimelineTestHost.CreateAsync(
                "flow-warning-3d",
                MediaTime.FromSeconds(12)
            );
            var added = await host.Model.AddElementWithResultAsync(
                LibraryElementDescription.Create(typeof(Scene3D), MediaTime.Zero, MediaTime.FromSeconds(3), 0)
            );
            Assert.That(added.IsSuccess, Is.True);
            Element receiver = added.Items.Single().PrimaryElement;
            Element cube = added.Elements.Single(element => element != receiver);
            Scene3D scene3D = receiver.Objects.OfType<Scene3D>().Single();
            string reason = MessageStrings.Scene3DBackendUnavailable;

            Border border = AssertWarning(host, receiver, reason);
            HeadlessCapture.SaveIfRequested(host.Window, nameof(TimelineFlowInputWarningTests), "scene3d-warning");
            host.Window.MouseMove(border.TranslatePoint(new Rect(border.Bounds.Size).Center, host.Window)!.Value);
            ToolTip.SetIsOpen(border, true);
            HeadlessTestHelpers.Render(3);
            if (host.Window.OpenedPopups.LastOrDefault()?.Child is { } popup)
                HeadlessCapture.SaveIfRequested(popup, nameof(TimelineFlowInputWarningTests), "scene3d-tooltip");
            ToolTip.SetIsOpen(border, false);

            host.Model.ClearSelected();
            host.Window.MouseMove(new Point(5, 5));
            host.Model.Options.Value = host.Model.Options.Value with { Scale = 0.05f };
            AssertCompactWarning(host, receiver, true);
            HeadlessCapture.SaveIfRequested(host.Window, nameof(TimelineFlowInputWarningTests), "scene3d-compact");
            Rect compactBounds = host.Model.GetElementBounds(receiver);
            host.Window.MouseMove(host.Timeline.TranslatePoint(compactBounds.Center, host.Window)!.Value);
            Assert.That(ToolTip.GetTip(AssertWarning(host, receiver, reason)), Does.Contain(reason));

            host.Window.MouseMove(new Point(5, 5));
            host.Model.Options.Value = host.Model.Options.Value with { Scale = 1 };
            scene3D.IsEnabled.Value = false;
            AssertNoWarning(host, receiver);
            host.Model.Options.Value = host.Model.Options.Value with { Scale = 0.05f };
            host.Window.MouseMove(new Point(5, 5));
            AssertCompactWarning(host, receiver, false);
            host.Model.Options.Value = host.Model.Options.Value with { Scale = 1 };

            var plainAdded = await host.Model.AddElementWithResultAsync(
                LibraryElementDescription.Create(typeof(RectShape), MediaTime.Zero, MediaTime.FromSeconds(2), 2)
            );
            Assert.That(plainAdded.IsSuccess, Is.True);
            Element plain = plainAdded.Elements.Single();
            AssertNoWarning(host, plain);

            scene3D.IsEnabled.Value = true;
            var editor = (EditViewModel)host.Model.EditorContext;
            editor.GetRequiredService<IElementStructureService>().Delete(host.Scene, [cube]);
            string inputWarning = string.Format(
                CultureInfo.CurrentCulture,
                MessageStrings.FlowInputMissingObject3D,
                TypeDisplayHelpers.GetLocalizedName(typeof(Scene3D))
            );
            Border both = AssertWarning(host, receiver, reason);
            Assert.That(ToolTip.GetTip(both), Is.EqualTo($"{reason}\n\n{inputWarning}"));
        }
        finally
        {
            RenderThread.Dispatcher.Invoke(() => GraphicsContextFactory.ExchangeInstalledGraphics(previous));
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    [AvaloniaTest]
    public async Task Scene3DWarning_IsNotCachedBeforeTheBackendIsKnownUnavailable()
    {
        await TestReset.ResetShellAsync();
        InstalledGraphics previous = RenderThread.Dispatcher.Invoke(() =>
            GraphicsContextFactory.ExchangeInstalledGraphics(
                new InstalledGraphics(null, null, null, FailedToInitialize: false)
            )
        );
        try
        {
            using TimelineTestHost host = await TimelineTestHost.CreateAsync(
                "flow-warning-3d-late",
                MediaTime.FromSeconds(12)
            );
            var added = await host.Model.AddElementWithResultAsync(
                LibraryElementDescription.Create(typeof(Scene3D), MediaTime.Zero, MediaTime.FromSeconds(3), 0)
            );
            Assert.That(added.IsSuccess, Is.True);
            Element receiver = added.Items.Single().PrimaryElement;

            HeadlessTestHelpers.Render(3);
            Assert.That(
                host.Model.GetFlowInputWarning(receiver),
                Is.Null,
                "the control: while 3D is predicted supported a connected scene has no warning"
            );
            ElementView? before = FindElementView(host, receiver);
            Assert.That(before?.FindControl<Control>("flowInputWarningIcon")?.IsVisible ?? false, Is.False);

            RenderThread.Dispatcher.Invoke(() =>
                GraphicsContextFactory.ExchangeInstalledGraphics(
                    new InstalledGraphics(null, null, null, FailedToInitialize: true)
                )
            );
            // Nothing is edited here: the settled context alone has to refresh the mark.
            HeadlessTestHelpers.Settle();
            HeadlessTestHelpers.Render(3);

            Assert.That(host.Model.GetFlowInputWarning(receiver), Is.EqualTo(MessageStrings.Scene3DBackendUnavailable));
            ElementView view = FindElementView(host, receiver)!;
            Assert.Multiple(() =>
            {
                Assert.That(view, Is.Not.Null);
                Assert.That(
                    view.FindControl<Control>("flowInputWarningIcon")!.IsVisible,
                    Is.True,
                    "the mark must appear once 3D support is known to be missing"
                );
                Assert.That(
                    ToolTip.GetTip(view.FindControl<Border>("border")!),
                    Does.Contain(MessageStrings.Scene3DBackendUnavailable)
                );
            });
        }
        finally
        {
            RenderThread.Dispatcher.Invoke(() => GraphicsContextFactory.ExchangeInstalledGraphics(previous));
        }
    }

    [AvaloniaTest]
    public async Task ExtensionFlowOperatorWarning_MalformedMessageFallsBackSafely()
    {
        CultureInfo originalCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            using TimelineTestHost host = await TimelineTestHost.CreateAsync(
                "flow-warning-extension-format",
                MediaTime.FromSeconds(12)
            );
            var added = await host.Model.AddElementWithResultAsync(
                LibraryElementDescription.Create(
                    typeof(ExtensionFlowOperator),
                    MediaTime.Zero,
                    MediaTime.FromSeconds(3),
                    0
                )
            );
            Assert.That(added.IsSuccess, Is.True);
            Element receiver = added.Items.Single().PrimaryElement;
            ExtensionFlowOperator extension = receiver.Objects.OfType<ExtensionFlowOperator>().Single();
            string fallback = string.Format(
                CultureInfo.CurrentCulture,
                MessageStrings.FlowInputMissingExtension,
                TypeDisplayHelpers.GetLocalizedName(typeof(ExtensionFlowOperator))
            );

            extension.MissingInputMessage = "Needs {1}";
            Border clip = AssertWarning(host, receiver, fallback);

            Assert.That(ToolTip.GetTip(clip), Is.EqualTo(fallback));
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    [AvaloniaTest]
    public async Task ExtensionFlowOperatorWarning_FollowsModePropertyChanges()
    {
        CultureInfo originalCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            using TimelineTestHost host = await TimelineTestHost.CreateAsync(
                "flow-warning-extension-mode",
                MediaTime.FromSeconds(12)
            );
            var added = await host.Model.AddElementWithResultAsync(
                LibraryElementDescription.Create(
                    typeof(ExtensionFlowOperator),
                    MediaTime.Zero,
                    MediaTime.FromSeconds(3),
                    0
                )
            );
            Assert.That(added.IsSuccess, Is.True);
            Element receiver = added.Items.Single().PrimaryElement;
            ExtensionFlowOperator extension = receiver.Objects.OfType<ExtensionFlowOperator>().Single();
            string hint = string.Format(
                CultureInfo.CurrentCulture,
                ExtensionFlowOperator.WarningMessage,
                TypeDisplayHelpers.GetLocalizedName(typeof(ExtensionFlowOperator))
            );

            AssertWarning(host, receiver, hint);

            extension.Mode.Value = 0;
            AssertNoWarning(
                host,
                receiver,
                "changing the extension mode to no required input clears the cached warning"
            );

            extension.Mode.Value = 1;
            AssertWarning(host, receiver, hint, "changing the extension mode back to Drawable shows the warning again");

            extension.Mode.Value = 0;
            AssertNoWarning(host, receiver);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    [AvaloniaTest]
    public async Task ExtensionFlowOperatorWarning_ClearsWithCompatibleInput_AndStaysSteadyWhileSeeking()
    {
        CultureInfo originalCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            using TimelineTestHost host = await TimelineTestHost.CreateAsync(
                "flow-warning-extension",
                MediaTime.FromSeconds(12)
            );
            var added = await host.Model.AddElementWithResultAsync(
                LibraryElementDescription.Create(
                    typeof(ExtensionFlowOperator),
                    MediaTime.Zero,
                    MediaTime.FromSeconds(3),
                    0
                )
            );
            Assert.That(added.IsSuccess, Is.True);
            Element receiver = added.Items.Single().PrimaryElement;
            receiver.Objects.OfType<PortalObject>().Single().Count.Value = 2;
            string hint = string.Format(
                CultureInfo.CurrentCulture,
                ExtensionFlowOperator.WarningMessage,
                TypeDisplayHelpers.GetLocalizedName(typeof(ExtensionFlowOperator))
            );

            Border clip = AssertWarning(host, receiver, hint);
            Assert.That(ToolTip.GetTip(clip), Is.EqualTo(hint));

            var editor = (EditViewModel)host.Model.EditorContext;
            var clock = editor.GetRequiredService<IEditorClock>();
            clock.Seek(MediaTime.Zero);
            AssertWarning(host, receiver, hint);
            clock.Seek(MediaTime.FromSeconds(1.5));
            AssertWarning(host, receiver, hint);
            clock.Seek(MediaTime.FromSeconds(2.9));
            AssertWarning(host, receiver, hint);

            var cubeAdded = await host.Model.AddElementWithResultAsync(
                LibraryElementDescription.Create(typeof(Cube3D), MediaTime.Zero, MediaTime.FromSeconds(3), 1)
            );
            Assert.That(cubeAdded.IsSuccess, Is.True);
            AssertWarning(host, receiver, hint, "an incompatible input must not clear the warning");

            var inputAdded = await host.Model.AddElementWithResultAsync(
                LibraryElementDescription.Create(
                    typeof(RectShape),
                    MediaTime.FromSeconds(1),
                    MediaTime.FromSeconds(1),
                    2
                )
            );
            Assert.That(inputAdded.IsSuccess, Is.True);
            Element input = inputAdded.Elements.Single();
            AssertNoWarning(host, receiver);

            clock.Seek(MediaTime.Zero);
            AssertNoWarning(host, receiver);
            clock.Seek(MediaTime.FromSeconds(1.5));
            AssertNoWarning(host, receiver);
            clock.Seek(MediaTime.FromSeconds(2.5));
            AssertNoWarning(
                host,
                receiver,
                "seeking outside the input does not bring back a structural warning that a compatible input cleared"
            );

            input.Start.Value = MediaTime.FromSeconds(4);
            AssertWarning(host, receiver, hint);
            clock.Seek(MediaTime.Zero);
            AssertWarning(host, receiver, hint);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    private static ElementView? FindElementView(TimelineTestHost host, Element element) =>
        host
            .Timeline.Children.OfType<ElementView>()
            .SingleOrDefault(view => (view.DataContext as ElementViewModel)?.Model == element);

    private static Border AssertWarning(TimelineTestHost host, Element element, string hint, string? message = null)
    {
        HeadlessTestHelpers.Render(3);
        ElementView view = FindElementView(host, element)!;
        Assert.That(view, Is.Not.Null);
        Assert.That(view.FindControl<Control>("flowInputWarningIcon")!.IsVisible, Is.EqualTo(!HasDropRow(view)));
        Border clip = view.FindControl<Border>("border")!;
        Assert.That(ToolTip.GetTip(clip), Does.Contain(hint), message);
        return clip;
    }

    // The row that an empty group has to drop on stands in for the mark.
    private static bool HasDropRow(ElementView view) =>
        ((ElementViewModel)view.DataContext!).Group.Value is { ShowsDropRow: true };

    private static void AssertNoWarning(TimelineTestHost host, Element element, string? message = null)
    {
        HeadlessTestHelpers.Render(3);
        ElementView view = FindElementView(host, element)!;
        Assert.That(view, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(view.FindControl<Control>("flowInputWarningIcon")!.IsVisible, Is.False, message);
            Assert.That(ToolTip.GetTip(view.FindControl<Border>("border")!), Is.Null, message);
        });
    }

    private static void AssertCompactWarning(TimelineTestHost host, Element element, bool expected)
    {
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Timeline.Children.OfType<CompactElementLayer>(), Is.Not.Empty);
        Assert.That(FindElementView(host, element), Is.Null);

        Rect clip = host.Model.GetElementBounds(element);
        Point clipTop = host.Timeline.TranslatePoint(new Point(clip.Center.X, clip.Top), host.Window)!.Value;
        double scale = host.Window.RenderScaling;
        int x = (int)Math.Floor(clipTop.X * scale);
        using var frame = host.Window.CaptureRenderedFrame()!;
        var marker = HeadlessTestHelpers.ReadPixel(frame, new PixelPoint(x, (int)Math.Floor((clipTop.Y + 4) * scale)));
        var fill = HeadlessTestHelpers.ReadPixel(frame, new PixelPoint(x, (int)Math.Floor((clipTop.Y + 8) * scale)));
        Assert.That(
            marker != fill,
            Is.EqualTo(expected),
            "The compact marker should be drawn while a warning is shown."
        );
    }
}

internal sealed partial class ExtensionFlowOperator : Beutl.Graphics.Drawable, IFlowInputOperator
{
    public const string WarningMessage = "Extension flow operator needs a visual input ({0}).";

    public ExtensionFlowOperator()
    {
        ScanProperties<ExtensionFlowOperator>();
    }

    public IProperty<int> Mode { get; } = Property.CreateValue(1);

    public FlowInputKind RequiredInput => Mode.Value == 0 ? FlowInputKind.None : FlowInputKind.Drawable;

    public string MissingInputMessage { get; set; } = WarningMessage;

    public new partial class Resource : Beutl.Graphics.Drawable.Resource
    {
        protected override Beutl.Graphics.Size MeasureCore(Beutl.Graphics.Size availableSize) =>
            Beutl.Graphics.Size.Empty;

        protected override void OnDraw(Beutl.Graphics.Rendering.GraphicsContext2D context) { }
    }
}
