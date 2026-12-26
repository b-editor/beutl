using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab.ViewModels;
using FluentAvalonia.Core;

namespace Beutl.Editor.Components.OutputTab.Views;

public sealed class OutputPickerFlyout(OutputPickerViewModel viewModel)
    : ConfirmablePickerFlyout<OutputPickerFlyout, OutputPickerFlyoutPresenter>
{
    public event TypedEventHandler<OutputPickerFlyout, MoreMenuRequestedArgs>? MoreMenuRequested;

    public OutputPickerViewModel ViewModel { get; } = viewModel;

    protected override OutputPickerFlyoutPresenter CreatePickerPresenter()
    {
        var pfp = new OutputPickerFlyoutPresenter();
        pfp.Pinned += item => ViewModel.Pin(item);
        pfp.Unpinned += item => ViewModel.Unpin(item);
        pfp.MoreMenuRequested += (item, anchor) =>
            MoreMenuRequested?.Invoke(this, new MoreMenuRequestedArgs(item, anchor));

        // The check boxes come from Beutl.Controls' item template, which cannot name a usage feature itself.
        pfp.Styles.Add(
            new Style(x => x.OfType<CheckBox>().Name("CheckButton"))
            {
                Setters = { new Setter(UsageTracking.FeatureProperty, "Output.CheckProfile") },
            }
        );

        pfp.ProfileItems = ViewModel.ProfileItems;
        pfp.PresetItems = ViewModel.PresetItems;
        pfp.ShowPresets = ViewModel.ShowPresets.Value;

        // The observables below start with the presenter's value, so it takes the view model's selection first.
        pfp.SelectedProfile = ViewModel.SelectedProfile.Value;
        pfp.SelectedPreset = ViewModel.SelectedPreset.Value;

        pfp.GetObservable(OutputPickerFlyoutPresenter.SelectedProfileProperty)
            .Subscribe(v => ViewModel.SelectedProfile.Value = v);
        pfp.GetObservable(OutputPickerFlyoutPresenter.SelectedPresetProperty)
            .Subscribe(v => ViewModel.SelectedPreset.Value = v);
        pfp.GetObservable(OutputPickerFlyoutPresenter.SearchTextProperty)
            .Subscribe(v => ViewModel.SearchText.Value = v);
        pfp.GetObservable(OutputPickerFlyoutPresenter.ShowPresetsProperty)
            .Subscribe(v => ViewModel.ShowPresets.Value = v);

        IDisposable profileSub = ViewModel.SelectedProfile.Subscribe(v => pfp.SelectedProfile = v);
        IDisposable presetSub = ViewModel.SelectedPreset.Subscribe(v => pfp.SelectedPreset = v);
        pfp.DetachedFromVisualTree += (_, _) =>
        {
            profileSub.Dispose();
            presetSub.Dispose();
        };
        return pfp;
    }
}

public sealed record MoreMenuRequestedArgs(PinnableLibraryItem Item, Control Anchor);
