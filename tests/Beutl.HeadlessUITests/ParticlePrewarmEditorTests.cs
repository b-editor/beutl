using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Observers;
using Beutl.Graphics.Particles;
using Beutl.Language;
using Beutl.Testing.Headless;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class ParticlePrewarmEditorTests
{
    [AvaloniaTest]
    [TestCase(320, false, "ja", "秒")]
    [TestCase(480, true, "en", "s")]
    public void PrewarmDuration_is_a_number_of_seconds(int width, bool light, string language, string unit)
    {
        var originalCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
        var emitter = new ParticleEmitter();
        var sequence = new OperationSequenceGenerator();
        using var history = new HistoryManager(sequence);
        using var observer = new CoreObjectOperationObserver(null, emitter, sequence);
        using var subscription = history.Subscribe(observer);
        using var model = new PropertiesEditorViewModel(emitter, TestShell.Extensions, property =>
            property.Name is nameof(ParticleEmitter.PrewarmDuration) or nameof(ParticleEmitter.EmissionRate)
                or nameof(ParticleEmitter.Lifetime) or nameof(ParticleEmitter.LifetimeRandom));
        foreach (var context in model.Properties)
            context.Accept(ServiceVisitor.For(history));

        var view = new PropertiesEditor { DataContext = model };
        var done = new Button { Content = "OK", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var window = new Window
        {
            Content = new StackPanel { Margin = new Thickness(12), Spacing = 12, Children = { view, done } },
            Width = width,
            Height = 240,
            RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var editor = view.GetVisualDescendants().OfType<NumberEditor<double>>().Single();
            var input = editor.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.That(editor.Header, Is.EqualTo($"{GraphicsStrings.ParticleEmitter_PrewarmDuration} ({unit})"));
            Assert.That(editor.Value, Is.Zero);
            Assert.That(input.Focus(), Is.True);
            input.Clear();
            window.KeyTextInput("2.25");
            Assert.That(done.Focus(), Is.True);
            HeadlessTestHelpers.Render(3);

            Assert.That(emitter.PrewarmDuration.Value, Is.EqualTo(MediaTime.FromSeconds(2.25)));
            Assert.That(history.UndoCount, Is.EqualTo(1));
            Assert.That(history.Undo(), Is.True);
            HeadlessTestHelpers.Render(3);
            Assert.That(editor.Value, Is.Zero);
            Assert.That(history.Redo(), Is.True);
            HeadlessTestHelpers.Render(3);
            Assert.That(editor.Value, Is.EqualTo(2.25));
            Assert.That(input.Bounds.Width, Is.GreaterThan(0));
            Assert.That(input.TranslatePoint(default, view)!.Value.X + input.Bounds.Width,
                Is.LessThanOrEqualTo(view.Bounds.Width + 1));

            Assert.That(input.Focus(), Is.True);
            input.Clear();
            window.KeyTextInput("500");
            Assert.That(done.Focus(), Is.True);
            HeadlessTestHelpers.Render(3);
            Assert.That(emitter.PrewarmDuration.Value, Is.EqualTo(MediaTime.FromSeconds(60)), "A minute is the longest.");
            Assert.That(editor.Value, Is.EqualTo(60));
            Assert.That(history.Undo(), Is.True);
            HeadlessTestHelpers.Render(3);
            Assert.That(editor.Value, Is.EqualTo(2.25));
            Assert.That(input.Text, Does.StartWith("2.25"));
        }
        finally
        {
            window.Close();
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }
}
