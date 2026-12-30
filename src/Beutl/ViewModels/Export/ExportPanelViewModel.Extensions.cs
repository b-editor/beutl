using System.Text.Json.Nodes;
using Avalonia.Controls;
using Beutl.Api.Services;
using Beutl.Editor.Components.OutputTab;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.ViewModels.Export;

// The outputs that extensions add. Each is a purpose of its own after those of Beutl, with the control that the extension gives
// it, and runs in the queue like the others.
internal sealed partial class ExportPanelViewModel
{
    // What the page shows in place of the settings while a purpose of an extension is chosen.
    public ReactivePropertySlim<ExportExtensionOutput?> Extension { get; } = new();

    public ReactivePropertySlim<bool> HasExtension { get; } = new();

    // Extensions can be turned on and off while Beutl runs.
    private void UpdateExtensionPurposes()
    {
        // They would get a scene with nothing in it.
        OutputExtension[] extensions = _elsewhere is not null ? [] : [.. _service.Extensions.Where(extension => extension is not SceneOutputExtension)];
        ExportPurposeViewModel[] shown = [.. Purposes.Where(purpose => purpose.Extension is not null)];
        if (shown.Select(purpose => purpose.Extension).SequenceEqual(extensions)) return;

        foreach (ExportPurposeViewModel purpose in shown) Purposes.Remove(purpose);
        Purposes.AddRange([.. extensions.Select(extension => new ExportPurposeViewModel(extension, () => SelectExtension(extension, null)))]);
        if (Extension.Value is { } current && !extensions.Contains(current.Extension)) SelectPurpose(ExportPurpose.Mp4);
        else MarkPurpose();
    }

    private void SelectExtension(OutputExtension extension, JsonObject? settings)
    {
        if (_service.Create(extension, settings) is not { } item) return;

        ShowExtension(new ExportExtensionOutput(item, new QueuedOutputExecution(item, ExportAndWaitAsync, Stop)));
        _preset = null;
        Purpose.Value = ExportPurpose.Extension;
        MarkPurpose();
        ShowsPicture.Value = false;
        UpdatePresets();
        Describe();
        Check(atOnce: true);
    }

    private void ShowExtension(ExportExtensionOutput? output)
    {
        ExportExtensionOutput? before = Extension.Value;
        Extension.Value = output;
        HasExtension.Value = output is not null;
        // One that its control has put in the queue belongs to the queue.
        if (before is not null && !_service.Items.Contains(before.Item)) Discard(before.Item);
    }

    private void LoadExtension(OutputProfileItem item)
    {
        if (ReadSettings(item) is { } settings) SelectExtension(item.Context.Extension, settings);
    }

    // Hands the output over to the queue. The page goes on with another one that is set the same way.
    private OutputProfileItem? TakeExtensionItem()
    {
        if (Extension.Value?.Item is not { } item || ReadSettings(item) is not { } settings) return null;

        OutputExtension extension = item.Context.Extension;
        if (_service.Items.Contains(item)) return _service.Create(extension, settings);

        Extension.Value = null;
        SelectExtension(extension, settings);
        return item;
    }

    private JsonObject? ReadSettings(OutputProfileItem item)
        => ExtensionGuard.Call(item.Context.Extension, _editor.GetRequiredService<INotificationService>(), () =>
        {
            var settings = new JsonObject();
            item.Context.WriteToJson(settings);
            return settings;
        });
}

// An output of an extension with what its control starts and stops it through.
internal sealed class ExportExtensionOutput(OutputProfileItem item, IOutputExecutionController execution)
{
    public OutputProfileItem Item => item;

    public OutputExtension Extension => item.Context.Extension;

    public Control? CreateControl()
    {
        Control? control = ExtensionGuard.Call(Extension, item.EditorContext.GetService<INotificationService>(),
            () => Extension.TryCreateControl(item.EditorContext, item.Context, execution, out Control? created) ? created : null);
        control?.DataContext = item.Context;
        return control;
    }
}
