using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.LutLibrary;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.Components.SceneInputs.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Services;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public sealed partial class PropertyEditorMenu : UserControl
{
    private IDisposable? _componentSubscription;
    private IDisposable? _linkFailureSubscription;
    private IDisposable? _fieldSubscription;
    private Control? _field;
    private ExpressionEditorFlyout? _expressionFlyout;
    private LoopFlyout? _loopFlyout;
    private int _deinterlaceProbeVersion;
    private bool _menuInitialized;
    private readonly string _sceneInputGroupName = $"sceneInput-{Guid.NewGuid():N}";

    // Menu items constructed lazily on first Menu_Opening so creating property rows does not build 35+ flyout items.
    private FAMenuFlyoutItem? resetItem;
    // These are only in the menu of a field.
    private FAMenuFlyoutItem? startMovementItem;
    private FAMenuFlyoutItem? hostCommandItem;
    private FAMenuFlyoutItem? previousKeyFrameItem;
    private FAMenuFlyoutItem? nextKeyFrameItem;
    private FAMenuFlyoutSeparator? allPropertiesSeparator;
    private FAMenuFlyoutItem? allPropertiesItem;
    private FAMenuFlyoutItem? matchOtherElementsItem;
    private FAMenuFlyoutItem? separateComponentsItem;
    private FAMenuFlyoutItem? unseparateComponentsItem;
    private FAMenuFlyoutItem? editAnimationItem;
    private FAMenuFlyoutItem? editInlineAnimationItem;
    private FAMenuFlyoutItem? removeAnimationItem;
    private FAMenuFlyoutSeparator? loopSeparator;
    private FAMenuFlyoutItem? loopItem;
    private FAMenuFlyoutItem? convertLoopItem;
    private FAMenuFlyoutSeparator? lutFoldersSeparator;
    private FAMenuFlyoutSubItem? lutFoldersMenu;
    private FAToggleMenuFlyoutItem? toggleLivePreview;
    private FAToggleMenuFlyoutItem? uniformEditorToggle;
    private FAMenuFlyoutSubItem? transferInterpretationMenu;
    private FAMenuFlyoutSubItem? deinterlaceMenu;
    private FAMenuFlyoutItem? deinterlaceStatusItem;
    private FAMenuFlyoutSubItem? deinterlaceFieldOrderMenu;
    private FAMenuFlyoutSubItem? deinterlaceMethodMenu;
    private FAMenuFlyoutSubItem? deinterlaceFrameRateMenu;
    private FAMenuFlyoutSeparator? expressionSeparator;
    private FAMenuFlyoutItem? editExpressionItem;
    private FAMenuFlyoutItem? convertExpressionItem;
    private FAMenuFlyoutItem? removeExpressionItem;
    private FAMenuFlyoutItem? linkToAnotherPropertyItem;
    private FAMenuFlyoutSubItem? linkToSceneInputMenu;
    private FAMenuFlyoutItem? unlinkSceneInputItem;
    private FAMenuFlyoutSeparator? sceneInputSeparator;
    private FAMenuFlyoutItem? showConnectedPropertiesItem;
    private FAMenuFlyoutItem? renameSceneInputItem;
    private FAMenuFlyoutItem? deleteSceneInputItem;
    private FAMenuFlyoutSeparator? fieldResetSeparator;
    private FAMenuFlyoutItem? revertToSceneValueItem;
    private FAMenuFlyoutSeparator? namedValueSeparator;
    private FAMenuFlyoutItem? renameNamedValueItem;
    private FAMenuFlyoutItem? moveNamedValueUpItem;
    private FAMenuFlyoutItem? moveNamedValueDownItem;
    private FAMenuFlyoutItem? deleteNamedValueItem;
    private FAMenuFlyoutSeparator? markerSeparator;
    private FAMenuFlyoutItem? addMarkerItem;
    private FAMenuFlyoutSeparator? copyPropertyPathSeparator;
    private FAMenuFlyoutItem? copyPropertyPathItem;
    private FAMenuFlyoutItem? copyGetPropertyCodeItem;
    private FAMenuFlyoutSubItem? copyPropertyPathSubItem;
    private FAMenuFlyoutSubItem? copyGetPropertyCodeSubItem;

    internal bool EditComponentsInFlyout { get; init; }

    // In a field of the element panel. The button is a diamond that adds and removes keyframes, there while it has
    // something to say or can start a movement, and the menu opens with a right click anywhere on the field.
    internal bool IsField
    {
        get;
        init
        {
            field = value;
            // Tab goes from value to value.
            menuButton.IsTabStop = !value;
            symbolIcon.Classes.Set("field", value);
            Margin = value ? new Avalonia.Thickness(-7, 0, 5, 0) : new Avalonia.Thickness(0, 0, 4, 0);
            // The field itself says that the elements it stands for hold different values.
            valueDifferenceBadge.Opacity = value ? 0 : 1;
        }
    }

    // Uses the field-style flyout menu (start movement, reset at bottom, all properties) while keeping the
    // visible MoreVertical button when set without IsField (e.g. the heading above separated components).
    internal bool UsesFieldMenuLayout { get; init; }

    private bool UsesFieldMenu => IsField || UsesFieldMenuLayout;

    // Whether a field shows the diamond while its value does not move, as those of numbers do.
    internal bool ShowsAtRest { get; init; }

    // Opens the menu with a right click anywhere on field, which holds this menu's button. A text being edited keeps the
    // menu of its text box, which a right press on any other field must not start to edit.
    internal void OpenFrom(Control field)
    {
        FieldKeyFrameNavigation.Follow(this, field);
        _field = field;
        field.ContextFlyout = MenuFlyout;
        field.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(field).Properties.IsRightButtonPressed && !field.IsKeyboardFocusWithin)
                e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    public PropertyEditorMenu()
    {
        InitializeComponent();
        Bind(ToolTip.TipProperty, this.GetObservable(DataContextProperty)
            .Select(v => v is PropertyEditorViewModel viewModel
                ? ObserveTipState(viewModel)
                : Observable.ReturnThenNever<string?>(null))
            .Switch()
            .CombineLatest(_markerTip, JoinTips));
    }

    // The editor of the row's own property: the one the menu's DataContext belongs to, or the row's own when the row
    // shows another property's editor.
    private static PropertyEditorViewModel RowEditor(PropertyEditorViewModel model) => model.LinkedFrom ?? model;

    // RowEditor while its property can be edited, or null.
    private PropertyEditorViewModel? EditableRow
        => DataContext is PropertyEditorViewModel model
           && RowEditor(model) is { IsDisposed: false, CanEditProperty.Value: true } row
            ? row
            : null;

    private IObservable<string?> ObserveTipState(PropertyEditorViewModel viewModel)
        => IsField ? ObserveFieldTip(viewModel) : ObserveRowTip(viewModel);

    // Says what a click does: the menu is a right click away on every field, so the tip leaves that out.
    private static IObservable<string?> ObserveFieldTip(PropertyEditorViewModel viewModel)
        => viewModel.IsAtKeyFrame.CombineLatest(viewModel.HasAnimation, ObserveExpressionState(viewModel),
            (atKeyFrame, hasAnimation, expression) => hasAnimation || expression is null
                ? atKeyFrame ? CommandNames.RemoveKeyFrame : CommandNames.InsertKeyFrame
                : expression);

    private static IObservable<string?> ObserveRowTip(PropertyEditorViewModel viewModel)
        => viewModel.HasAnimation.CombineLatest(ObserveExpressionState(viewModel), (hasAnimation, expression) =>
        {
            if (!hasAnimation && expression is null) return null;

            string tip = $"- {MessageStrings.RightClickToShowMenu}";
            if (hasAnimation) tip += $"\n- {MessageStrings.AnimationIsEnabled}";
            if (expression is not null) tip += $"\n- {expression}";
            return tip;
        });

    // What the property's expression does: it follows another property, or it is any other expression. An editor that takes
    // the place of the property's own edits the followed property itself; the own one asks where the links end.
    private static IObservable<string?> ObserveExpressionState(PropertyEditorViewModel viewModel)
    {
        if (viewModel.LinkedFrom is not null)
            return DescribeLink(viewModel.EngineProperties.FirstOrDefault());

        return viewModel.HasExpression
            .CombineLatest(viewModel.HasLink, (hasExpression, hasLink) => (hasExpression, hasLink))
            .Select(state => state.hasLink && viewModel.EngineProperties.FirstOrDefault() is { } property
                ? PropertyLinks.ObserveEdited(property).Select(DescribeLink).Switch()
                : Observable.ReturnThenNever(state.hasExpression ? MessageStrings.ExpressionIsSet : null))
            .Switch();
    }

    // The properties that a row joins follow those of one object, so the first says what they follow.
    private static IObservable<string?> DescribeLink(IProperty? followed)
    {
        if (followed is null) return Observable.ReturnThenNever<string?>(MessageStrings.LinkedPropertyNotInScene);

        if (SceneInput.Find(followed) is { } input)
        {
            return input.Name.GetObservable()
                .Select(name => string.Format(CultureInfo.CurrentCulture, MessageStrings.LinkedToSceneInput, name));
        }

        string property = Property.GetLocalizedName(followed);
        return ToolTabHeaderHelper
            .ObserveElementLabel((followed.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<Element>(includeSelf: true))
            .Select(label => string.Format(CultureInfo.CurrentCulture, MessageStrings.LinkedToProperty,
                property, string.IsNullOrWhiteSpace(label) ? Strings.Element : label));
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _deinterlaceProbeVersion++;
        _loopFlyout?.Hide();

        _componentSubscription?.Dispose();
        _componentSubscription = null;
        _linkFailureSubscription?.Dispose();
        _linkFailureSubscription = null;

        if (_menuInitialized)
        {
            SyncMenuForDataContext();
        }

        if (DataContext is PropertyEditorViewModel model)
        {
            PropertyEditorViewModel own = RowEditor(model);
            if (own.GetService<IPropertyLinkSelection>() is { } linkSelection)
            {
                _linkFailureSubscription = linkSelection.Failure
                    .Where(failure => failure.Source.Matches(own))
                    .Subscribe(failure => ShowLinkFailure(own, failure.Error));
                model.Own(_linkFailureSubscription);
            }

            FollowMarkers(model);
            FollowFieldState(model);
        }
        else
        {
            FollowMarkers(null);
            FollowFieldState(null);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        // The window stays open while other things are pressed, but not without its field.
        _loopFlyout?.Hide();
    }

    // A field whose value does not move and says nothing else has no button, unless it can start a movement here.
    private void FollowFieldState(PropertyEditorViewModel? model)
    {
        _fieldSubscription?.Dispose();
        _fieldSubscription = null;
        if (!IsField || model is null) return;

        bool animates = model.PropertyAdapter is IAnimatablePropertyAdapter;
        var subscriptions = new CompositeDisposable();
        _fieldSubscription = subscriptions;
        model.Own(subscriptions);
        subscriptions.Add(model.HasAnimation
            .CombineLatest(model.HasExpression, model.IsLinked, _markerTip,
                (hasAnimation, hasExpression, linked, markers) => hasAnimation || hasExpression || linked || markers is not null)
            .Subscribe(says => IsVisible = says || (ShowsAtRest && animates)));
        // The curve behind the name shows a loop, so the diamond does not call it an expression.
        if (model.PropertyAdapter is IExpressionPropertyAdapter expression)
        {
            subscriptions.Add(expression.ObserveExpression
                .Subscribe(_ => expressionBadge.Opacity = KeyFrameLoop.Find(expression.Expression) is null ? 1 : 0));
        }
    }

    private FAMenuFlyout MenuFlyout => (FAMenuFlyout)menuButton.ContextFlyout!;

    // What the windows that the menu opens are placed at. The button of a field is hidden while it has nothing to say, and
    // no window opens at it then.
    private Control WindowAnchor => _field ?? menuButton;

    internal void EnsureMenuInitialized()
    {
        if (_menuInitialized) return;
        _menuInitialized = true;

        resetItem = new FAMenuFlyoutItem
        {
            Name = nameof(resetItem),
            Text = Strings.Reset,
            [!FAMenuFlyoutItem.CommandProperty] = new ReflectionBinding("Reset"),
            [!InputElement.IsEnabledProperty] = new MultiBinding
            {
                Converter = BoolConverters.And,
                Bindings =
                {
                    new ReflectionBinding("CanEdit.Value"),
                    new ReflectionBinding("CanReset")
                }
            }
        };

        revertToSceneValueItem = new FAMenuFlyoutItem
        {
            Name = nameof(revertToSceneValueItem),
            IsVisible = false,
            Text = Strings.RevertToSceneValue,
            IconSource = new FluentIconSource { Icon = Icon.ArrowReset }
        };
        revertToSceneValueItem.Click += (_, _) => (EditableRow is { } row ? PlacedSceneInputCommandsOf(row) : null)?.Revert();

        matchOtherElementsItem = new FAMenuFlyoutItem
        {
            Name = nameof(matchOtherElementsItem),
            Text = Strings.MultipleElements_ApplyValueToAll,
            [!FAMenuFlyoutItem.CommandProperty] = new ReflectionBinding("MatchOtherElements"),
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEdit.Value"),
            [!Visual.IsVisibleProperty] = new MultiBinding
            {
                Converter = BoolConverters.And,
                Bindings =
                {
                    new ReflectionBinding("ValueDifference.Value") { Converter = ObjectConverters.IsNotNull },
                    new ReflectionBinding("CanMatchOtherElements")
                }
            }
        };

        separateComponentsItem = new FAMenuFlyoutItem
        {
            Name = nameof(separateComponentsItem),
            IsVisible = false,
            Text = Strings.SeparateComponents,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        separateComponentsItem.Click += SeparateComponents_Click;

        unseparateComponentsItem = new FAMenuFlyoutItem
        {
            Name = nameof(unseparateComponentsItem),
            IsVisible = false,
            Text = Strings.UnseparateComponents,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanUnseparateComponents.Value"),
            [!ToolTip.TipProperty] = new ReflectionBinding("UnseparateComponentsDescription")
        };
        ToolTip.SetShowOnDisabled(unseparateComponentsItem, true);
        unseparateComponentsItem.Click += UnseparateComponents_Click;

        editAnimationItem = new FAMenuFlyoutItem
        {
            Name = nameof(editAnimationItem),
            Text = Strings.EditAnimation,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        editAnimationItem.Click += EditAnimation_Click;

        editInlineAnimationItem = new FAMenuFlyoutItem
        {
            Name = nameof(editInlineAnimationItem),
            Text = Strings.EditAnimationInInlineView,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        editInlineAnimationItem.Click += EditInlineAnimation_Click;

        removeAnimationItem = new FAMenuFlyoutItem
        {
            Name = nameof(removeAnimationItem),
            Text = CommandNames.DeleteAnimation,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanRemoveAnimation.Value")
        };
        removeAnimationItem.Click += RemoveAnimation_Click;

        loopSeparator = new FAMenuFlyoutSeparator { Name = nameof(loopSeparator), IsVisible = false };
        loopItem = new FAMenuFlyoutItem
        {
            Name = nameof(loopItem),
            IsVisible = false,
            Text = Strings.Loop_Menu
        };
        ToolTip.SetShowOnDisabled(loopItem, true);
        loopItem.Click += Loop_Click;

        convertLoopItem = new FAMenuFlyoutItem
        {
            Name = nameof(convertLoopItem),
            IsVisible = false,
            Text = Strings.ConvertLoopToKeyFrames,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        convertLoopItem.Click += ConvertExpression_Click;

        lutFoldersSeparator = new FAMenuFlyoutSeparator { Name = nameof(lutFoldersSeparator), IsVisible = false };
        lutFoldersMenu = new FAMenuFlyoutSubItem
        {
            Name = nameof(lutFoldersMenu),
            IsVisible = false,
            Text = Strings.LutLibraryFolders
        };

        toggleLivePreview = new FAToggleMenuFlyoutItem
        {
            Name = nameof(toggleLivePreview),
            IsVisible = false,
            Text = Strings.EnableLivePreview,
            [!FAToggleMenuFlyoutItem.IsCheckedProperty] = new ReflectionBinding("IsLivePreviewEnabled.Value") { Mode = BindingMode.TwoWay }
        };

        uniformEditorToggle = new FAToggleMenuFlyoutItem
        {
            Name = nameof(uniformEditorToggle),
            IsVisible = false,
            Text = UsesFieldMenu ? Strings.SameValueForAll : Strings.UniformValue,
            [!FAToggleMenuFlyoutItem.IsCheckedProperty] = new ReflectionBinding("IsUniformEditorEnabled.Value") { Mode = BindingMode.TwoWay }
        };

        expressionSeparator = new FAMenuFlyoutSeparator { Name = nameof(expressionSeparator), IsVisible = false };
        editExpressionItem = new FAMenuFlyoutItem
        {
            Name = nameof(editExpressionItem),
            IsVisible = false,
            Text = Strings.EditExpression,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        editExpressionItem.Click += EditExpression_Click;

        convertExpressionItem = new FAMenuFlyoutItem
        {
            Name = nameof(convertExpressionItem),
            IsVisible = false,
            Text = Strings.ConvertExpressionToKeyFrames,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        convertExpressionItem.Click += ConvertExpression_Click;

        removeExpressionItem = new FAMenuFlyoutItem
        {
            Name = nameof(removeExpressionItem),
            IsVisible = false,
            Text = Strings.RemoveExpression,
            [!InputElement.IsEnabledProperty] = new MultiBinding
            {
                Converter = BoolConverters.And,
                Bindings =
                {
                    new ReflectionBinding("CanEditProperty.Value"),
                    new ReflectionBinding("HasExpression.Value")
                }
            }
        };
        removeExpressionItem.Click += RemoveExpression_Click;

        linkToAnotherPropertyItem = new FAMenuFlyoutItem
        {
            Name = nameof(linkToAnotherPropertyItem),
            IsVisible = false,
            Text = Strings.LinkToAnotherProperty,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        linkToAnotherPropertyItem.Click += LinkToAnotherProperty_Click;

        linkToSceneInputMenu = new FAMenuFlyoutSubItem
        {
            Name = nameof(linkToSceneInputMenu),
            IsVisible = false,
            Text = Strings.LinkToSceneInput,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };

        unlinkSceneInputItem = new FAMenuFlyoutItem
        {
            Name = nameof(unlinkSceneInputItem),
            IsVisible = false,
            Text = Strings.Unlink,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        unlinkSceneInputItem.Click += UnlinkSceneInput_Click;

        sceneInputSeparator = new FAMenuFlyoutSeparator { Name = nameof(sceneInputSeparator), IsVisible = false };
        showConnectedPropertiesItem = new FAMenuFlyoutItem
        {
            Name = nameof(showConnectedPropertiesItem),
            IsVisible = false,
            Text = Strings.ShowConnectedProperties
        };
        showConnectedPropertiesItem.Click += ShowConnectedProperties_Click;

        renameSceneInputItem = new FAMenuFlyoutItem
        {
            Name = nameof(renameSceneInputItem),
            IsVisible = false,
            Text = Strings.Rename
        };
        renameSceneInputItem.Click += RenameSceneInput_Click;

        deleteSceneInputItem = new FAMenuFlyoutItem
        {
            Name = nameof(deleteSceneInputItem),
            IsVisible = false,
            Text = Strings.Delete,
            IconSource = new FluentIconSource { Icon = Icon.Delete }
        };
        deleteSceneInputItem.Click += DeleteSceneInput_Click;

        namedValueSeparator = new FAMenuFlyoutSeparator { Name = nameof(namedValueSeparator), IsVisible = false };
        renameNamedValueItem = new FAMenuFlyoutItem
        {
            Name = nameof(renameNamedValueItem),
            IsVisible = false,
            Text = Strings.Rename
        };
        renameNamedValueItem.Click += RenameNamedValue_Click;

        moveNamedValueUpItem = new FAMenuFlyoutItem
        {
            Name = nameof(moveNamedValueUpItem),
            IsVisible = false,
            Text = Strings.ColorPalette_MoveUp
        };
        moveNamedValueUpItem.Click += (_, _) => NamedValueCommands?.Move(-1);

        moveNamedValueDownItem = new FAMenuFlyoutItem
        {
            Name = nameof(moveNamedValueDownItem),
            IsVisible = false,
            Text = Strings.ColorPalette_MoveDown
        };
        moveNamedValueDownItem.Click += (_, _) => NamedValueCommands?.Move(1);

        deleteNamedValueItem = new FAMenuFlyoutItem
        {
            Name = nameof(deleteNamedValueItem),
            IsVisible = false,
            Text = Strings.Delete,
            IconSource = new FluentIconSource { Icon = Icon.Delete }
        };
        deleteNamedValueItem.Click += DeleteNamedValue_Click;

        markerSeparator = new FAMenuFlyoutSeparator { Name = nameof(markerSeparator), IsVisible = false };
        addMarkerItem = new FAMenuFlyoutItem
        {
            Name = nameof(addMarkerItem),
            IsVisible = false,
            Text = Strings.AddMarker,
            IconSource = new FluentIconSource { Icon = Icon.Flag }
        };
        addMarkerItem.Click += AddMarker_Click;

        copyPropertyPathSeparator = new FAMenuFlyoutSeparator { Name = nameof(copyPropertyPathSeparator), IsVisible = false };
        copyPropertyPathItem = new FAMenuFlyoutItem
        {
            Name = nameof(copyPropertyPathItem),
            IsVisible = false,
            Text = Strings.CopyPropertyPath
        };
        copyPropertyPathItem.Click += CopyPropertyPath_Click;

        copyGetPropertyCodeItem = new FAMenuFlyoutItem
        {
            Name = nameof(copyGetPropertyCodeItem),
            IsVisible = false,
            Text = Strings.CopyGetPropertyCode
        };
        copyGetPropertyCodeItem.Click += CopyGetPropertyCode_Click;

        copyPropertyPathSubItem = new FAMenuFlyoutSubItem
        {
            Name = nameof(copyPropertyPathSubItem),
            IsVisible = false,
            Text = Strings.CopyPropertyPath
        };

        copyGetPropertyCodeSubItem = new FAMenuFlyoutSubItem
        {
            Name = nameof(copyGetPropertyCodeSubItem),
            IsVisible = false,
            Text = Strings.CopyGetPropertyCode
        };

        MenuFlyout.Items.Add(resetItem);
        MenuFlyout.Items.Add(revertToSceneValueItem);
        MenuFlyout.Items.Add(matchOtherElementsItem);
        MenuFlyout.Items.Add(separateComponentsItem);
        MenuFlyout.Items.Add(unseparateComponentsItem);
        MenuFlyout.Items.Add(editAnimationItem);
        MenuFlyout.Items.Add(editInlineAnimationItem);
        MenuFlyout.Items.Add(removeAnimationItem);
        MenuFlyout.Items.Add(loopSeparator);
        MenuFlyout.Items.Add(loopItem);
        MenuFlyout.Items.Add(convertLoopItem);
        MenuFlyout.Items.Add(lutFoldersSeparator);
        MenuFlyout.Items.Add(lutFoldersMenu);
        MenuFlyout.Items.Add(toggleLivePreview);
        MenuFlyout.Items.Add(uniformEditorToggle);
        MenuFlyout.Items.Add(expressionSeparator);
        MenuFlyout.Items.Add(editExpressionItem);
        MenuFlyout.Items.Add(convertExpressionItem);
        MenuFlyout.Items.Add(removeExpressionItem);
        MenuFlyout.Items.Add(linkToAnotherPropertyItem);
        MenuFlyout.Items.Add(linkToSceneInputMenu);
        MenuFlyout.Items.Add(unlinkSceneInputItem);
        MenuFlyout.Items.Add(sceneInputSeparator);
        MenuFlyout.Items.Add(showConnectedPropertiesItem);
        MenuFlyout.Items.Add(renameSceneInputItem);
        MenuFlyout.Items.Add(deleteSceneInputItem);
        MenuFlyout.Items.Add(namedValueSeparator);
        MenuFlyout.Items.Add(renameNamedValueItem);
        MenuFlyout.Items.Add(moveNamedValueUpItem);
        MenuFlyout.Items.Add(moveNamedValueDownItem);
        MenuFlyout.Items.Add(deleteNamedValueItem);
        MenuFlyout.Items.Add(markerSeparator);
        MenuFlyout.Items.Add(addMarkerItem);
        MenuFlyout.Items.Add(copyPropertyPathSeparator);
        MenuFlyout.Items.Add(copyPropertyPathItem);
        MenuFlyout.Items.Add(copyGetPropertyCodeItem);
        MenuFlyout.Items.Add(copyPropertyPathSubItem);
        MenuFlyout.Items.Add(copyGetPropertyCodeSubItem);
        if (UsesFieldMenu) ArrangeFieldMenu();

        SyncMenuForDataContext();
    }

    // The menu of a field starts with what sets its value in motion, as the field has no button of its own for a menu, and
    // ends with the reset and the way to every other property.
    private void ArrangeFieldMenu()
    {
        startMovementItem = new FAMenuFlyoutItem
        {
            Name = nameof(startMovementItem),
            Text = Strings.PropertyPanel_StartMovement,
            IconSource = new FluentIconSource { Icon = Icon.Diamond },
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEdit.Value")
        };
        startMovementItem.Click += (_, _) =>
        {
            if (DataContext is PropertyEditorViewModel { IsDisposed: false } model && model.GetService<IEditorClock>() is { } clock)
                model.StartAnimation(clock.CurrentTime.Value);
        };
        previousKeyFrameItem = CreateVisitItem(nameof(previousKeyFrameItem), Strings.PreviousKeyFrame, Icon.ChevronLeft, forward: false);
        nextKeyFrameItem = CreateVisitItem(nameof(nextKeyFrameItem), Strings.NextKeyFrame, Icon.ChevronRight, forward: true);
        hostCommandItem = new FAMenuFlyoutItem { Name = nameof(hostCommandItem) };
        hostCommandItem.Click += (_, _) => (DataContext as PropertyEditorViewModel)?.HostCommand?.Run();
        resetItem!.IconSource = new FluentIconSource { Icon = Icon.ArrowReset };
        fieldResetSeparator = new FAMenuFlyoutSeparator();
        allPropertiesSeparator = new FAMenuFlyoutSeparator();
        allPropertiesItem = new FAMenuFlyoutItem
        {
            Name = nameof(allPropertiesItem),
            Text = Strings.PropertyPanel_ShowAllProperties
        };
        allPropertiesItem.Click += (_, _) =>
        {
            if ((DataContext as PropertyEditorViewModel)?.GetService<ElementPropertyTabViewModel>() is { } tab)
                tab.ShowsAllProperties.Value = true;
        };

        MenuFlyout.Items.Remove(resetItem);
        MenuFlyout.Items.Remove(revertToSceneValueItem!);
        MenuFlyout.Items.Remove(matchOtherElementsItem!);
        MenuFlyout.Items.Insert(0, startMovementItem);
        MenuFlyout.Items.Insert(1, hostCommandItem);
        MenuFlyout.Items.Insert(2, previousKeyFrameItem);
        MenuFlyout.Items.Insert(3, nextKeyFrameItem);
        MenuFlyout.Items.Add(fieldResetSeparator);
        MenuFlyout.Items.Add(resetItem);
        MenuFlyout.Items.Add(revertToSceneValueItem!);
        MenuFlyout.Items.Add(matchOtherElementsItem!);
        MenuFlyout.Items.Add(allPropertiesSeparator);
        MenuFlyout.Items.Add(allPropertiesItem);
    }

    // Moving the playhead changes nothing, so a locked element offers it too.
    private FAMenuFlyoutItem CreateVisitItem(string name, string text, Icon icon, bool forward)
    {
        var item = new FAMenuFlyoutItem { Name = name, Text = text, IsVisible = false, IconSource = new FluentIconSource { Icon = icon } };
        item.Click += (_, _) =>
        {
            if (DataContext is not PropertyEditorViewModel { IsDisposed: false } model) return;

            if (model.GetService<FieldKeyFrameNavigation>() is { } navigation) navigation.Visit(model, forward);
            else model.VisitKeyFrame(forward);
        };
        return item;
    }

    private static void RefreshVisitItem(FAMenuFlyoutItem item, PropertyEditorViewModel? model, bool forward)
    {
        item.IsVisible = model?.CanVisitKeyFrame(forward) == true;
        if (item.IsVisible) item.InputGesture = model!.GetService<FieldKeyFrameNavigation>()?.GetGesture(forward);
    }

    // What the field menu offers now.
    private void RefreshFieldMenu()
    {
        if (startMovementItem is null) return;

        var model = DataContext as PropertyEditorViewModel;
        bool moves = model?.HasAnimation.Value == true;
        startMovementItem.IsVisible = editAnimationItem!.IsVisible && !moves;
        editAnimationItem.IsVisible &= moves;
        editInlineAnimationItem!.IsVisible &= moves;
        removeAnimationItem!.IsVisible &= moves;
        RefreshVisitItem(previousKeyFrameItem!, model, forward: false);
        RefreshVisitItem(nextKeyFrameItem!, model, forward: true);
        PropertyEditorHostCommand? command = model?.HostCommand is { } offered && offered.IsAvailable() ? offered : null;
        hostCommandItem!.IsVisible = command is not null;
        hostCommandItem.Text = command?.Text ?? "";
        hostCommandItem.IsEnabled = model?.CanEditProperty.Value == true;
        fieldResetSeparator!.IsVisible = resetItem!.IsVisible || revertToSceneValueItem!.IsVisible || matchOtherElementsItem!.IsVisible;
        bool hasList = model?.GetService<ElementPropertyTabViewModel>() is not null;
        allPropertiesSeparator!.IsVisible = hasList;
        allPropertiesItem!.IsVisible = hasList;

        // A property without keyframes has nothing above the first line.
        if (MenuFlyout.Items.OfType<Control>().FirstOrDefault(item => item.IsVisible) is FAMenuFlyoutSeparator first)
            first.IsVisible = false;
    }

    // What a placement shows for an input goes back to the scene's value, not to the default of the property. It does so as a
    // whole, so while its parts have rows of their own the menu of the name above them offers it, and those of the parts neither.
    private void RefreshResetItems()
    {
        PropertyEditorViewModel? own = DataContext is PropertyEditorViewModel model ? RowEditor(model) : null;
        IPlacedSceneInputCommands? placed = PlacedSceneInputCommandsOf(own);
        bool isPart = own?.PartOf is { } whole && PlacedSceneInputCommandsOf(RowEditor(whole)) is not null;
        resetItem!.IsVisible = placed is null && !isPart;
        revertToSceneValueItem!.IsVisible = placed is { IsChanged.Value: true };
        revertToSceneValueItem.IsEnabled = own?.CanEditProperty.Value == true;
    }

    internal FAMenuFlyoutItem? FindMenuItem(string name)
    {
        EnsureMenuInitialized();
        return MenuFlyout.Items.OfType<FAMenuFlyoutItem>().FirstOrDefault(i => i.Name == name);
    }

    private void EnsureVideoMenusInitialized()
    {
        if (transferInterpretationMenu is not null) return;

        FARadioMenuFlyoutItem TransferItem(VideoTransferInterpretation tag, string text)
        {
            var item = new FARadioMenuFlyoutItem
            {
                GroupName = "TransferInterpretation",
                Tag = tag,
                Text = text
            };
            item.Click += TransferInterpretation_Click;
            return item;
        }

        transferInterpretationMenu = new FAMenuFlyoutSubItem
        {
            Name = nameof(transferInterpretationMenu),
            IsVisible = false,
            Text = GraphicsStrings.SourceVideo_TransferInterpretation,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        transferInterpretationMenu.Items.Add(TransferItem(VideoTransferInterpretation.Auto, GraphicsStrings.VideoTransfer_Auto));
        transferInterpretationMenu.Items.Add(TransferItem(VideoTransferInterpretation.QuickTime, GraphicsStrings.VideoTransfer_QuickTime));
        transferInterpretationMenu.Items.Add(TransferItem(VideoTransferInterpretation.Bt1886, GraphicsStrings.VideoTransfer_Bt1886));
        transferInterpretationMenu.Items.Add(TransferItem(VideoTransferInterpretation.Srgb, GraphicsStrings.VideoTransfer_Srgb));
        transferInterpretationMenu.Items.Add(TransferItem(VideoTransferInterpretation.Bt709Scene, GraphicsStrings.VideoTransfer_Bt709Scene));

        FARadioMenuFlyoutItem DeinterlaceItem(string groupName, object tag, string text)
        {
            var item = new FARadioMenuFlyoutItem
            {
                GroupName = groupName,
                Tag = tag,
                Text = text
            };
            item.Click += DeinterlaceOption_Click;
            return item;
        }

        deinterlaceStatusItem = new FAMenuFlyoutItem
        {
            Name = nameof(deinterlaceStatusItem),
            IsEnabled = false,
            IsVisible = false
        };

        deinterlaceFieldOrderMenu = new FAMenuFlyoutSubItem
        {
            Name = nameof(deinterlaceFieldOrderMenu),
            Text = GraphicsStrings.SourceVideo_DeinterlaceFieldOrder
        };
        deinterlaceFieldOrderMenu.Items.Add(DeinterlaceItem("DeinterlaceFieldOrder", DeinterlaceFieldOrder.Auto, GraphicsStrings.VideoDeinterlace_Auto));
        deinterlaceFieldOrderMenu.Items.Add(DeinterlaceItem("DeinterlaceFieldOrder", DeinterlaceFieldOrder.TopFieldFirst, GraphicsStrings.VideoDeinterlace_TopFieldFirst));
        deinterlaceFieldOrderMenu.Items.Add(DeinterlaceItem("DeinterlaceFieldOrder", DeinterlaceFieldOrder.BottomFieldFirst, GraphicsStrings.VideoDeinterlace_BottomFieldFirst));

        deinterlaceMethodMenu = new FAMenuFlyoutSubItem
        {
            Name = nameof(deinterlaceMethodMenu),
            Text = GraphicsStrings.SourceVideo_DeinterlaceMethod
        };
        deinterlaceMethodMenu.Items.Add(DeinterlaceItem("DeinterlaceMethod", DeinterlaceMethod.Bwdif, GraphicsStrings.VideoDeinterlace_Bwdif));
        deinterlaceMethodMenu.Items.Add(DeinterlaceItem("DeinterlaceMethod", DeinterlaceMethod.Yadif, GraphicsStrings.VideoDeinterlace_Yadif));

        deinterlaceFrameRateMenu = new FAMenuFlyoutSubItem
        {
            Name = nameof(deinterlaceFrameRateMenu),
            Text = GraphicsStrings.SourceVideo_DeinterlaceFrameRate
        };
        deinterlaceFrameRateMenu.Items.Add(DeinterlaceItem("DeinterlaceFrameRateMode", DeinterlaceFrameRateMode.Frame, GraphicsStrings.VideoDeinterlace_Frame));
        deinterlaceFrameRateMenu.Items.Add(DeinterlaceItem("DeinterlaceFrameRateMode", DeinterlaceFrameRateMode.Field, GraphicsStrings.VideoDeinterlace_Field));

        deinterlaceMenu = new FAMenuFlyoutSubItem
        {
            Name = nameof(deinterlaceMenu),
            IsVisible = false,
            Text = GraphicsStrings.SourceVideo_Deinterlace,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        deinterlaceMenu.Items.Add(deinterlaceStatusItem);
        deinterlaceMenu.Items.Add(DeinterlaceItem("DeinterlaceMode", DeinterlaceMode.Off, GraphicsStrings.VideoDeinterlace_Off));
        deinterlaceMenu.Items.Add(DeinterlaceItem("DeinterlaceMode", DeinterlaceMode.Auto, GraphicsStrings.VideoDeinterlace_Auto));
        deinterlaceMenu.Items.Add(DeinterlaceItem("DeinterlaceMode", DeinterlaceMode.On, GraphicsStrings.VideoDeinterlace_On));
        deinterlaceMenu.Items.Add(new FAMenuFlyoutSeparator());
        deinterlaceMenu.Items.Add(deinterlaceFieldOrderMenu);
        deinterlaceMenu.Items.Add(deinterlaceMethodMenu);
        deinterlaceMenu.Items.Add(deinterlaceFrameRateMenu);

        int insertIndex = MenuFlyout.Items.IndexOf(expressionSeparator!);
        MenuFlyout.Items.Insert(insertIndex, transferInterpretationMenu);
        MenuFlyout.Items.Insert(insertIndex + 1, deinterlaceMenu);
    }

    private void SyncMenuForDataContext()
    {
        toggleLivePreview!.IsVisible = DataContext is IConfigureLivePreview;
        bool hasTransfer = DataContext is VideoSourceEditorViewModel { HasTransferInterpretation: true };
        bool hasDeinterlace = DataContext is VideoSourceEditorViewModel { HasDeinterlace: true };
        if (hasTransfer || hasDeinterlace)
        {
            EnsureVideoMenusInitialized();
        }
        if (transferInterpretationMenu is not null)
            transferInterpretationMenu.IsVisible = hasTransfer;
        if (deinterlaceMenu is not null)
            deinterlaceMenu.IsVisible = hasDeinterlace;

        bool isLutEditor = DataContext is CubeSourceEditorViewModel;
        lutFoldersMenu!.IsVisible = isLutEditor;
        lutFoldersSeparator!.IsVisible = isLutEditor;
        PropertyEditorViewModel? own = DataContext is PropertyEditorViewModel dataModel
            ? RowEditor(dataModel)
            : null;
        FillCopySubItem(copyPropertyPathSubItem!, own, CopyPropertyPath_Click);
        FillCopySubItem(copyGetPropertyCodeSubItem!, own, CopyGetPropertyCode_Click);

        _componentSubscription?.Dispose();
        _componentSubscription = null;
        if (DataContext is PropertyEditorViewModel model)
        {
            _componentSubscription = model.SeparatedProperties.CombineLatest(model.HasExpression)
                .Subscribe(state => UpdateActionVisibility(model, state.First != null));
            model.Own(_componentSubscription);
        }
        else
        {
            UpdateActionVisibility(null, false);
        }
    }

    private void Menu_Opening(object? sender, EventArgs e)
    {
        EnsureMenuInitialized();
        RefreshResetItems();
        if (UsesFieldMenu)
        {
            UpdateActionVisibility(DataContext as PropertyEditorViewModel, (DataContext as PropertyEditorViewModel)?.IsSeparated == true);
            RefreshFieldMenu();
        }

        RefreshLoopItem();
        RefreshConvertItems();
        if (sender is FAMenuFlyout menu)
            RefreshMarkerItems(menu);
        RefreshLutFoldersMenu();
        RefreshSceneInputMenu();
        RefreshNamedValueMenu();
        _deinterlaceProbeVersion++;
        if (deinterlaceStatusItem is not null)
            deinterlaceStatusItem.IsVisible = false;
        if (DataContext is not VideoSourceEditorViewModel model)
            return;

        EnsureVideoMenusInitialized();
        bool hasTransfer = model.HasTransferInterpretation;
        bool hasDeinterlace = model.HasDeinterlace;
        transferInterpretationMenu!.IsVisible = hasTransfer;
        deinterlaceMenu!.IsVisible = hasDeinterlace;
        if (hasTransfer)
            SetCheckedItem(transferInterpretationMenu, model.SelectedTransferInterpretation);
        if (!hasDeinterlace)
            return;

        SetCheckedItem(deinterlaceMenu, model.SelectedDeinterlaceMode);
        SetCheckedItem(deinterlaceFieldOrderMenu!, model.SelectedDeinterlaceFieldOrder);
        SetCheckedItem(deinterlaceMethodMenu!, model.SelectedDeinterlaceMethod);
        SetCheckedItem(deinterlaceFrameRateMenu!, model.SelectedDeinterlaceFrameRate);
        bool canSetOptions = model.SelectedDeinterlaceMode != DeinterlaceMode.Off;
        deinterlaceFieldOrderMenu!.IsEnabled = canSetOptions;
        deinterlaceMethodMenu!.IsEnabled = canSetOptions;
        deinterlaceFrameRateMenu!.IsEnabled = canSetOptions;
    }

    private async void Menu_Opened(object? sender, EventArgs e)
    {
        // A quick decoder probe can complete inline. Start it after IsOpen is set, not during Opening.
        if (sender is not FAMenuFlyout { IsOpen: true } flyout
            || DataContext is not VideoSourceEditorViewModel { HasDeinterlace: true } model)
            return;

        int probeVersion = _deinterlaceProbeVersion;
        var decoders = ExtensionGuard.FindService<DecoderRegistry>(model) ?? ControlDecoders.GetDecoders(this);
        if (decoders == null) return;

        var config = ExtensionGuard.FindService<GlobalConfiguration>(model);
        bool preferProxy = config?.EditorConfig.PreviewSourceMode.Value == PreviewSourceMode.PreferProxy;
        var preset = ProxyPresetDefinitions.FromConfigValue(config?.ProxyStoreConfig.DefaultPreset.Value ?? (int)ProxyPreset.Quarter);

        var info = await model.ProbeDeinterlaceStatusAsync(decoders, preferProxy, preset);
        if (probeVersion != _deinterlaceProbeVersion || !flyout.IsOpen || info == null)
            return;

        string? status = FormatDeinterlaceStatus(info, model.SelectedDeinterlaceMode == DeinterlaceMode.Auto);
        deinterlaceStatusItem!.Text = status;
        deinterlaceStatusItem.IsVisible = status != null;
    }

    private static void SetCheckedItem<T>(FAMenuFlyoutSubItem menu, T? selected) where T : struct, Enum
    {
        foreach (var item in menu.Items.OfType<FARadioMenuFlyoutItem>())
            item.IsChecked = item.Tag is T value && selected is { } choice && EqualityComparer<T>.Default.Equals(choice, value);
    }

    private static string? FormatDeinterlaceStatus(VideoStreamInfo info, bool auto)
    {
        string? order = info.DetectedFieldOrder switch
        {
            VideoFieldOrder.Progressive => GraphicsStrings.VideoDeinterlace_Progressive,
            VideoFieldOrder.TopFieldFirst => GraphicsStrings.VideoDeinterlace_TopFieldFirst,
            VideoFieldOrder.BottomFieldFirst => GraphicsStrings.VideoDeinterlace_BottomFieldFirst,
            VideoFieldOrder.Mixed => GraphicsStrings.VideoDeinterlace_Mixed,
            _ => null,
        };
        return info.DeinterlaceStatus switch
        {
            DeinterlaceApplicationStatus.Applied when auto => GraphicsStrings.VideoDeinterlace_Automatic,
            DeinterlaceApplicationStatus.Applied when order != null => $"{order} · {GraphicsStrings.VideoDeinterlace_Applied}",
            DeinterlaceApplicationStatus.Applied => GraphicsStrings.VideoDeinterlace_Applied,
            DeinterlaceApplicationStatus.NotNeededProgressive => GraphicsStrings.VideoDeinterlace_ProgressiveNoProcessing,
            DeinterlaceApplicationStatus.UnsupportedByBackend => GraphicsStrings.VideoDeinterlace_Unsupported,
            _ => order,
        };
    }

    private void RefreshLutFoldersMenu()
    {
        if (lutFoldersMenu is null) return;
        lutFoldersMenu.Items.Clear();
        if (DataContext is not CubeSourceEditorViewModel { IsDisposed: false } viewModel)
            return;

        LutLibraryStore store = viewModel.GetLibraryStore();
        foreach (string folder in store.ExtraFolders)
        {
            var removeItem = new FAMenuFlyoutItem
            {
                Text = Strings.LutLibraryRemoveFolder,
                IconSource = new FluentIconSource { Icon = Icon.Delete }
            };
            removeItem.Click += (_, _) =>
            {
                store.RemoveFolder(folder);
                RefreshLutFoldersMenu();
            };

            var folderItem = new FAMenuFlyoutSubItem
            {
                Text = folder,
                IconSource = new FluentIconSource { Icon = Icon.Folder }
            };
            folderItem.Items.Add(removeItem);
            lutFoldersMenu.Items.Add(folderItem);
        }

        var addItem = new FAMenuFlyoutItem
        {
            Text = Strings.LutLibraryAddFolder,
            IconSource = new FluentIconSource { Icon = Icon.FolderAdd }
        };
        addItem.Click += async (_, _) => await AddLutFolderAsync(store);
        lutFoldersMenu.Items.Add(addItem);
    }

    private void RefreshSceneInputMenu()
    {
        if (linkToSceneInputMenu is null) return;
        linkToSceneInputMenu.Items.Clear();
        if (DataContext is not PropertyEditorViewModel model) return;
        PropertyEditorViewModel own = RowEditor(model);
        if (own.FindFreePort() is { } port)
        {
            FillWithPortChoices(linkToSceneInputMenu, own, port);
            return;
        }

        if (!own.CanLinkToSceneInput() || own.GetService<Scene>() is not { } scene) return;

        IReadOnlyList<IProperty> properties = own.EngineProperties;

        SceneInput? followed = SceneInputOperations.FindFollowed(properties);
        int count = 0;
        foreach (SceneInput input in SceneInputOperations.FindCompatible(scene, properties))
        {
            var item = new FARadioMenuFlyoutItem
            {
                GroupName = _sceneInputGroupName,
                IsChecked = ReferenceEquals(input, followed),
                Tag = input,
                Text = input.Name.Value
            };
            item.Click += LinkToSceneInput_Click;
            linkToSceneInputMenu.Items.Add(item);
            count++;
        }

        AddNewSceneInputItem(
            linkToSceneInputMenu, count > 0, own.CanEditProperty.Value && SceneInputOperations.CanCreate(properties), NewSceneInput_Click);
    }

    // For a field of a node, which a wire connects to one property of an input.
    private void FillWithPortChoices(FAMenuFlyoutSubItem menu, PropertyEditorViewModel own, IInputPort port)
    {
        if (port.FindHierarchicalParent<Scene>() is not { } scene) return;

        IReadOnlyList<(SceneInput Input, IProperty Property)> choices = SceneInputOperations.FindConnectable(scene, port);
        foreach ((SceneInput input, IProperty property) in choices)
        {
            var item = new FAMenuFlyoutItem { Text = SceneInputPorts.GetLabel(input, property), IsEnabled = own.CanEditProperty.Value };
            item.Click += (_, _) => own.ConnectToSceneInput(property);
            menu.Items.Add(item);
        }

        AddNewSceneInputItem(
            menu, choices.Count > 0, own.CanEditProperty.Value && SceneInputOperations.CanCreateFrom(port), (_, _) => own.ConnectToNewSceneInput());
    }

    private static void AddNewSceneInputItem(FAMenuFlyoutSubItem menu, bool hasChoices, bool isEnabled, EventHandler<RoutedEventArgs> click)
    {
        if (hasChoices) menu.Items.Add(new FAMenuFlyoutSeparator());

        var item = new FAMenuFlyoutItem
        {
            Name = "newSceneInputItem",
            Text = Strings.NewSceneInput,
            IconSource = new FluentIconSource { Icon = Icon.Add },
            IsEnabled = isEnabled
        };
        item.Click += click;
        menu.Items.Add(item);
    }

    private async Task AddLutFolderAsync(LutLibraryStore store)
    {
        if (await LutLibraryFolderPicker.PickAsync(this) is { } path)
        {
            store.AddFolder(path);
            RefreshLutFoldersMenu();
        }
    }

    private void DeinterlaceOption_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is FARadioMenuFlyoutItem item && DataContext is VideoSourceEditorViewModel model)
            model.SetDeinterlaceOption(item.Tag);
    }

    private void TransferInterpretation_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is FARadioMenuFlyoutItem { Tag: VideoTransferInterpretation value }
            && DataContext is VideoSourceEditorViewModel model)
        {
            model.SetTransferInterpretation(value);
        }
    }

    // A path names one property, so a row that properties share asks which one. Each has a row of its own once separated.
    private void FillCopySubItem(
        FAMenuFlyoutSubItem subItem, PropertyEditorViewModel? model, EventHandler<RoutedEventArgs> click)
    {
        subItem.Items.Clear();
        if (model is { EditedProperties: { Count: > 1 } properties })
        {
            foreach (IPropertyAdapter property in properties)
            {
                var item = new FAMenuFlyoutItem { Text = property.DisplayName, Tag = property };
                item.Click += click;
                subItem.Items.Add(item);
            }
        }
    }

    private void UpdateActionVisibility(PropertyEditorViewModel? model, bool separated)
    {
        if (!_menuInitialized) return;

        bool supportsAnimation = model?.PropertyAdapter is IAnimatablePropertyAdapter && !separated;
        editAnimationItem!.IsVisible = supportsAnimation;
        editInlineAnimationItem!.IsVisible = supportsAnimation && KeyFrameEditing.HasInlineView(model!);
        removeAnimationItem!.IsVisible = supportsAnimation;
        separateComponentsItem!.IsVisible = model?.CanSeparateComponents == true && !separated;
        // The item's state and command are those of the editor it unseparates, which can be the one this one came from.
        PropertyEditorViewModel? unseparated = separated ? model : model?.SeparatedFrom;
        unseparateComponentsItem!.IsVisible = unseparated != null;
        unseparateComponentsItem.DataContext = unseparated;
        uniformEditorToggle!.IsVisible = model is IConfigureUniformEditor && !separated;

        PropertyEditorViewModel? own = model is not null ? RowEditor(model) : null;
        IReadOnlyList<IProperty> ownProperties = own?.EngineProperties ?? [];
        bool isSceneInput = SceneInputCommandsOf(own) is not null;
        bool holdsInputValue = ownProperties.Any(property => SceneInput.Find(property) is not null);
        bool followsInput = own is not null && ownProperties.Count > 0
            && (SceneInputOperations.FindFollowed(ownProperties) is not null
                || ownProperties.All(property => property is IExpressionProperty
                {
                    Expression: IReferenceExpression { HasPropertyPath: true }
                }));
        // The components of a followed property do not separate the row's own property, which keeps its expression items.
        bool supportsExpression = own != null && (!separated || own != model) && own.SupportsTextExpression;
        editExpressionItem!.IsVisible = supportsExpression && !followsInput;
        // Separation keeps an existing aggregate expression; let users remove it without discarding the tracks.
        removeExpressionItem!.IsVisible = (supportsExpression || separated && own?.HasExpression.Value == true) && !followsInput;
        editExpressionItem.DataContext = own;
        removeExpressionItem.DataContext = own;

        loopItem!.IsVisible = supportsAnimation && !followsInput && LoopViewModel.IsOffered(model!);
        loopSeparator!.IsVisible = loopItem.IsVisible;
        RefreshConvertItems();

        IProperty? engineProperty = own?.PropertyAdapter.GetEngineProperty();
        bool isEngineProperty = engineProperty != null;
        linkToAnotherPropertyItem!.IsVisible = supportsExpression && isEngineProperty
            && own is { EditsSeveralElements: false }
            && own.GetService<IPropertyLinkSelection>() != null
            && !holdsInputValue;
        linkToAnotherPropertyItem.DataContext = own;

        bool canLinkToSceneInput = own is not null
            && (own.CanLinkToSceneInput() || own.FindFreePort()?.FindHierarchicalParent<Scene>() is not null);
        linkToSceneInputMenu!.IsVisible = canLinkToSceneInput;
        linkToSceneInputMenu.DataContext = own;
        unlinkSceneInputItem!.IsVisible = supportsExpression && followsInput && own is { EditsSeveralElements: false };
        unlinkSceneInputItem.DataContext = own;
        expressionSeparator!.IsVisible = editExpressionItem.IsVisible || removeExpressionItem.IsVisible
            || linkToAnotherPropertyItem.IsVisible || linkToSceneInputMenu.IsVisible || unlinkSceneInputItem.IsVisible;
        sceneInputSeparator!.IsVisible = isSceneInput;
        showConnectedPropertiesItem!.IsVisible = isSceneInput;
        renameSceneInputItem!.IsVisible = isSceneInput;
        deleteSceneInputItem!.IsVisible = isSceneInput;

        RefreshNamedValueMenu(own);

        // Nothing can refer to a value that is not in the project.
        bool canReferTo = engineProperty is null || !SceneInputValue.IsDraft(engineProperty);
        bool asksWhichProperty = own?.EditedProperties.Count > 1 && !separated
            && own.EngineProperties.All(property => !SceneInputValue.IsDraft(property));
        isEngineProperty &= canReferTo;
        copyPropertyPathItem!.IsVisible = isEngineProperty;
        copyGetPropertyCodeItem!.IsVisible = isEngineProperty;
        copyPropertyPathSubItem!.IsVisible = asksWhichProperty;
        copyGetPropertyCodeSubItem!.IsVisible = asksWhichProperty;
        copyPropertyPathSeparator!.IsVisible = isEngineProperty || asksWhichProperty;
    }

    private void SeparateComponents_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PropertyEditorViewModel model) return;

        model.SeparateComponents();
        if (EditComponentsInFlyout)
            Dispatcher.UIThread.Post(() => ShowComponentEditors(model));
    }

    private void UnseparateComponents_Click(object? sender, RoutedEventArgs e)
    {
        if (unseparateComponentsItem?.DataContext is PropertyEditorViewModel model) model.UnseparateComponents();
    }

    private void Button_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PropertyEditorViewModel { IsDisposed: false } viewModel)
        {
            if (!viewModel.CanEditProperty.Value)
            {
                // Keep the copy actions available on a locked clip.
                if (sender is Button readOnlyButton)
                    readOnlyButton.ContextFlyout?.ShowAt(readOnlyButton);
                return;
            }

            if (EditComponentsInFlyout && viewModel.SeparatedComponents.Value is not null)
            {
                ShowComponentEditors(viewModel);
            }
            else if (IsField && !viewModel.HasAnimation.Value && !viewModel.HasExpression.Value && !viewModel.IsLinked.Value
                && viewModel.PropertyAdapter is IAnimatablePropertyAdapter
                && viewModel.GetService<IEditorClock>() is { } clock)
            {
                viewModel.StartAnimation(clock.CurrentTime.Value);
            }
            else if (viewModel.HasAnimation.Value && viewModel.GetService<IEditorClock>() is { } editorClock)
            {
                MediaTime keyTime = editorClock.CurrentTime.Value;
                if (symbolIcon.IconVariant == FluentIcons.Common.IconVariant.Filled)
                {
                    viewModel.RemoveKeyFrame(keyTime);
                }
                else
                {
                    viewModel.InsertKeyFrame(keyTime);
                }
            }
            else if (!viewModel.HasAnimation.Value && !viewModel.IsLinked.Value
                && viewModel.HasExpression.Value && viewModel.SupportsTextExpression)
            {
                // The editor does not light-dismiss, so a second click on the button closes it and drops
                // the unconfirmed edit, as × does.
                if (_expressionFlyout is { IsOpen: true })
                {
                    _expressionFlyout.Hide();
                }
                else
                {
                    EditExpression_Click(sender, e);
                }
            }
            else if (sender is Button button)
            {
                button.ContextFlyout?.ShowAt(button);
            }
        }
    }

    private void ShowComponentEditors(PropertyEditorViewModel model)
    {
        if (model.IsDisposed || !ReferenceEquals(DataContext, model) || !this.IsAttachedToVisualTree()
            || model.SeparatedComponents.Value is null) return;

        var editors = new ComponentEditors(model, combined: null) { MinWidth = 240 };
        var flyout = new Flyout { Content = editors, Placement = PlacementMode.BottomEdgeAlignedRight };
        IDisposable closeWhenCombined = model.SeparatedComponents.Where(components => components is null)
            .Subscribe(_ => flyout.Hide());
        flyout.Closed += (_, _) =>
        {
            closeWhenCombined.Dispose();
            editors.Dispose();
        };
        flyout.ShowAt(this);
    }

    private void EditAnimation_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PropertyEditorViewModel viewModel) KeyFrameEditing.OpenGraphEditor(viewModel);
    }

    private void RemoveAnimation_Click(object? sender, RoutedEventArgs e)
    {
        // Also a repair on a recovery-protected element, so it follows CanRemoveAnimation.
        if (DataContext is PropertyEditorViewModel { IsDisposed: false, CanRemoveAnimation.Value: true } viewModel)
        {
            viewModel.RemoveAnimation();
        }
    }

    // Keyframes come and go without a change of what the menu shows, so this waits until it opens.
    private void RefreshLoopItem()
    {
        if (loopItem is not { IsVisible: true } || DataContext is not PropertyEditorViewModel model) return;

        bool canLoop = LoopViewModel.CanLoop(model);
        loopItem.IsEnabled = canLoop && model.CanEditProperty.Value;
        ToolTip.SetTip(loopItem, canLoop ? null : Strings.Loop_NeedsKeyFrames);
    }

    // A loop stands beside its own item, and every other expression beside that of the expression. One can take the place of the
    // other without a change of what else the menu shows, so this looks again when it opens.
    private void RefreshConvertItems()
    {
        PropertyEditorViewModel? own = DataContext is PropertyEditorViewModel { IsDisposed: false } model ? RowEditor(model) : null;
        bool canConvert = own is { CanConvertExpression: true };
        bool isLoop = canConvert && loopItem!.IsVisible
            && KeyFrameLoop.Find((own!.PropertyAdapter as IExpressionPropertyAdapter)?.Expression) is not null;
        convertLoopItem!.IsVisible = isLoop;
        convertExpressionItem!.IsVisible = canConvert && !isLoop && editExpressionItem!.IsVisible;
        convertExpressionItem.DataContext = own;
    }

    private async void ConvertExpression_Click(object? sender, RoutedEventArgs e)
    {
        if (EditableRow is not { } row) return;

        IServiceProvider services = row;
        INotificationService? notifications = services.GetService<INotificationService>();
        IReadOnlyList<(string? Element, string Error)> failures = await row.ConvertExpressionToKeyFramesAsync();
        // Of several elements, the others have no editor here that could tell.
        string others = string.Join(Environment.NewLine, failures.Where(item => item.Element is not null).Select(item => $"{item.Element}: {item.Error}"));
        if (others.Length > 0) notifications?.ShowError(Strings.ConvertExpressionToKeyFrames, others);
        // An expression that makes no value is what there is to correct.
        if (failures.FirstOrDefault(item => item.Element is null).Error is { } error && !row.IsDisposed && _expressionFlyout is not { IsOpen: true })
            ShowExpressionEditor(row, error);
    }

    private void Loop_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PropertyEditorViewModel model || LoopFlyout.Create(model) is not { } flyout) return;

        _loopFlyout = flyout;
        flyout.ShowAt(WindowAnchor);
    }

    private void EditInlineAnimation_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PropertyEditorViewModel viewModel) KeyFrameEditing.OpenInlineView(viewModel);
    }

    private void EditExpression_Click(object? sender, RoutedEventArgs e)
    {
        // Opening the editor again would stack a second one over it; the open one keeps its edit.
        if (_expressionFlyout is { IsOpen: true }) return;

        if (EditableRow is { } viewModel && viewModel.SupportsTextExpression)
            ShowExpressionEditor(viewModel, viewModel.ExpressionError);
    }

    private void ShowExpressionEditor(PropertyEditorViewModel viewModel, string? initialError)
    {
        string? currentExpression = viewModel.GetExpressionString();

        var flyout = new ExpressionEditorFlyout();
        flyout.Placement = PlacementMode.BottomEdgeAlignedRight;
        flyout.ExpressionText = currentExpression ?? "";
        flyout.ErrorMessage = initialError;
        if (viewModel.ExpressionExample is { } example)
        {
            flyout.ExpressionHint = string.Format(Strings.Expression_ReturnsBothValues, example);
            flyout.ExpressionPlaceholder = example;
        }
        flyout.Confirmed += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(args.ExpressionText))
            {
                if (viewModel.HasExpression.Value)
                {
                    viewModel.RemoveExpression();
                }

                return;
            }

            args.IsValid = viewModel.SetExpression(args.ExpressionText, out var error);
            args.Error = error;
        };

        _expressionFlyout = flyout;
        flyout.ShowAt(WindowAnchor);
    }

    // A link failed, so show its error the way the expression editor does, over the old expression.
    private void ShowLinkFailure(PropertyEditorViewModel viewModel, string error)
    {
        if (_expressionFlyout is { IsOpen: true }) return;

        if (!viewModel.IsDisposed && viewModel.CanEditProperty.Value && viewModel.SupportsTextExpression)
        {
            ShowExpressionEditor(viewModel, error);
        }
    }

    private void LinkToAnotherProperty_Click(object? sender, RoutedEventArgs e)
    {
        if (EditableRow is not { } viewModel
            || viewModel.GetService<IPropertyLinkSelection>() is not { } linkSelection)
        {
            return;
        }

        // Choosing the item of the property that is picking again ends the picking.
        if (linkSelection.IsSelectingLinkTarget.Value && linkSelection.IsSource(viewModel))
            linkSelection.CancelLinkSelection();
        else
            linkSelection.BeginLinkSelection(viewModel);
    }

    private void LinkToSceneInput_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not FARadioMenuFlyoutItem { Tag: SceneInput input } || EditableRow is not { } viewModel) return;
        if (ReferenceEquals(SceneInputOperations.FindFollowed(viewModel.EngineProperties), input)) return;
        viewModel.LinkToSceneInput(input);
    }

    private void NewSceneInput_Click(object? sender, RoutedEventArgs e) => EditableRow?.LinkToNewSceneInput();

    private void UnlinkSceneInput_Click(object? sender, RoutedEventArgs e) => EditableRow?.UnlinkFromSceneInput();

    // The commands of the input whose whole value the row edits. A row of a part of it, such as one of two separated
    // properties, has none, as the input's own row lies above it.
    private static ISceneInputCommands? SceneInputCommandsOf(PropertyEditorViewModel? own)
        => own is { IsDisposed: false, EngineProperties: [var first, ..] properties }
           && SceneInput.Find(first)?.GetValueProperties().SequenceEqual(properties) == true
            ? own.GetService<ISceneInputCommands>()
            : null;

    // The same for the row of an input in the panel of a placement.
    internal static IPlacedSceneInputCommands? PlacedSceneInputCommandsOf(PropertyEditorViewModel? own)
        => own is { IsDisposed: false } && own.GetService<IPlacedSceneInputCommands>() is { } commands
           && commands.Properties.SequenceEqual(own.EngineProperties)
            ? commands
            : null;

    private ISceneInputCommands? SceneInputCommands
        => DataContext is PropertyEditorViewModel model ? SceneInputCommandsOf(RowEditor(model)) : null;

    private void ShowConnectedProperties_Click(object? sender, RoutedEventArgs e)
    {
        // The menu closes on the click, and the popup opens over the row once it has.
        if (SceneInputCommands is { } commands)
            Dispatcher.UIThread.Post(() => ShowConnectedProperties(commands), DispatcherPriority.Loaded);
    }

    private void ShowConnectedProperties(ISceneInputCommands commands)
    {
        if (!this.IsAttachedToVisualTree()) return;

        SceneInputConnectionsViewModel connections = commands.CreateConnections();
        var view = new SceneInputConnectionsView { DataContext = connections };
        var flyout = new Flyout { Content = view, Placement = PlacementMode.BottomEdgeAlignedRight };
        view.Leaving += (_, _) => flyout.Hide();
        flyout.Closed += (_, _) => connections.Dispose();
        flyout.ShowAt(WindowAnchor);
    }

    private void RenameSceneInput_Click(object? sender, RoutedEventArgs e)
    {
        if (SceneInputCommands is { } commands) ShowRename(commands.Name, commands.Rename);
    }

    private void ShowRename(string name, Action<string?> rename)
    {
        var flyout = new RenameFlyout { Text = name };
        flyout.Confirmed += (_, text) => rename(text);
        flyout.ShowAt(WindowAnchor);
    }

    private void DeleteSceneInput_Click(object? sender, RoutedEventArgs e) => SceneInputCommands?.Delete();

    internal static INamedValueCommands? NamedValueCommandsOf(PropertyEditorViewModel? own)
        => own is { IsDisposed: false, EngineProperties: [var first] } && own.GetService<INamedValueCommands>() is { } commands
           && ReferenceEquals(first.GetOwnerObject(), commands.Target)
            ? commands
            : null;

    private void RefreshNamedValueMenu()
        => RefreshNamedValueMenu(DataContext is PropertyEditorViewModel model ? RowEditor(model) : null);

    private void RefreshNamedValueMenu(PropertyEditorViewModel? own)
    {
        if (!_menuInitialized) return;

        INamedValueCommands? commands = NamedValueCommandsOf(own);
        renameNamedValueItem!.IsVisible = commands?.CanRename == true;
        moveNamedValueUpItem!.IsVisible = commands?.CanMove(-1) == true;
        moveNamedValueDownItem!.IsVisible = commands?.CanMove(1) == true;
        deleteNamedValueItem!.IsVisible = commands?.CanDelete == true;
        namedValueSeparator!.IsVisible = renameNamedValueItem.IsVisible || moveNamedValueUpItem.IsVisible
            || moveNamedValueDownItem.IsVisible || deleteNamedValueItem.IsVisible;
    }

    private INamedValueCommands? NamedValueCommands
        => DataContext is PropertyEditorViewModel model ? NamedValueCommandsOf(RowEditor(model)) : null;

    private void RenameNamedValue_Click(object? sender, RoutedEventArgs e)
    {
        if (NamedValueCommands is { CanRename: true } commands) NamedValueRename.Show(commands, WindowAnchor);
    }

    private void DeleteNamedValue_Click(object? sender, RoutedEventArgs e)
    {
        if (NamedValueCommands is { CanDelete: true } commands)
            commands.Delete();
    }

    private void RemoveExpression_Click(object? sender, RoutedEventArgs e) => EditableRow?.RemoveExpression();

    private async void CopyPropertyPath_Click(object? sender, RoutedEventArgs e)
        => await CopyAsync(sender, PropertyPaths.Path);

    private async void CopyGetPropertyCode_Click(object? sender, RoutedEventArgs e)
        => await CopyAsync(sender, PropertyPaths.GetPropertyCode);

    // Also from a row that cannot be edited.
    private async Task CopyAsync(object? sender, Func<CoreObject, IProperty, string> describe)
    {
        if (DataContext is PropertyEditorViewModel model
            && RowEditor(model) is { IsDisposed: false } viewModel
            && PropertyToCopy(sender, viewModel).GetEngineProperty() is { } engineProperty
            && engineProperty.GetOwnerObject() is { } engineObject
            && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(describe(engineObject, engineProperty));
        }
    }

    private static IPropertyAdapter PropertyToCopy(object? sender, PropertyEditorViewModel viewModel)
        => (sender as Control)?.Tag as IPropertyAdapter ?? viewModel.PropertyAdapter;
}
