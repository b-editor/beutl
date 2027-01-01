using System.Text.Json.Nodes;
using Beutl.Controls.Curves;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Media;
using Beutl.Media.Source;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.CurvesTab.ViewModels;

public sealed partial class CurvesTabViewModel : EffectToolTabViewModel<Curves>
{
    private readonly IPreviewPlayer _player;

    public CurvesTabViewModel(IEditorContext editorContext)
        : base(editorContext, Strings.Curves)
    {
        _player = editorContext.GetService<IPreviewPlayer>()!;

        SourceBitmap.Value = _player.PreviewImage.Value;

        _player.AfterRendered.CombineLatest(IsSelected)
            .ObserveOnUIDispatcher()
            .Subscribe(_ =>
            {
                if (!IsSelected.Value) return;

                SourceBitmap.Value = _player.PreviewImage.Value;
                UpdateHistogramForCurrentGroup();
            })
            .DisposeWith(Disposables);

        CurveGroups =
        [
            new CurveGroupItem(CurveGroup.Custom, Strings.CustomCurve),
            new CurveGroupItem(CurveGroup.HueVsHue, Strings.HueVsHue),
            new CurveGroupItem(CurveGroup.HueVsSaturation, Strings.HueVsSaturation),
            new CurveGroupItem(CurveGroup.HueVsLuminance, Strings.HueVsLuminance),
            new CurveGroupItem(CurveGroup.LuminanceVsSaturation, Strings.LuminanceVsSaturation),
            new CurveGroupItem(CurveGroup.SaturationVsSaturation, Strings.SaturationVsSaturation),
        ];

        CustomCurveChannels =
        [
            new CustomCurveChannelItem(CustomCurveChannel.Master, Strings.Master),
            new CustomCurveChannelItem(CustomCurveChannel.Red, Strings.Red),
            new CustomCurveChannelItem(CustomCurveChannel.Green, Strings.Green),
            new CustomCurveChannelItem(CustomCurveChannel.Blue, Strings.Blue),
        ];

        SelectedGroupItem = new ReactivePropertySlim<CurveGroupItem?>(CurveGroups.FirstOrDefault());
        SelectedChannelItem = new ReactivePropertySlim<CustomCurveChannelItem?>(CustomCurveChannels.FirstOrDefault());

        SelectedGroupItem
            .Where(v => v != null)
            .Select(v => v!.Group)
            .Subscribe(group => SelectedGroup.Value = group)
            .DisposeWith(Disposables);

        SelectedGroup
            .Subscribe(group =>
            {
                CurveGroupItem? item = CurveGroups.FirstOrDefault(v => v.Group == group);
                if (!EqualityComparer<CurveGroupItem?>.Default.Equals(SelectedGroupItem.Value, item))
                {
                    SelectedGroupItem.Value = item;
                }

                UpdateHistogramForCurrentGroup();
            })
            .DisposeWith(Disposables);

        ShowCustom = SelectedGroup
            .Select(x => x == CurveGroup.Custom)
            .ToReadOnlyReactivePropertySlim(true)
            .DisposeWith(Disposables)!;

        SelectedChannelItem
            .Where(v => v != null)
            .Select(v => v!.Channel)
            .Subscribe(channel => SelectedChannel.Value = channel)
            .DisposeWith(Disposables);

        SelectedChannel
            .Subscribe(channel =>
            {
                CustomCurveChannelItem? item = CustomCurveChannels.FirstOrDefault(v => v.Channel == channel);
                if (!EqualityComparer<CustomCurveChannelItem?>.Default.Equals(SelectedChannelItem.Value, item))
                {
                    SelectedChannelItem.Value = item;
                }
            })
            .DisposeWith(Disposables);

        SelectedVisualization = SelectedGroup
            .CombineLatest(SelectedChannel, ToVisualization)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);
        SelectedCurve = SelectedVisualization
            .Select(CurveFor)
            .Switch()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);

        bool hasEyedropper = editorContext.GetService<IPreviewEyedropper>() is not null;
        CanPickColor = SelectedGroup
            .CombineLatest(HasEffect, (group, hasEffect) => hasEyedropper && hasEffect && IsHueGroup(group))
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);
        ShowColorRange = CanPickColor
            .CombineLatest(HasPickedColor, IsPickingColor, (canPick, picked, picking) => canPick && picked && !picking)
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(Disposables);
        InitializeColorRange();
    }

    private static CurveVisualization ToVisualization(CurveGroup group, CustomCurveChannel channel)
        => (group, channel) switch
        {
            (CurveGroup.Custom, CustomCurveChannel.Master) => CurveVisualization.Master,
            (CurveGroup.Custom, CustomCurveChannel.Red) => CurveVisualization.Red,
            (CurveGroup.Custom, CustomCurveChannel.Green) => CurveVisualization.Green,
            (CurveGroup.Custom, CustomCurveChannel.Blue) => CurveVisualization.Blue,
            (CurveGroup.HueVsHue, _) => CurveVisualization.HueVsHue,
            (CurveGroup.HueVsSaturation, _) => CurveVisualization.HueVsSaturation,
            (CurveGroup.HueVsLuminance, _) => CurveVisualization.HueVsLuminance,
            (CurveGroup.LuminanceVsSaturation, _) => CurveVisualization.LuminanceVsSaturation,
            (CurveGroup.SaturationVsSaturation, _) => CurveVisualization.SaturationVsSaturation,
            _ => CurveVisualization.None
        };

    private IObservable<CurvePresenterViewModel?> CurveFor(CurveVisualization visualization)
        => visualization switch
        {
            CurveVisualization.Master => MasterCurve,
            CurveVisualization.Red => RedCurve,
            CurveVisualization.Green => GreenCurve,
            CurveVisualization.Blue => BlueCurve,
            CurveVisualization.HueVsHue => HueVsHue,
            CurveVisualization.HueVsSaturation => HueVsSaturation,
            CurveVisualization.HueVsLuminance => HueVsLuminance,
            CurveVisualization.LuminanceVsSaturation => LuminanceVsSaturation,
            CurveVisualization.SaturationVsSaturation => SaturationVsSaturation,
            _ => Observable.Return<CurvePresenterViewModel?>(null)
        };

    public override ToolTabExtension Extension => CurvesTabExtension.Instance;

    public IReadOnlyList<CurveGroupItem> CurveGroups { get; }

    public IReadOnlyList<CustomCurveChannelItem> CustomCurveChannels { get; }

    public ReactivePropertySlim<Ref<Bitmap>?> SourceBitmap { get; } = new();

    public CurveVisualizationRenderer Renderer { get; } = new();

    public ReactivePropertySlim<CurvePresenterViewModel?> MasterCurve { get; } = new();

    public ReactivePropertySlim<CurvePresenterViewModel?> RedCurve { get; } = new();

    public ReactivePropertySlim<CurvePresenterViewModel?> GreenCurve { get; } = new();

    public ReactivePropertySlim<CurvePresenterViewModel?> BlueCurve { get; } = new();

    public ReactivePropertySlim<CurvePresenterViewModel?> HueVsHue { get; } = new();

    public ReactivePropertySlim<CurvePresenterViewModel?> HueVsSaturation { get; } = new();

    public ReactivePropertySlim<CurvePresenterViewModel?> HueVsLuminance { get; } = new();

    public ReactivePropertySlim<CurvePresenterViewModel?> LuminanceVsSaturation { get; } = new();

    public ReactivePropertySlim<CurvePresenterViewModel?> SaturationVsSaturation { get; } = new();

    public ReactivePropertySlim<CurveGroupItem?> SelectedGroupItem { get; }

    public ReactivePropertySlim<CurveGroup> SelectedGroup { get; } = new(CurveGroup.Custom);

    public ReactivePropertySlim<CustomCurveChannelItem?> SelectedChannelItem { get; }

    public ReactivePropertySlim<CustomCurveChannel> SelectedChannel { get; } = new(CustomCurveChannel.Master);

    public ReadOnlyReactivePropertySlim<bool> ShowCustom { get; }

    // The curve the editor shows, and how it draws it.
    public ReadOnlyReactivePropertySlim<CurvePresenterViewModel?> SelectedCurve { get; }

    public ReadOnlyReactivePropertySlim<CurveVisualization> SelectedVisualization { get; }

    public override void ReadFromJson(JsonObject json)
    {
        if (json.TryGetPropertyValueAsJsonValue("selectedGroup", out int selectedGroup))
        {
            SelectedGroup.Value = (CurveGroup)selectedGroup;
        }

        if (json.TryGetPropertyValueAsJsonValue("selectedChannel", out int selectedChannel))
        {
            SelectedChannel.Value = (CustomCurveChannel)selectedChannel;
        }

        ReadEffectFromJson(json);
        ReadPinFromJson(json);
    }

    public override void WriteToJson(JsonObject json)
    {
        json["selectedGroup"] = (int)SelectedGroup.Value;
        json["selectedChannel"] = (int)SelectedChannel.Value;
        WriteEffectToJson(json);
        WritePinToJson(json);
    }

    // Shows the effect in the tab, with the curve of the property when one is given.
    internal static void Open(IEditorContext editorContext, Curves curves, string? propertyName = null)
    {
        CurvesTabViewModel tab = ToolTabReuse.Find<CurvesTabViewModel>(
                                     editorContext,
                                     t => t.Effect.Value == curves,
                                     t => t.Effect.Value is null,
                                     retargetAnyOpen: true)
                                 ?? new CurvesTabViewModel(editorContext);
        tab.Effect.Value = curves;
        if (propertyName != null) tab.SelectCurveByPropertyName(propertyName);
        editorContext.OpenToolTab(tab);
    }

    public void SelectCurveByPropertyName(string propertyName)
    {
        switch (propertyName)
        {
            case nameof(Curves.MasterCurve):
                SelectedGroup.Value = CurveGroup.Custom;
                SelectedChannel.Value = CustomCurveChannel.Master;
                break;
            case nameof(Curves.RedCurve):
                SelectedGroup.Value = CurveGroup.Custom;
                SelectedChannel.Value = CustomCurveChannel.Red;
                break;
            case nameof(Curves.GreenCurve):
                SelectedGroup.Value = CurveGroup.Custom;
                SelectedChannel.Value = CustomCurveChannel.Green;
                break;
            case nameof(Curves.BlueCurve):
                SelectedGroup.Value = CurveGroup.Custom;
                SelectedChannel.Value = CustomCurveChannel.Blue;
                break;
            case nameof(Curves.HueVsHue):
                SelectedGroup.Value = CurveGroup.HueVsHue;
                break;
            case nameof(Curves.HueVsSaturation):
                SelectedGroup.Value = CurveGroup.HueVsSaturation;
                break;
            case nameof(Curves.HueVsLuminance):
                SelectedGroup.Value = CurveGroup.HueVsLuminance;
                break;
            case nameof(Curves.LuminanceVsSaturation):
                SelectedGroup.Value = CurveGroup.LuminanceVsSaturation;
                break;
            case nameof(Curves.SaturationVsSaturation):
                SelectedGroup.Value = CurveGroup.SaturationVsSaturation;
                break;
        }
    }

    private protected override void SetEditors(Curves? effect)
    {
        ClearEditors();

        if (effect == null)
            return;

        var history = EditorContext.GetService<HistoryManager>()!;

        MasterCurve.Value = CreateCurve(effect.MasterCurve, history);
        RedCurve.Value = CreateCurve(effect.RedCurve, history);
        GreenCurve.Value = CreateCurve(effect.GreenCurve, history);
        BlueCurve.Value = CreateCurve(effect.BlueCurve, history);
        HueVsHue.Value = CreateCurve(effect.HueVsHue, history);
        HueVsSaturation.Value = CreateCurve(effect.HueVsSaturation, history);
        HueVsLuminance.Value = CreateCurve(effect.HueVsLuminance, history);
        LuminanceVsSaturation.Value = CreateCurve(effect.LuminanceVsSaturation, history);
        SaturationVsSaturation.Value = CreateCurve(effect.SaturationVsSaturation, history);
        ObserveHueCurves(effect);

        CloseWhenDetached(effect);
    }

    private CurvePresenterViewModel CreateCurve(IProperty<CurveMap> property, HistoryManager history)
    {
        var vm = new CurvePresenterViewModel(property, history);
        EffectDisposables.Add(vm);
        return vm;
    }

    private protected override void ClearEditors()
    {
        // Another effect can take the tab with the same curve shown, which keeps CanPickColor on, so the pick ends here.
        ClearPickedColor();
        EffectDisposables.Clear();

        MasterCurve.Value = null;
        RedCurve.Value = null;
        GreenCurve.Value = null;
        BlueCurve.Value = null;
        HueVsHue.Value = null;
        HueVsSaturation.Value = null;
        HueVsLuminance.Value = null;
        LuminanceVsSaturation.Value = null;
        SaturationVsSaturation.Value = null;
    }

    private void UpdateHistogramForCurrentGroup()
    {
        HistogramCategory requiredCategory = GetRequiredCategory(SelectedGroup.Value);
        Renderer.UpdateHistogram(SourceBitmap.Value, requiredCategory);
    }

    private static HistogramCategory GetRequiredCategory(CurveGroup group)
    {
        return group switch
        {
            CurveGroup.Custom => HistogramCategory.Rgb,
            CurveGroup.HueVsHue => HistogramCategory.Hue,
            CurveGroup.HueVsSaturation => HistogramCategory.Hue,
            CurveGroup.HueVsLuminance => HistogramCategory.Hue,
            CurveGroup.LuminanceVsSaturation => HistogramCategory.Luminance,
            CurveGroup.SaturationVsSaturation => HistogramCategory.Saturation,
            _ => HistogramCategory.None
        };
    }
}
