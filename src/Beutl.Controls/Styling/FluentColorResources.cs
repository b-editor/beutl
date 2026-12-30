using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using FluentAvalonia.Styling;

namespace Beutl.Controls.Styling;

// Gives the controls of FluentAvalonia and Dock the color tokens of the theme, by answering for their keys. The themes that name the
// colors by themselves (ColorTokens.axaml for the light one, Themes/BeutlDarkBorder.axaml) share this one table, so a theme is its
// tokens and nothing else. High contrast and the classic dark theme keep FluentAvalonia's brushes.
//
// Boxes, buttons and switches are in ControlFillResources, which every theme but high contrast takes.
internal sealed class FluentColorResources : ResourceProvider
{
    // By token, the keys that take its brush.
    private static readonly Dictionary<string, string> s_brushKeys = new()
    {
        ["SurfaceWindowBrush"] =
            """
            ControlOnImageFillColorTertiaryBrush SolidBackgroundFillColorBaseBrush ApplicationPageBackgroundThemeBrush
            AcrylicBackgroundFillColorBaseBrush AcrylicInAppFillColorBaseBrush NavigationViewDefaultPaneBackground
            DataGridDetailsPresenterBackgroundBrush DataGridRowGroupHeaderBackgroundBrush MainWindowBackground
            DockSurfaceWorkbenchBrush DockSurfaceHeaderBrush
            """,
        ["SurfacePanelBrush"] =
            """
            LayerFillColorDefaultBrush LayerFillColorAltBrush LayerOnMicaBaseAltFillColorDefaultBrush ContentDialogBackground
            ContentDialogTopOverlay NavigationViewContentBackground TabViewItemHeaderBackgroundPressed DockThemeBackgroundBrush
            DockSurfaceSidebarBrush DockSurfaceEditorBrush DockSurfacePanelBrush DockSurfaceHeaderActiveBrush
            GraphEditorBackgroundBrush
            """,
        ["SurfaceSunkenBrush"] =
            """
            ControlFillColorInputActiveBrush SolidBackgroundFillColorSecondaryBrush SliderInlineTickBarFill CalendarViewBackground
            TaskDialogButtonAreaBackground
            """,
        ["SurfacePopupBrush"] =
            """
            ControlSolidFillColorDefaultBrush ControlOnImageFillColorSecondaryBrush ControlOnImageFillColorDisabledBrush
            LayerOnMicaBaseAltFillColorTertiaryBrush SolidBackgroundFillColorTertiaryBrush SolidBackgroundFillColorQuarternaryBrush
            SystemFillColorSolidAttentionBackgroundBrush SystemFillColorSolidNeutralBackgroundBrush
            AcrylicBackgroundFillColorDefaultBrush AcrylicInAppFillColorDefaultBrush ComboBoxDropDownBackground
            DatePickerFlyoutPresenterBackground LoopingSelectorUpDownButtonBackground TimePickerFlyoutPresenterBackground
            MenuFlyoutPresenterBackground ScrollBarTrackFill ScrollBarTrackFillPointerOver ScrollBarTrackFillDisabled
            ScrollBarTrackStroke ScrollBarTrackStrokePointerOver ScrollBarTrackStrokeDisabled AutoSuggestBoxSuggestionsListBackground
            NumberBoxPopupBackground CommandBarBackgroundOpen CommandBarOverflowPresenterBackground FlyoutPresenterBackground
            ToolTipBackgroundBrush CommandBarFlyoutBackground TabViewItemHeaderBackgroundSelected TeachingTipBackgroundBrush
            TeachingTipTransientBackground BreadcrumbBarEllipsisFlyoutPresenterBackground DockThemeControlBackgroundBrush
            """,
        ["FillRestBrush"] =
            """
            ControlFillColorDefaultBrush CardBackgroundFillColorSecondaryBrush LayerOnMicaBaseAltFillColorSecondaryBrush
            CalendarDatePickerBackgroundFocused DatePickerButtonBackgroundFocused TimePickerButtonBackgroundFocused
            ColorViewTabBackgroundBrush
            """,
        ["FillHoverBrush"] =
            """
            ControlFillColorSecondaryBrush
            """,
        ["FillPressedBrush"] =
            """
            ControlFillColorTertiaryBrush ComboBoxFocusedDropDownBackgroundPointerOver DataGridColumnHeaderPressedBackgroundBrush
            DataGridScrollBarsSeparatorBackground
            """,
        ["ItemHoverBrush"] =
            """
            SubtleFillColorSecondaryBrush ComboBoxItemBackgroundPointerOver ComboBoxItemBackgroundSelected
            ComboBoxItemBackgroundSelectedPressed ComboBoxItemBackgroundSelectedDisabled ComboBoxItemBorderBrushPointerOver
            ComboBoxItemBorderBrushSelected ComboBoxItemBorderBrushSelectedPressed ComboBoxItemBorderBrushSelectedDisabled
            ComboBoxDropDownBackgroundPointerOver DateTimePickerFlyoutButtonBackgroundPointerOver
            LoopingSelectorItemBackgroundPointerOver MenuBarItemBackgroundPointerOver MenuFlyoutItemBackgroundPointerOver
            MenuFlyoutSubItemBackgroundPointerOver MenuFlyoutSubItemBackgroundSubMenuOpened ScrollBarButtonBackgroundPointerOver
            TextControlButtonBackgroundPointerOver NavigationViewItemBackgroundPointerOver
            NavigationViewItemBackgroundCheckedPointerOver NavigationViewItemBackgroundSelected
            NavigationViewItemBackgroundSelectedPressed NavigationViewItemBackgroundSelectedDisabled
            NavigationViewItemBorderBrushPointerOver NavigationViewItemBorderBrushCheckedPointerOver
            NavigationViewItemBorderBrushSelected NavigationViewItemBorderBrushSelectedPressed
            NavigationViewItemBorderBrushSelectedDisabled NavigationViewButtonBackgroundPointerOver AppBarButtonBackgroundPointerOver
            AppBarButtonBackgroundSubMenuOpened AppBarToggleButtonBackgroundPointerOver
            AppBarToggleButtonBackgroundHighLightOverlayPointerOver AppBarToggleButtonBackgroundHighLightOverlayCheckedPointerOver
            ExpanderChevronPointerOverBackground ListViewItemBackgroundPointerOver ListViewItemBackgroundSelectedDisabled
            HyperlinkButtonBackgroundPointerOver TreeViewItemBackgroundPointerOver CalendarViewHoverBorderBrush
            CalendarViewCalendarItemHoverBackground CalendarViewNavigationButtonBackgroundPointerOver
            PickerFlyoutPresenterAcceptDismissBackgroundPointerOver CommandBarFlyoutAppBarButtonBackgroundPointerOver
            DataGridColumnHeaderBackgroundBrush DataGridRowHeaderBackgroundBrush DataGridRowGroupHeaderHoveredBackgroundBrush
            DataGridRowHoveredBackgroundColor TabViewItemHeaderBackgroundPointerOver TabViewButtonBackgroundPointerOver
            TabViewScrollButtonBackgroundPointerOver TabViewItemHeaderCloseButtonBackgroundPointerOver
            TaskDialogCommandBackgroundPointerOver TeachingTipAlternateCloseButtonBackgroundPointerOver
            TeachingTipAlternateCloseButtonBorderBrushPointerOver BreadcrumbBarEllipsisDropDownItemBackgroundPointerOver
            DockTabHoverBackgroundBrush DockChromeButtonHoverBackgroundBrush
            """,
        ["ItemSelectedBrush"] =
            """
            SubtleFillColorTertiaryBrush ToggleButtonBackgroundIndeterminate ComboBoxItemBackgroundPressed
            ComboBoxItemBackgroundSelectedUnfocused ComboBoxItemBackgroundSelectedPointerOver ComboBoxItemBorderBrushPressed
            ComboBoxItemBorderBrushSelectedPointerOver ComboBoxDropDownBackgroundPointerPressed
            DateTimePickerFlyoutButtonBackgroundPressed LoopingSelectorItemBackgroundPressed MenuBarItemBackgroundPressed
            MenuBarItemBackgroundSelected MenuFlyoutItemBackgroundPressed MenuFlyoutSubItemBackgroundPressed
            TextControlButtonBackgroundPressed NavigationViewItemBackgroundPressed NavigationViewItemBackgroundCheckedPressed
            NavigationViewItemBackgroundSelectedPointerOver NavigationViewItemBorderBrushPressed
            NavigationViewItemBorderBrushCheckedPressed NavigationViewItemBorderBrushSelectedPointerOver
            NavigationViewButtonBackgroundPressed AppBarButtonBackgroundPressed AppBarToggleButtonBackgroundPressed
            AppBarToggleButtonBackgroundHighLightOverlayPressed AppBarToggleButtonBackgroundHighLightOverlayCheckedPressed
            ExpanderChevronPressedBackground SplitButtonInAppBarUnfocusedPointerOver ListViewItemBorderBackground
            ListViewItemBackgroundPressed ListViewItemBackgroundSelected HyperlinkButtonBackgroundPressed
            TreeViewItemBackgroundPressed TreeViewItemBackgroundSelected CalendarViewSelectedPressedBorderBrush
            CalendarViewPressedBorderBrush CalendarViewCalendarItemPressedBackground CalendarViewNavigationButtonBackgroundPressed
            PickerFlyoutPresenterAcceptDismissBackgroundPressed CommandBarFlyoutAppBarButtonBackgroundPressed
            DataGridColumnHeaderHoveredBackgroundBrush DataGridRowGroupHeaderPressedBackgroundBrush TabViewButtonBackgroundPressed
            TabViewScrollButtonBackgroundPressed TabViewItemHeaderCloseButtonBackgroundPressed TaskDialogCommandBackgroundPressed
            TeachingTipAlternateCloseButtonBackgroundPressed TeachingTipAlternateCloseButtonBorderBrushPressed
            BreadcrumbBarEllipsisDropDownItemBackgroundPressed DockTabActiveBackgroundBrush DockChromeButtonPressedBackgroundBrush
            """,
        ["ItemSelectedPointerOverBrush"] =
            """
            ToggleButtonBackgroundIndeterminatePointerOver ListViewItemBackgroundSelectedPointerOver
            TreeViewItemBackgroundSelectedPointerOver
            """,
        ["ItemSelectedPressedBrush"] =
            """
            ToggleButtonBackgroundIndeterminatePressed ListViewItemBackgroundSelectedPressed TreeViewItemBackgroundSelectedPressed
            """,
        ["BlockFillBrush"] =
            """
            ControlAltFillColorSecondaryBrush ControlAltFillColorTertiaryBrush
            """,
        ["LineDividerBrush"] =
            """
            CardStrokeColorDefaultBrush CardStrokeColorDefaultSolidBrush DividerStrokeColorDefaultBrush
            DatePickerFlyoutPresenterSpacerFill TimePickerFlyoutPresenterSpacerFill MenuFlyoutSeparatorBackground
            ContentDialogSeparatorBorderBrush NavigationViewItemSeparatorForeground NavigationViewContentGridBorderBrush
            TopNavigationViewItemSeparatorForeground CommandBarBorderBrushOpen AppBarSeparatorForeground
            ListViewHeaderItemDividerStroke InfoBarBorderBrush PickerFlyoutPresenterDivider DataGridGridLinesBrush
            TabViewItemSeparator TabViewBorderBrush DockThemeBorderLowBrush DockSeparatorBrush
            """,
        ["LineOutlineBrush"] =
            """
            ControlStrokeColorDefaultBrush ControlStrokeColorSecondaryBrush SurfaceStrokeColorDefaultBrush
            SurfaceStrokeColorFlyoutBrush ControlElevationBorderBrush CircleElevationBorderBrush TextControlElevationBorderBrush
            ComboBoxBackgroundBorderBrushUnfocused ComboBoxDropDownBorderBrush DatePickerSpacerFill DatePickerSpacerFillDisabled
            DatePickerFlyoutPresenterBorderBrush DateTimePickerFlyoutButtonBorderBrush
            DateTimePickerFlyoutButtonBorderBrushPointerOver DateTimePickerFlyoutButtonBorderBrushPressed TimePickerSpacerFill
            TimePickerSpacerFillDisabled TimePickerFlyoutPresenterBorderBrush MenuBarItemBorderBrushPointerOver
            MenuBarItemBorderBrushPressed MenuBarItemBorderBrushSelected MenuFlyoutPresenterBorderBrush RadioButtonCheckGlyphStroke
            RadioButtonCheckGlyphStrokePointerOver RadioButtonCheckGlyphStrokePressed RadioButtonCheckGlyphStrokeDisabled
            RadioButtonCheckGlyphStrokeCheckedDisabled AutoSuggestBoxSuggestionsListBorderBrush ToggleSwitchKnobStrokeOn
            ContentDialogBorderBrush NumberBoxPopupBorderBrush CommandBarOverflowPresenterBorderBrush FlyoutBorderThemeBrush
            ColorRampBorderBrush ColorPickerColorTypeButtonBorderBrush ColorPickerButtonOutline ToolTipBorderBrush
            CalendarViewBorderBrush ProgressBarBackground ProgressBarBorderBrush CommandBarFlyoutBorderBrush TaskDialogBorderBrush
            TeachingTipBorderBrush BreadcrumbBarEllipsisFlyoutPresenterBorderBrush DockBorderStrongBrush
            """,
        ["LineStrongBrush"] =
            """
            ControlStrongStrokeColorDefaultBrush ListViewItemCheckBoxBorderBrush ListViewItemCheckBoxPointerOverBorderBrush
            ListViewItemCheckBoxPressedBorderBrush CalendarViewBlackoutStrikethroughBrush
            """,
        ["TextPrimaryBrush"] =
            """
            TextFillColorPrimaryBrush DefaultTextForegroundThemeBrush ButtonForeground ButtonForegroundPointerOver
            RepeatButtonForeground RepeatButtonForegroundPointerOver ToggleButtonForeground ToggleButtonForegroundPointerOver
            ToggleButtonForegroundIndeterminate ToggleButtonForegroundIndeterminatePointerOver ComboBoxItemForeground
            ComboBoxItemForegroundPointerOver ComboBoxItemForegroundSelected ComboBoxItemForegroundSelectedUnfocused
            ComboBoxItemForegroundSelectedPointerOver ComboBoxForeground ComboBoxForegroundPointerOver ComboBoxForegroundFocused
            ComboBoxForegroundFocusedPressed ComboBoxHeaderForeground ComboBoxDropDownForeground CalendarDatePickerForeground
            CalendarDatePickerTextForegroundSelected CheckBoxForegroundUnchecked CheckBoxForegroundUncheckedPointerOver
            CheckBoxForegroundUncheckedPressed CheckBoxForegroundChecked CheckBoxForegroundCheckedPointerOver
            CheckBoxForegroundCheckedPressed CheckBoxForegroundIndeterminate CheckBoxForegroundIndeterminatePointerOver
            CheckBoxForegroundIndeterminatePressed DatePickerHeaderForeground DatePickerButtonForeground
            DatePickerButtonForegroundPointerOver DatePickerButtonForegroundFocused DateTimePickerFlyoutButtonForegroundPointerOver
            DateTimePickerFlyoutButtonForegroundPressed LoopingSelectorUpDownButtonForegroundPointerOver
            LoopingSelectorUpDownButtonForegroundPressed LoopingSelectorItemForeground LoopingSelectorItemForegroundPointerOver
            TimePickerHeaderForeground TimePickerButtonForeground TimePickerButtonForegroundPointerOver
            TimePickerButtonForegroundFocused MenuFlyoutItemForeground MenuFlyoutItemForegroundPointerOver
            MenuFlyoutItemForegroundPressed MenuFlyoutSubItemForeground MenuFlyoutSubItemForegroundPointerOver
            MenuFlyoutSubItemForegroundPressed MenuFlyoutSubItemForegroundSubMenuOpened RadioButtonForeground
            RadioButtonForegroundPointerOver RadioButtonForegroundPressed SliderHeaderForeground TextControlForeground
            TextControlForegroundPointerOver TextControlForegroundFocused ToggleSwitchContentForeground ToggleSwitchHeaderForeground
            ContentDialogForeground NavigationViewItemForeground NavigationViewItemForegroundPointerOver
            NavigationViewItemForegroundChecked NavigationViewItemForegroundCheckedPointerOver NavigationViewItemForegroundSelected
            NavigationViewItemForegroundSelectedPointerOver TopNavigationViewItemForeground TopNavigationViewItemForegroundPointerOver
            TopNavigationViewItemForegroundSelected NavigationViewButtonForegroundPointerOver CommandBarForeground
            AppBarButtonForeground AppBarButtonForegroundPointerOver AppBarButtonForegroundSubMenuOpened AppBarToggleButtonForeground
            AppBarToggleButtonForegroundPointerOver AppBarToggleButtonCheckGlyphForeground
            AppBarToggleButtonCheckGlyphForegroundPointerOver AppBarToggleButtonOverflowLabelForegroundPointerOver
            AppBarToggleButtonOverflowLabelForegroundCheckedPointerOver ExpanderHeaderForeground ExpanderHeaderForegroundPointerOver
            ExpanderHeaderForegroundPressed ExpanderChevronForeground ExpanderChevronPointerOverForeground
            ExpanderChevronPressedForeground ColorControlDefaultSelectorBrush SplitButtonForeground SplitButtonForegroundPointerOver
            ToolTipForegroundBrush ListBoxForeground ListBoxBorder ListViewItemForeground ListViewItemForegroundPointerOver
            ListViewItemForegroundPressed ListViewItemForegroundSelected ListViewItemForegroundSelectedPointerOver
            ListViewItemForegroundSelectedPressed ListViewItemFocusSecondaryBorderBrush InfoBarTitleForeground
            InfoBarMessageForeground TreeViewItemForeground TreeViewItemForegroundPointerOver TreeViewItemForegroundSelected
            TreeViewItemForegroundSelectedPointerOver CalendarViewBlackoutForeground CalendarViewOutOfScopeHoverForeground
            CalendarViewCalendarItemForeground CalendarViewForeground CalendarViewHeaderNavigationButtonForeground
            CalendarViewHeaderNavigationButtonForegroundPointerOver CommandBarFlyoutForeground CommandBarFlyoutAppBarButtonForeground
            CommandBarFlyoutAppBarButtonForegroundPointerOver TabViewItemHeaderForegroundSelected TabViewItemIconForegroundSelected
            TabViewButtonForeground TabViewButtonForegroundPointerOver TabViewItemHeaderCloseButtonForeground
            TabViewItemHeaderCloseButtonForegroundPointerOver TabViewItemHeaderPressedCloseButtonForeground
            TabViewItemHeaderPointerOverCloseButtonForeground TabViewItemHeaderSelectedCloseButtonForeground
            TeachingTipForegroundBrush TeachingTipTitleForegroundBrush TeachingTipSubtitleForegroundBrush
            TeachingTipAlternateCloseButtonForeground TeachingTipAlternateCloseButtonForegroundPointerOver RefreshVisualizerForeground
            BreadcrumbBarNormalForegroundBrush BreadcrumbBarFocusForegroundBrush BreadcrumbBarCurrentNormalForegroundBrush
            BreadcrumbBarCurrentFocusForegroundBrush BreadcrumbBarEllipsisDropDownItemForegroundPointerOver
            BreadcrumbBarEllipsisDropDownItemForegroundPressed BreadcrumbBarForegroundBrush GraphEditorScaleTextBrush
            GraphEditorHandleLineBrush
            """,
        ["TextFieldNameBrush"] =
            """
            PropertyFieldNameForeground
            """,
        ["TextSecondaryBrush"] =
            """
            TextFillColorSecondaryBrush ButtonForegroundPressed RepeatButtonForegroundPressed ToggleButtonForegroundPressed
            ToggleButtonForegroundIndeterminatePressed ComboBoxItemForegroundPressed ComboBoxItemForegroundSelectedPressed
            ComboBoxForegroundPressed ComboBoxPlaceHolderForeground ComboBoxPlaceHolderForegroundPointerOver
            ComboBoxPlaceHolderForegroundFocused ComboBoxPlaceHolderForegroundFocusedPressed ComboBoxDropDownGlyphForeground
            ComboBoxDropDownGlyphForegroundFocused ComboBoxEditableDropDownGlyphForeground CalendarDatePickerCalendarGlyphForeground
            CalendarDatePickerCalendarGlyphForegroundPointerOver CalendarDatePickerCalendarGlyphForegroundPressed
            CalendarDatePickerTextForeground CalendarDatePickerTextForegroundPointerOver CalendarDatePickerTextForegroundPressed
            DatePickerButtonForegroundDefault DatePickerButtonForegroundPressed LoopingSelectorUpDownButtonForeground
            LoopingSelectorItemForegroundPressed TimePickerButtonForegroundDefault TimePickerButtonForegroundPressed
            MenuFlyoutSubItemChevron MenuFlyoutSubItemChevronPointerOver MenuFlyoutSubItemChevronSubMenuOpened
            MenuFlyoutItemKeyboardAcceleratorTextForeground MenuFlyoutItemKeyboardAcceleratorTextForegroundPointerOver
            MenuFlyoutItemKeyboardAcceleratorTextForegroundPressed ScrollBarButtonArrowForegroundPointerOver
            ScrollBarButtonArrowForegroundPressed TextControlPlaceholderForeground TextControlPlaceholderForegroundPointerOver
            TextControlButtonForeground TextControlButtonForegroundPointerOver ToggleSwitchKnobFillOff
            ToggleSwitchKnobFillOffPointerOver ToggleSwitchKnobFillOffPressed NumberBoxPopupIndicatorForeground
            NavigationViewItemForegroundPressed NavigationViewItemForegroundCheckedPressed NavigationViewItemForegroundSelectedPressed
            NavigationViewItemHeaderForeground TopNavigationViewItemForegroundPressed
            TopNavigationViewItemForegroundSelectedPointerOver NavigationViewButtonForegroundPressed AppBarButtonForegroundPressed
            AppBarButtonKeyboardAcceleratorTextForeground AppBarButtonKeyboardAcceleratorTextForegroundPointerOver
            AppBarButtonKeyboardAcceleratorTextForegroundSubMenuOpened AppBarButtonSubItemChevronForeground
            AppBarButtonSubItemChevronForegroundPointerOver AppBarButtonSubItemChevronForegroundSubMenuOpened
            AppBarToggleButtonForegroundPressed AppBarToggleButtonCheckGlyphForegroundPressed
            AppBarToggleButtonOverflowLabelForegroundPressed AppBarToggleButtonOverflowLabelForegroundCheckedPressed
            AppBarToggleButtonKeyboardAcceleratorTextForeground AppBarToggleButtonKeyboardAcceleratorTextForegroundPointerOver
            AppBarToggleButtonKeyboardAcceleratorTextForegroundChecked
            AppBarToggleButtonKeyboardAcceleratorTextForegroundCheckedPointerOver SplitButtonForegroundPressed
            SplitButtonForegroundSecondary TreeViewItemForegroundPressed TreeViewItemForegroundSelectedPressed
            TreeViewItemCheckBoxBorderSelected TreeViewItemCheckGlyphSelected CalendarViewPressedForeground
            CalendarViewOutOfScopeForeground CalendarViewHeaderNavigationButtonForegroundPressed
            CommandBarFlyoutAppBarButtonForegroundPressed CommandBarFlyoutAppBarButtonKeyboardTextLabelForeground
            CommandBarFlyoutAppBarButtonKeyboardTextLabelForegroundPointerOver CommandBarFlyoutAppBarButtonSubItemChevronForeground
            CommandBarFlyoutAppBarButtonSubItemChevronPointerOverForeground
            CommandBarFlyoutAppBarButtonSubItemChevronSubMenuOpenedForeground DataGridColumnHeaderForegroundBrush
            DataGridRowGroupHeaderForegroundBrush TabViewItemHeaderForeground TabViewItemHeaderForegroundPointerOver
            TabViewItemIconForeground TabViewItemIconForegroundPointerOver TabViewButtonForegroundPressed
            TabViewScrollButtonForeground TabViewScrollButtonForegroundPressed TabViewScrollButtonForegroundPointerOver
            TabViewItemHeaderCloseButtonForegroundPressed TaskDialogCommandDescriptionForeground
            TaskDialogCommandDescriptionForegroundPointerOver TeachingTipAlternateCloseButtonForegroundPressed
            BreadcrumbBarHoverForegroundBrush BreadcrumbBarCurrentHoverForegroundBrush
            """,
        ["TextFaintBrush"] =
            """
            TextFillColorTertiaryBrush ComboBoxPlaceHolderForegroundPressed MenuFlyoutSubItemChevronPressed
            TextControlPlaceholderForegroundFocused TextControlButtonForegroundPressed TopNavigationViewItemForegroundSelectedPressed
            AppBarButtonKeyboardAcceleratorTextForegroundPressed AppBarButtonSubItemChevronForegroundPressed
            AppBarToggleButtonKeyboardAcceleratorTextForegroundPressed
            AppBarToggleButtonKeyboardAcceleratorTextForegroundCheckedPressed SplitButtonForegroundSecondaryPressed
            CalendarViewOutOfScopePressedForeground CommandBarFlyoutAppBarButtonKeyboardTextLabelForegroundPressed
            CommandBarFlyoutAppBarButtonSubItemChevronPressedForeground TabViewItemHeaderForegroundPressed
            TabViewItemIconForegroundPressed TaskDialogCommandDescriptionForegroundPressed BreadcrumbBarPressedForegroundBrush
            BreadcrumbBarCurrentPressedForegroundBrush GraphEditorGridLineBrush
            """,
        ["TextDisabledBrush"] =
            """
            TextFillColorDisabledBrush AccentTextFillColorDisabledBrush ButtonForegroundDisabled RepeatButtonForegroundDisabled
            ToggleButtonForegroundDisabled ToggleButtonForegroundIndeterminateDisabled ComboBoxItemForegroundDisabled
            ComboBoxItemForegroundSelectedDisabled ComboBoxForegroundDisabled ComboBoxHeaderForegroundDisabled
            ComboBoxPlaceHolderForegroundDisabled ComboBoxDropDownGlyphForegroundDisabled CalendarDatePickerForegroundDisabled
            CalendarDatePickerCalendarGlyphForegroundDisabled CalendarDatePickerTextForegroundDisabled
            CalendarDatePickerHeaderForegroundDisabled CheckBoxForegroundUncheckedDisabled CheckBoxForegroundCheckedDisabled
            CheckBoxForegroundIndeterminateDisabled DatePickerHeaderForegroundDisabled DatePickerButtonForegroundDisabled
            TimePickerHeaderForegroundDisabled TimePickerButtonForegroundDisabled MenuFlyoutItemForegroundDisabled
            MenuFlyoutSubItemForegroundDisabled MenuFlyoutSubItemChevronDisabled
            MenuFlyoutItemKeyboardAcceleratorTextForegroundDisabled RadioButtonForegroundDisabled SliderHeaderForegroundDisabled
            TextControlForegroundDisabled TextControlPlaceholderForegroundDisabled ToggleSwitchContentForegroundDisabled
            ToggleSwitchHeaderForegroundDisabled ToggleSwitchKnobFillOffDisabled NavigationViewItemForegroundDisabled
            NavigationViewItemForegroundCheckedDisabled NavigationViewItemForegroundSelectedDisabled
            TopNavigationViewItemForegroundDisabled NavigationViewButtonForegroundDisabled CommandBarEllipsisIconForegroundDisabled
            AppBarButtonForegroundDisabled AppBarButtonKeyboardAcceleratorTextForegroundDisabled
            AppBarButtonSubItemChevronForegroundDisabled AppBarToggleButtonForegroundDisabled
            AppBarToggleButtonCheckGlyphForegroundDisabled AppBarToggleButtonOverflowLabelForegroundDisabled
            AppBarToggleButtonOverflowLabelForegroundCheckedDisabled AppBarToggleButtonKeyboardAcceleratorTextForegroundDisabled
            AppBarToggleButtonKeyboardAcceleratorTextForegroundCheckedDisabled ExpanderHeaderDisabledForeground
            SplitButtonForegroundDisabled SplitButtonForegroundCheckedDisabled HyperlinkButtonForegroundDisabled
            TreeViewItemForegroundDisabled TreeViewItemForegroundSelectedDisabled TreeViewItemSelectionIndicatorForegroundDisabled
            CalendarViewDisabledForeground CalendarViewSelectedDisabledForeground CalendarViewWeekDayForegroundDisabled
            CalendarViewHeaderNavigationButtonForegroundDisabled CommandBarFlyoutAppBarButtonForegroundDisabled
            CommandBarFlyoutAppBarButtonSubItemChevronDisabledForeground TabViewItemHeaderForegroundDisabled
            TabViewItemIconForegroundDisabled TabViewButtonForegroundDisabled TabViewScrollButtonForegroundDisabled
            TabViewItemHeaderDisabledCloseButtonForeground TaskDialogCommandTextForegroundDisabled
            TaskDialogCommandDescriptionForegroundDisabled TeachingTipAlternateCloseButtonForegroundDisabled
            BreadcrumbBarDisabledForegroundBrush BreadcrumbBarCurrentDisabledForegroundBrush
            BreadcrumbBarEllipsisDropDownItemForegroundDisabled
            """,
        ["AccentBrush"] =
            """
            AccentFillColorDefaultBrush TextControlElevationBorderFocusedBrush AccentButtonBackground ToggleButtonBackgroundChecked
            ComboBoxItemPillFillBrush CheckBoxCheckBackgroundStrokeChecked CheckBoxCheckBackgroundStrokeIndeterminate
            CheckBoxCheckBackgroundFillChecked CheckBoxCheckBackgroundFillIndeterminate DatePickerFlyoutPresenterHighlightFill
            TimePickerFlyoutPresenterHighlightFill RadioButtonOuterEllipseCheckedStroke RadioButtonOuterEllipseCheckedFill
            SliderThumbBackgroundPressed SliderTrackValueFillPressed ToggleSwitchFillOn ToggleSwitchStrokeOn
            NavigationViewSelectionIndicatorForeground AppBarToggleButtonBackgroundChecked SplitButtonBackgroundChecked
            ListViewItemMultiArrangeOverlayTextBackground ListViewItemCheckBoxSelectedBrush ListViewItemSelectionIndicatorBrush
            ListViewItemSelectionIndicatorPointerOverBrush ListViewItemSelectionIndicatorPressedBrush
            TreeViewItemSelectionIndicatorForeground TreeViewItemSelectionIndicatorForegroundPointerOver
            TreeViewItemSelectionIndicatorForegroundPressed CalendarViewSelectedBorderBrush CalendarViewTodayBackground
            CommandBarFlyoutAppBarButtonBackgroundChecked InfoBadgeBackground PivotHeaderItemSelectedPipeFill
            SystemFillColorAttentionBrush
            """,
        ["AccentPointerOverBrush"] =
            """
            AccentFillColorSecondaryBrush AccentButtonBackgroundPointerOver ToggleButtonBackgroundCheckedPointerOver
            CheckBoxCheckBackgroundStrokeCheckedPointerOver CheckBoxCheckBackgroundStrokeIndeterminatePointerOver
            CheckBoxCheckBackgroundFillCheckedPointerOver CheckBoxCheckBackgroundFillIndeterminatePointerOver
            RadioButtonOuterEllipseCheckedStrokePointerOver RadioButtonOuterEllipseCheckedFillPointerOver
            ToggleSwitchFillOnPointerOver ToggleSwitchStrokeOnPointerOver AppBarToggleButtonBackgroundCheckedPointerOver
            SplitButtonBackgroundCheckedPointerOver ListViewItemCheckBoxSelectedPointerOverBrush CalendarViewSelectedHoverBorderBrush
            CalendarViewTodayHoverBackground CommandBarFlyoutAppBarButtonBackgroundCheckedPointerOver
            """,
        ["AccentPressedBrush"] =
            """
            AccentFillColorTertiaryBrush AccentButtonBackgroundPressed ToggleButtonBackgroundCheckedPressed
            CheckBoxCheckBackgroundStrokeCheckedPressed CheckBoxCheckBackgroundStrokeIndeterminatePressed
            CheckBoxCheckBackgroundFillCheckedPressed CheckBoxCheckBackgroundFillIndeterminatePressed
            RadioButtonOuterEllipseCheckedStrokePressed RadioButtonOuterEllipseCheckedFillPressed ToggleSwitchFillOnPressed
            ToggleSwitchStrokeOnPressed AppBarToggleButtonBackgroundCheckedPressed SplitButtonBackgroundCheckedPressed
            ListViewItemCheckBoxSelectedPressedBrush CalendarViewTodayBlackoutBackground CalendarViewTodayPressedBackground
            CommandBarFlyoutAppBarButtonBackgroundCheckedPressed
            """,
        ["AccentMarkBrush"] =
            """
            FocusStrokeColorOuterBrush SystemControlFocusVisualPrimaryBrush ComboBoxBackgroundBorderBrushFocused SliderThumbBackground
            SliderThumbBackgroundPointerOver SliderOuterThumbBackground SliderTrackValueFill SliderTrackValueFillPointerOver
            ListViewItemFocusVisualPrimaryBrush ListViewItemFocusBorderBrush CalendarViewFocusVisualPrimaryBrush
            CalendarViewFocusBorderBrush ProgressBarForeground DataGridCellFocusVisualPrimaryBrush
            """,
        ["AccentTextBrush"] =
            """
            AccentTextFillColorPrimaryBrush
            """,
        ["OnAccentBrush"] =
            """
            RadioButtonCheckGlyphFillDisabled SliderThumbBorderBrush
            """,
        ["SuccessBrush"] =
            """
            SystemFillColorSuccessBrush InfoBarSuccessSeverityIconBackground
            """,
        ["WarningBrush"] =
            """
            SystemFillColorCautionBrush InfoBarWarningSeverityIconBackground ProgressBarPausedForegroundColor
            TaskDialogProgressBarSuspendColor GraphEditorControlPointFillBrush GraphEditorControlPointStrokeBrush
            GraphEditorKeyFrameBrush
            """,
        ["ErrorBrush"] =
            """
            SystemFillColorCriticalBrush InfoBarErrorSeverityIconBackground ProgressBarErrorForegroundColor DataGridCellInvalidBrush
            TaskDialogProgressBarErrorColor
            """,
        ["SuccessBackgroundBrush"] =
            """
            SystemFillColorSuccessBackgroundBrush InfoBarSuccessSeverityBackgroundBrush
            """,
        ["WarningBackgroundBrush"] =
            """
            SystemFillColorCautionBackgroundBrush InfoBarWarningSeverityBackgroundBrush TaskDialogProgressBarSuspendBackgroundColor
            """,
        ["ErrorBackgroundBrush"] =
            """
            SystemFillColorCriticalBackgroundBrush InfoBarErrorSeverityBackgroundBrush DataGridRowInvalidBrush
            TaskDialogProgressBarErrorBackgroundColor
            """,
        ["ControlFillColorTransparentBrush"] =
            """
            CardBackgroundFillColorDefaultBrush LayerOnAcrylicFillColorDefaultBrush LayerOnAccentAcrylicFillColorDefaultBrush
            ToggleButtonBackgroundIndeterminateDisabled ComboBoxBackgroundUnfocused
            """,
    };

    // By token, the keys that are a Color and take that of its brush.
    private static readonly Dictionary<string, string> s_colorKeys = new()
    {
        ["SurfaceWindowBrush"] =
            """
            SolidBackgroundFillColorBase ControlOnImageFillColorTertiary
            """,
        ["SurfacePanelBrush"] =
            """
            LayerFillColorDefault LayerFillColorAlt LayerOnMicaBaseAltFillColorDefault
            """,
        ["SurfaceSunkenBrush"] =
            """
            SolidBackgroundFillColorSecondary ControlFillColorInputActive
            """,
        ["SurfacePopupBrush"] =
            """
            SolidBackgroundFillColorTertiary ControlSolidFillColorDefault ControlOnImageFillColorSecondary
            ControlOnImageFillColorDisabled LayerOnMicaBaseAltFillColorTertiary SolidBackgroundFillColorQuarternary
            SystemFillColorSolidAttentionBackground SystemFillColorSolidNeutralBackground
            """,
        ["FillRestBrush"] =
            """
            ControlFillColorDefault CardBackgroundFillColorSecondary LayerOnMicaBaseAltFillColorSecondary
            """,
        ["FillHoverBrush"] =
            """
            ControlFillColorSecondary
            """,
        ["FillPressedBrush"] =
            """
            ControlFillColorTertiary
            """,
        ["ItemHoverBrush"] =
            """
            SubtleFillColorSecondary
            """,
        ["ItemSelectedBrush"] =
            """
            SubtleFillColorTertiary
            """,
        ["BlockFillBrush"] =
            """
            ControlAltFillColorSecondary ControlAltFillColorTertiary
            """,
        ["LineDividerBrush"] =
            """
            DividerStrokeColorDefault CardStrokeColorDefault CardStrokeColorDefaultSolid
            """,
        ["LineOutlineBrush"] =
            """
            ControlStrokeColorDefault ControlStrokeColorSecondary SurfaceStrokeColorDefault SurfaceStrokeColorFlyout
            """,
        ["LineStrongBrush"] =
            """
            ControlStrongStrokeColorDefault
            """,
        ["TextPrimaryBrush"] =
            """
            TextFillColorPrimary
            """,
        ["TextSecondaryBrush"] =
            """
            TextFillColorSecondary
            """,
        ["TextFaintBrush"] =
            """
            TextFillColorTertiary
            """,
        ["TextDisabledBrush"] =
            """
            TextFillColorDisabled AccentTextFillColorDisabled
            """,
        ["SuccessBrush"] =
            """
            SystemFillColorSuccess
            """,
        ["WarningBrush"] =
            """
            SystemFillColorCaution
            """,
        ["ErrorBrush"] =
            """
            SystemFillColorCritical
            """,
        ["SuccessBackgroundBrush"] =
            """
            SystemFillColorSuccessBackground
            """,
        ["WarningBackgroundBrush"] =
            """
            SystemFillColorCautionBackground
            """,
        ["ErrorBackgroundBrush"] =
            """
            SystemFillColorCriticalBackground
            """,
        ["ControlFillColorTransparentBrush"] =
            """
            CardBackgroundFillColorDefault LayerOnAcrylicFillColorDefault LayerOnAccentAcrylicFillColorDefault
            """,
    };

    private static readonly Dictionary<string, string> s_brushes = ByKey(s_brushKeys);
    private static readonly Dictionary<string, string> s_colors = ByKey(s_colorKeys);

    /// <summary>
    /// The theme variant that takes the tokens, or <see langword="null"/> for every one but high contrast.
    /// </summary>
    public ThemeVariant? Variant { get; set; }

    public override bool HasResources => true;

    // The keys that take a brush, and those that take a color, each with the token that gives it.
    internal static IReadOnlyDictionary<string, string> Brushes => s_brushes;

    internal static IReadOnlyDictionary<string, string> Colors => s_colors;

    public override bool TryGetResource(object key, ThemeVariant? theme, out object? value)
    {
        value = null;
        if (key is not string name || !Applies(theme) || Application.Current is not { } app)
            return false;

        if (s_brushes.TryGetValue(name, out string? brush))
            return app.TryGetResource(brush, theme, out value);

        if (!s_colors.TryGetValue(name, out brush)
            || !app.TryGetResource(brush, theme, out object? resource)
            || resource is not ISolidColorBrush solid)
        {
            return false;
        }

        value = solid.Color;
        return true;
    }

    // A lookup without a theme asks for the default one, which is the light theme.
    private bool Applies(ThemeVariant? theme)
        => theme != FluentAvaloniaTheme.HighContrastTheme
            && (Variant is null || theme is null || theme == ThemeVariant.Default || theme == Variant);

    private static Dictionary<string, string> ByKey(Dictionary<string, string> keysByToken)
        => keysByToken
            .SelectMany(pair => pair.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(key => (Key: key, Token: pair.Key)))
            .ToDictionary(pair => pair.Key, pair => pair.Token);
}
