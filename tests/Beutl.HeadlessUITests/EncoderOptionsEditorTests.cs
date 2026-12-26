using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Collections;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Extensibility;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Extensions.FFmpeg.Properties;
using Beutl.Extensions.FFmpeg.PropertyEditors;
using Beutl.FFmpegIpc;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class EncoderOptionsEditorTests
{
    // The option cache is process-wide, so each test gets its own output file and cache key.
    private static string UniqueOutputFile(string extension) => $"{Guid.NewGuid():N}{extension}";

    [AvaloniaTest]
    [TestCase(false, "28", true)]
    [TestCase(true, "custom-crf", true)]
    [TestCase(false, "30", false)]
    public async Task MetadataArrivalPreservesPendingAdvancedText(bool editName, string text, bool edited)
    {
        var settings = new FFmpegVideoEncoderSettings
        {
            Codec = { Value = new CodecRecord("libx264", "H.264") },
            OutputFile = UniqueOutputFile(".mp4"),
            Options = { Value = [new("crf", "22")] },
        };
        EncoderOptionInfo[] schema =
        [
            new()
            {
                Name = "crf",
                Kind = EncoderOptionKind.Integer,
                Minimum = 0,
                Maximum = 51,
            },
        ];
        var reply = new TaskCompletionSource<OptionsQueryResult<EncoderOptionInfo>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var query = FFmpegOptionsCaches.EncoderOptions.GetOrQueryAsync(CacheKey(settings), () => reply.Task);
        using var model = CreateModel(settings);
        var view = new EncoderOptionsEditor(model);
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.SchemaChanged += () =>
        {
            if (model.Status == null)
                applied.TrySetResult();
        };
        var window = new Window
        {
            Content = view,
            Width = 440,
            Height = 480,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            ShowAdvanced(view);
            HeadlessTestHelpers.Render(2);
            var editor = view.GetVisualDescendants()
                .OfType<StringEditor>()
                .Single(c =>
                    c.Header == (editName ? Strings.EncoderOptionsOptionName : Strings.EncoderOptionsValue)
                    && c.Name != "AddEncoderOptionName"
                );
            var input = editor.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.That(input.Focus(), Is.True);
            if (edited)
            {
                input.SelectAll();
                window.KeyTextInput(text);
            }
            else
                settings.Options.Value.Single().Value.Value = text;
            Assert.That(model.GetValue("crf"), Is.EqualTo(edited ? "22" : text));

            reply.SetResult(new OptionsQueryResult<EncoderOptionInfo>(schema, false));
            await query;
            await applied.Task.WaitAsync(TimeSpan.FromSeconds(5));
            HeadlessTestHelpers.Render(2);

            Assert.That(settings.Options.Value.Single().Name.Value, Is.EqualTo(editName ? text : "crf"));
            Assert.That(settings.Options.Value.Single().Value.Value, Is.EqualTo(editName ? "22" : text));
            Assert.That(view.GetVisualDescendants().OfType<StringEditorBase>().Any(c => c.Text == text), Is.True);
        }
        finally
        {
            reply.TrySetResult(new OptionsQueryResult<EncoderOptionInfo>(schema, false));
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(10, 100, "2", "0", false, "20")]
    [TestCase(0, 63, "100", "", true, "10")]
    public async Task NumericTypingKeepsFocusUntilTheEditIsConfirmed(
        int minimum,
        int maximum,
        string prefix,
        string suffix,
        bool backspace,
        string expected
    )
    {
        var settings = new FFmpegVideoEncoderSettings
        {
            Codec = { Value = new CodecRecord("libvpx-vp9", "VP9") },
            OutputFile = UniqueOutputFile(".webm"),
            Options = { Value = [new("crf", "22")] },
        };
        EncoderOptionInfo[] schema =
        [
            new()
            {
                Name = "crf",
                Kind = EncoderOptionKind.Integer,
                Minimum = minimum,
                Maximum = maximum,
            },
        ];
        await PrimeSchema(settings, schema);
        using var model = CreateModel(settings);
        var view = new EncoderOptionsEditor(model);
        var confirm = new Button { Content = "Confirm" };
        var window = new Window
        {
            Content = new StackPanel { Children = { view, confirm } },
            Width = 440,
            Height = 480,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            var number = view.GetVisualDescendants()
                .OfType<NumberEditor<decimal>>()
                .Single(c => c.Name == "EncoderOption_crf");
            var input = number.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.That(input.Focus(), Is.True);
            input.SelectAll();
            window.KeyTextInput(prefix);
            HeadlessTestHelpers.Render(2);

            Assert.That(input.IsFocused, Is.True);
            Assert.That(
                view.GetVisualDescendants().OfType<NumberEditor<decimal>>().Single(c => c.Name == number.Name),
                Is.SameAs(number)
            );
            Assert.That(model.GetValue("crf"), Is.EqualTo("22"));
            if (backspace)
                window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
            else
                window.KeyTextInput(suffix);
            HeadlessTestHelpers.Render(2);
            Assert.That(input.IsFocused, Is.True);
            Assert.That(confirm.Focus(), Is.True);
            HeadlessTestHelpers.Render(2);
            Assert.That(model.GetValue("crf"), Is.EqualTo(expected));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(false, "28")]
    [TestCase(true, "28")]
    [TestCase(false, "-")]
    [TestCase(true, "-")]
    public async Task SchemaRefreshPreservesPendingNumericText(bool advanced, string text)
    {
        var settings = new FFmpegVideoEncoderSettings
        {
            Codec = { Value = new CodecRecord("libx264", "H.264") },
            OutputFile = UniqueOutputFile(".mp4"),
            Format = { Value = FFPixelFormat.YUV420P },
            Options = { Value = [new("crf", "22")] },
        };
        EncoderOptionInfo[] schema =
        [
            new()
            {
                Name = "crf",
                Kind = EncoderOptionKind.Integer,
                Minimum = 0,
                Maximum = 51,
            },
        ];
        foreach (int format in new[] { FFPixelFormat.YUV420P, FFPixelFormat.YUV420P10LE })
            await PrimeSchema(settings, schema, format);
        using var model = CreateModel(settings);
        var view = new EncoderOptionsEditor(model);
        var window = new Window
        {
            Content = view,
            Width = 440,
            Height = 480,
        };
        try
        {
            window.Show();
            if (advanced)
                ShowAdvanced(view);
            HeadlessTestHelpers.Render(2);
            var editor = view.GetVisualDescendants()
                .OfType<NumberEditor<decimal>>()
                .Single(c => advanced ? c.Header == Strings.EncoderOptionsValue : c.Name == "EncoderOption_crf");
            var input = editor.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.That(input.Focus(), Is.True);
            input.SelectAll();
            window.KeyTextInput(text);
            Assert.That(model.GetValue("crf"), Is.EqualTo("22"));

            settings.Format.Value = FFPixelFormat.YUV420P10LE;
            HeadlessTestHelpers.Render(2);
            Assert.That(model.GetValue("crf"), Is.EqualTo(text));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AdvancedRenameRejectsDuplicatesAndRestoresTheNameField()
    {
        var settings = new FFmpegVideoEncoderSettings
        {
            Codec = { Value = new CodecRecord("libx264", "H.264") },
            OutputFile = UniqueOutputFile(".mp4"),
            Options = { Value = [new("first", "one"), new("second", "two"), new("crf", "100")] },
        };
        EncoderOptionInfo[] schema =
        [
            new()
            {
                Name = "crf",
                Kind = EncoderOptionKind.Integer,
                Minimum = 0,
                Maximum = 63,
            },
        ];
        await PrimeSchema(settings, schema);
        using var model = CreateModel(settings);
        var view = new EncoderOptionsEditor(model);
        var window = new Window
        {
            Content = view,
            Width = 440,
            Height = 640,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            ShowAdvanced(view);
            HeadlessTestHelpers.Render(2);
            string expectedWarning = model.GetWarning(schema[0], "100")!;
            var valueWarning = view.GetVisualDescendants().OfType<TextBlock>().Single(c => c.Text == expectedWarning);
            Assert.That(valueWarning.IsEffectivelyVisible, Is.True);
            var name = view.GetVisualDescendants().OfType<StringEditor>().Single(c => c.Text == "first");
            name.Text = "second";
            name.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            HeadlessTestHelpers.Render(2);
            Assert.That(name.Text, Is.EqualTo("first"));
            Assert.That(valueWarning.Text, Is.EqualTo(expectedWarning));
            Assert.That(valueWarning.IsEffectivelyVisible, Is.True);
            Assert.That(
                view.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(c => c.IsEffectivelyVisible && c.Text == Strings.EncoderOptionsDuplicate),
                Is.True
            );
            Assert.DoesNotThrow(() => settings.Options.Value.ToDictionary(o => o.Name.Value, o => o.Value.Value));
            Assert.That(model.GetValue("first"), Is.EqualTo("one"));
            Assert.That(model.GetValue("second"), Is.EqualTo("two"));
            Assert.That(model.GetValue("crf"), Is.EqualTo("100"));

            name.Text = "unique";
            name.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            HeadlessTestHelpers.Render(2);
            Assert.That(model.GetValue("unique"), Is.EqualTo("one"));
            Assert.That(valueWarning.Text, Is.EqualTo(expectedWarning));
            Assert.That(
                view.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(c => c.IsEffectivelyVisible && c.Text == Strings.EncoderOptionsDuplicate),
                Is.False
            );
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase("en", "Option name cannot be empty.")]
    [TestCase("ja", "オプション名を入力してください。")]
    public async Task EmptyOptionNamesDisplayAnExplanatoryWarning(string culture, string warning)
    {
        var previousCulture = System.Globalization.CultureInfo.CurrentUICulture;
        System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(culture);
        var settings = new FFmpegVideoEncoderSettings
        {
            Codec = { Value = new CodecRecord("libx264", "H.264") },
            OutputFile = UniqueOutputFile(".mp4"),
            Options = { Value = [new(" ", "value")] },
        };
        await PrimeSchema(settings, []);
        using var model = CreateModel(settings);
        var view = new EncoderOptionsEditor(model);
        var window = new Window
        {
            Content = view,
            Width = 440,
            Height = 480,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            Assert.That(
                view.GetVisualDescendants().OfType<TextBlock>().Any(c => c.IsEffectivelyVisible && c.Text == warning),
                Is.True
            );
        }
        finally
        {
            window.Close();
            System.Globalization.CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    // crf decides an H.264 export's quality, so a bitrate set beside it went unused without a word (#3617).
    [AvaloniaTest]
    public async Task A_bitrate_beside_crf_shows_that_it_is_unused()
    {
        var settings = new FFmpegVideoEncoderSettings
        {
            Codec = { Value = new CodecRecord("libx264", "H.264") },
            OutputFile = UniqueOutputFile(".mp4"),
            Bitrate = { Value = 20_000_000 },
        };
        await PrimeSchema(
            settings,
            [
                new()
                {
                    Name = "crf",
                    Kind = EncoderOptionKind.Number,
                    Minimum = 0,
                    Maximum = 51,
                },
            ]
        );
        using var model = CreateModel(settings);
        var view = new EncoderOptionsEditor(model);
        var window = new Window
        {
            Content = view,
            Width = 440,
            Height = 480,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            TextBlock note = view.GetVisualDescendants().OfType<TextBlock>().Single(c => c.Name == "BitrateNote");
            Assert.That(note.IsEffectivelyVisible, Is.True);
            settings.Bitrate.Value = 0;
            HeadlessTestHelpers.Render(2);
            Assert.That(note.IsEffectivelyVisible, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task NativeOptionNamesAndConstantsSupportTypedControlsAndCustomNumericValues()
    {
        var settings = new FFmpegVideoEncoderSettings
        {
            Codec = { Value = new CodecRecord("libvpx-vp9", "VP9") },
            OutputFile = UniqueOutputFile(".webm"),
            Options = { Value = [new("deadline", "1000000"), new("cpu-used", "1")] },
        };
        EncoderOptionInfo[] schema =
        [
            new()
            {
                Name = "deadline",
                Kind = EncoderOptionKind.Choice,
                AllowsNumericValues = true,
                RequiresInteger = true,
                Minimum = 0,
                Maximum = 2000000,
                DefaultValue = "1000000",
                Choices = [new() { Value = "realtime", NumericValue = 1 }],
            },
            new()
            {
                Name = "cpu-used",
                Kind = EncoderOptionKind.Integer,
                Minimum = -8,
                Maximum = 8,
                DefaultValue = "1",
            },
        ];
        await PrimeSchema(settings, schema);
        using var model = CreateModel(settings);
        var view = new EncoderOptionsEditor(model);
        var window = new Window
        {
            Content = view,
            Width = 320,
            Height = 480,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            var deadline = view.GetVisualDescendants()
                .OfType<AutoCompleteStringEditor>()
                .Single(c => c.Name == "EncoderOption_deadline");
            var speed = view.GetVisualDescendants()
                .OfType<NumberEditor<decimal>>()
                .Single(c => c.Name == "EncoderOption_cpu-used");
            deadline.Text = "120000";
            deadline.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            speed.Value = 4;
            speed.RaiseEvent(
                new PropertyEditorValueChangedEventArgs<decimal>(4, 1, PropertyEditor.ValueConfirmedEvent)
            );
            Assert.That(model.GetValue("deadline"), Is.EqualTo("120000"));
            Assert.That(model.GetWarning(schema[0], "120000"), Is.Null);
            Assert.That(model.GetValue("cpu-used"), Is.EqualTo("4"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(320, false)]
    [TestCase(440, false)]
    [TestCase(440, true)]
    public async Task TypedControlsPreserveInvalidProfilesAndUpdatePersistedOptions(int width, bool dark)
    {
        var settings = new FFmpegVideoEncoderSettings
        {
            Codec = { Value = new CodecRecord("libx264", "H.264") },
            OutputFile = UniqueOutputFile(".mp4"),
            Format = { Value = FFPixelFormat.YUV420P },
        };
        settings.Options.Value.Single(o => o.Name.Value == "profile").Value.Value = "main10";
        settings.Options.Value.Add(new AdditionalOption("x265-params", "repeat-headers=1"));
        EncoderOptionInfo[] schema =
        [
            new()
            {
                Name = "preset",
                Kind = EncoderOptionKind.Choice,
                Choices = [new() { Value = "medium" }, new() { Value = "slow" }],
            },
            new()
            {
                Name = "profile",
                Kind = EncoderOptionKind.Choice,
                Choices = [new() { Value = "high" }, new() { Value = "high10" }],
            },
            new()
            {
                Name = "crf",
                Kind = EncoderOptionKind.Number,
                Minimum = 0,
                Maximum = 51,
            },
        ];
        await PrimeSchema(settings, schema);
        var extension = new FFmpegEncoderSpecializedPropertyExtension();
        var adapter = new EnginePropertyAdapter<CoreList<AdditionalOption>>(settings.Options, settings);
        IPropertyEditorContext? context = PropertyEditorResolver.CreateContext(
            adapter,
            [extension],
            PropertyEditorSurface.Panel
        );
        using var model = (EncoderOptionsEditorViewModel)context!;
        Assert.That(PropertyEditorHost.TryCreateControl(model, PropertyEditorSurface.Panel, out var control), Is.True);
        Control view = control!;
        var window = new Window
        {
            Content = new ScrollViewer { Content = view },
            Width = width,
            Height = 640,
            RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light,
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(3);
            var profile = view.GetVisualDescendants()
                .OfType<EnumEditor>()
                .Single(c => c.Name == "EncoderOption_profile");
            var quality = view.GetVisualDescendants()
                .OfType<NumberEditor<decimal>>()
                .Single(c => c.Name == "EncoderOption_crf");
            Assert.That(
                settings.Options.Value.Single(o => o.Name.Value == "profile").Value.Value,
                Is.EqualTo("main10")
            );
            Assert.That(profile.Items![profile.SelectedIndex].Value, Is.EqualTo("main10"));
            profile.SelectedIndex = 1;
            quality.Value = 18.5m;
            quality.RaiseEvent(
                new PropertyEditorValueChangedEventArgs<decimal>(18.5m, 22m, PropertyEditor.ValueConfirmedEvent)
            );
            Assert.That(settings.Options.Value.Single(o => o.Name.Value == "profile").Value.Value, Is.EqualTo("high"));
            Assert.That(settings.Options.Value.Single(o => o.Name.Value == "crf").Value.Value, Is.EqualTo("18.5"));
            Assert.That(
                settings.Options.Value.Single(o => o.Name.Value == "x265-params").Value.Value,
                Is.EqualTo("repeat-headers=1")
            );
            HeadlessTestHelpers.Render(2);
            foreach (
                Control input in view.GetVisualDescendants()
                    .OfType<Control>()
                    .Where(c => c.IsEffectivelyVisible && c is ComboBox or TextBox or AutoCompleteBox)
            )
                Assert.That(input.Bounds.Width, Is.GreaterThan(80), input.Name);

            settings.Options.Value.Single(o => o.Name.Value == "crf").Value.Value = "999";
            HeadlessTestHelpers.Render(2);
            var invalidQuality = view.GetVisualDescendants()
                .OfType<AutoCompleteStringEditor>()
                .Single(c => c.Name == "EncoderOption_crf");
            Assert.That(invalidQuality.Text, Is.EqualTo("999"));
            Assert.That(settings.Options.Value.Single(o => o.Name.Value == "crf").Value.Value, Is.EqualTo("999"));
            model.SetValue("crf", "18.5");
            HeadlessTestHelpers.Render(2);
            Assert.That(
                view.GetVisualDescendants()
                    .OfType<PropertyEditor>()
                    .Where(e => e.IsEffectivelyVisible)
                    .All(e => e.Header is not null),
                Is.True
            );

            ToggleButton advanced = ShowAdvanced(view);
            HeadlessTestHelpers.Render(2);
            var addName = view.GetVisualDescendants()
                .OfType<AutoCompleteStringEditor>()
                .Single(c => c.Name == "AddEncoderOptionName");
            Assert.That(addName.IsEffectivelyVisible, Is.True);
            Assert.That(view.GetVisualDescendants().OfType<NumericUpDown>(), Is.Empty);

            var disclosure = view.GetVisualDescendants()
                .OfType<ToggleButton>()
                .Single(c => c.Name == "EncoderOptionsDisclosure");
            disclosure.IsChecked = false;
            HeadlessTestHelpers.Render(1);
            Assert.That(addName.IsEffectivelyVisible, Is.False);
            disclosure.IsChecked = true;
            advanced.IsChecked = false;
            HeadlessTestHelpers.Render(2);
        }
        finally
        {
            window.Close();
        }
    }

    private static string CacheKey(FFmpegVideoEncoderSettings settings, int? format = null) =>
        EncoderOptionsEditorViewModel.BuildCacheKey(
            CodecOptionQuery.Create(settings.Codec.Value, settings.OutputFile),
            format ?? settings.Format.Value
        );

    // Caches the schema as the options the worker reports for the settings' codec and format.
    private static async Task PrimeSchema(
        FFmpegVideoEncoderSettings settings,
        EncoderOptionInfo[] schema,
        int? format = null
    ) =>
        await FFmpegOptionsCaches.EncoderOptions.GetOrQueryAsync(CacheKey(settings, format), () =>
            Task.FromResult(new OptionsQueryResult<EncoderOptionInfo>(schema, false))
        );

    private static EncoderOptionsEditorViewModel CreateModel(FFmpegVideoEncoderSettings settings) =>
        new(
            new EnginePropertyAdapter<CoreList<AdditionalOption>>(settings.Options, settings),
            new FFmpegEncoderSpecializedPropertyExtension()
        );

    private static ToggleButton ShowAdvanced(Control view)
    {
        ToggleButton advanced = view.GetVisualDescendants()
            .OfType<ToggleButton>()
            .Single(c => c.Name == "AdvancedEncoderOptions");
        advanced.IsChecked = true;
        return advanced;
    }
}
