using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Logging;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.AgentTab.Views;

// The form node: its fields with Submit and Skip buttons. Submit checks the required fields, then sends the answers to
// the agent as the user's next message; Skip sends a short note. Once either is accepted the form collapses into a
// read-only summary of the answers, which is also what a reopened thread shows.
internal sealed class AgentFormCard : Border
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentFormCard>();

    private readonly AgentUiFormNode _node;
    private readonly AgentUiSurfaceServices _services;
    private readonly AgentFormFieldEditor[] _editors;
    private readonly StackPanel _form = new() { Spacing = 12 };
    private readonly Border _summary;
    private AgentUiFormResult? _shownResult;
    private CancellationTokenSource? _loading;
    private bool _busy;

    public AgentFormCard(AgentUiFormNode node, AgentUiSurfaceServices services)
    {
        _node = node;
        _services = services;
        _editors = node.Fields.Select(field => AgentFormFieldEditor.Create(field, services)).ToArray();
        foreach (AgentFormFieldEditor editor in _editors)
            _form.Children.Add(editor.Root);

        SubmitButton = CreateButton("FormSubmitButton", node.SubmitLabel ?? AgentStrings.SurfaceFormSubmit, Icon.Send);
        SubmitButton.Classes.Add("accent");
        SubmitButton.Click += (_, _) => OnSubmit();
        SkipButton = CreateButton("FormSkipButton", node.SkipLabel ?? AgentStrings.SurfaceFormSkip, Icon.ArrowForward);
        SkipButton.Click += (_, _) => OnSkip();
        _form.Children.Add(new WrapPanel { ItemSpacing = 6, LineSpacing = 6, Children = { SubmitButton, SkipButton } });

        _summary = new Border
        {
            Name = "FormSummary",
            Padding = new Thickness(9, 7),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            IsVisible = false
        };
        _summary.Bind(BackgroundProperty, _summary.GetResourceObservable("ControlAltFillColorSecondaryBrush"));
        _summary.Bind(BorderBrushProperty, _summary.GetResourceObservable("DividerStrokeColorDefaultBrush"));

        Child = new Panel { Children = { _form, _summary } };
        UpdateState();
    }

    internal IReadOnlyList<AgentFormFieldEditor> Editors => _editors;
    internal Button SubmitButton { get; }
    internal Button SkipButton { get; }
    internal Border Summary => _summary;
    internal bool IsCompleted => _services.Choices.FormResult is not null;
    internal Task ImagesLoaded { get; private set; } = Task.CompletedTask;

    internal T Editor<T>(string id) where T : AgentFormFieldEditor
        => _editors.OfType<T>().Single(editor => editor.Field.Id == id);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _services.Choices.Changed += UpdateState;
        UpdateState();
        foreach (AgentFormFieldEditor editor in _editors)
            editor.Attach(this);
        if (!IsCompleted)
        {
            _loading = new CancellationTokenSource();
            CancellationToken ct = _loading.Token;
            ImagesLoaded = Task.WhenAll(_editors.Select(editor => editor.LoadImagesAsync(_services.ProjectDirectory, ct)));
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _services.Choices.Changed -= UpdateState;
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = null;
        foreach (AgentFormFieldEditor editor in _editors)
            editor.Detach();
    }

    private void UpdateState()
    {
        AgentUiFormResult? result = _services.Choices.FormResult;
        _form.IsVisible = result is null;
        _summary.IsVisible = result is not null;
        if (result is not null && !ReferenceEquals(result, _shownResult))
        {
            _shownResult = result;
            _summary.Child = BuildSummary(result);
            foreach (AgentFormFieldEditor editor in _editors)
                editor.Detach();
        }
        SubmitButton.IsEnabled = !_busy;
        SkipButton.IsEnabled = !_busy;
    }

    private async void OnSubmit()
    {
        if (_busy || IsCompleted)
            return;

        AgentFormFieldEditor? firstInvalid = null;
        foreach (AgentFormFieldEditor editor in _editors)
        {
            if (!editor.Validate())
                firstInvalid ??= editor;
        }
        if (firstInvalid is not null)
        {
            firstInvalid.FocusInput();
            return;
        }

        var values = new JsonObject();
        foreach (AgentFormFieldEditor editor in _editors)
            values[editor.Field.Id] = editor.GetValue();
        JsonElement element = JsonSerializer.SerializeToElement(values);
        string prompt = AgentFormAnswers.BuildSubmitPrompt(_services.SurfaceTitle, _node, element, _services.FrameRate);
        await CompleteAsync(AgentUiFormResult.Submit(element), _node.SubmitLabel ?? AgentStrings.SurfaceFormSubmit, prompt, SubmitButton);
    }

    private async void OnSkip()
    {
        if (_busy || IsCompleted)
            return;
        await CompleteAsync(AgentUiFormResult.Skip(), _node.SkipLabel ?? AgentStrings.SurfaceFormSkip,
            AgentFormAnswers.BuildSkipPrompt(_services.SurfaceTitle), SkipButton);
    }

    private async Task CompleteAsync(AgentUiFormResult result, string label, string prompt, Control source)
    {
        _busy = true;
        UpdateState();
        try
        {
            await _services.CompleteFormAsync(result, label, prompt, source);
        }
        catch (Exception ex) when (!Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(ex))
        {
            s_logger.LogWarning(ex, "Could not finish an agent Generative UI form.");
        }
        finally
        {
            _busy = false;
            UpdateState();
        }
    }

    private Control BuildSummary(AgentUiFormResult result)
    {
        var stack = new StackPanel { Spacing = 5 };
        Grid.SetIsSharedSizeScope(stack, true);
        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        header.Children.Add(new FluentIcon
        {
            Icon = result.Skipped ? Icon.ArrowForward : Icon.CheckmarkCircle,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(new TextBlock
        {
            Name = "FormSummaryState",
            Text = result.Skipped ? AgentStrings.SurfaceFormSkipped : AgentStrings.SurfaceFormSubmitted,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        stack.Children.Add(header);

        if (!result.Skipped && result.Values is { } values)
        {
            Rational frameRate = _services.FrameRate;
            foreach (AgentUiFormField field in _node.Fields)
                stack.Children.Add(BuildSummaryRow(field, values, frameRate));
        }
        return stack;
    }

    private static Control BuildSummaryRow(AgentUiFormField field, JsonElement values, Rational frameRate)
    {
        string? answer = AgentFormAnswers.Format(field, values, frameRate);
        var grid = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = "FormSummaryLabel" }, new ColumnDefinition(GridLength.Star) },
            ColumnSpacing = 8,
            Name = "FormSummaryRow"
        };
        grid.Children.Add(new TextBlock
        {
            Text = field.Label,
            Classes = { "agent-caption" },
            MaxWidth = 150,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Top
        });

        var value = new WrapPanel { ItemSpacing = 4, LineSpacing = 2 };
        foreach (uint color in SummaryColors(field, values))
            value.Children.Add(AgentFormFieldEditor.CreateSwatch(color, 12));
        var text = new SelectableTextBlock
        {
            Name = "FormSummaryValue",
            Text = answer ?? AgentStrings.SurfaceFormNoAnswer,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        if (answer is null)
            text.Classes.Add("agent-caption");
        value.Children.Add(text);
        Grid.SetColumn(value, 1);
        grid.Children.Add(value);
        AutomationProperties.SetName(grid, field.Label);
        return grid;
    }

    private static IEnumerable<uint> SummaryColors(AgentUiFormField field, JsonElement values)
    {
        if (values.ValueKind != JsonValueKind.Object || !values.TryGetProperty(field.Id, out JsonElement value))
            yield break;
        IEnumerable<JsonElement> items = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [value];
        foreach (JsonElement item in items)
        {
            string? text = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (field is AgentUiChoiceField choice)
                text = choice.Options.FirstOrDefault(option => option.Id == text)?.Color;
            else if (field is not (AgentUiColorField or AgentUiPaletteField))
                text = null;
            if (AgentUiFormValues.TryParseColor(text, out uint argb))
                yield return argb;
        }
    }

    private static Button CreateButton(string name, string label, Icon icon)
    {
        var button = new Button
        {
            Name = name,
            Padding = new Thickness(10, 5),
            MinHeight = 30,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new FluentIcon { Icon = icon, FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        AutomationProperties.SetName(button, label);
        return button;
    }
}
