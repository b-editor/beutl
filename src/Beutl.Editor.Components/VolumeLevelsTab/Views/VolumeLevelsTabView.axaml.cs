using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.VolumeLevelsTab.ViewModels;
using Beutl.Editor.Services;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.VolumeLevelsTab.Views;

internal sealed partial class VolumeLevelsTabView : UserControl
{
    private readonly CompositeDisposable _disposables = [];

    public VolumeLevelsTabView()
    {
        InitializeComponent();
        targetField.Limit((float)VolumeTarget.LeastLufs, (float)VolumeTarget.MostLufs, 1f);
        targetField.ShowsRange = false;
        targetField.AddHandler(PropertyEditor.ValueChangedEvent, (_, _) =>
        {
            if (ViewModel is { } viewModel) viewModel.TargetLufs.Value = targetField.Value;
        });
    }

    private VolumeLevelsTabViewModel? ViewModel => DataContext as VolumeLevelsTabViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Follow();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Follow();
    }

    // The tab gets another view each time it is shown.
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _disposables.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    private void Follow()
    {
        _disposables.Clear();
        if (ViewModel is not { } viewModel) return;

        viewModel.TargetLufs.Subscribe(lufs => targetField.Value = lufs).AddTo(_disposables);
        viewModel.ReferenceName.Subscribe(name => basisSwitch.Words =
        [
            new SwitchWord(name, Strings.LevelVolume_Element_Tip),
            new SwitchWord(Strings.LevelVolume_Average, Strings.LevelVolume_Average_Tip),
            new SwitchWord(Strings.LevelVolume_Value, Strings.LevelVolume_Value_Tip),
        ]).AddTo(_disposables);
    }

    private void RowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: VolumeLevelRowViewModel row }) ViewModel?.Toggle(row);
    }

    private void ApplyClick(object? sender, RoutedEventArgs e) => ViewModel?.Apply();

    private void CancelClick(object? sender, RoutedEventArgs e) => ViewModel?.Stop();
}
