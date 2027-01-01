# UI design rules

These rules apply to every screen that Beutl draws: the editor, its windows and dialogs, the settings, and the package tools. They describe new views, and the part of an existing view that a change lays out anew. An existing view that differs is not a bug by itself, and no pull request has to bring it in line.

Where rules meet, the first of these that has an answer counts:

1. This document.
2. The shared control or style that Beutl has for the job (see [Shared parts](#shared-parts)).
3. [Fluent 2](https://fluent2.microsoft.design/), the design system behind FluentAvalonia.

A rule belongs here when it holds on several screens. How one feature looks and behaves is in its code and its tests, and the reasons are in its pull request, so do not add them.

Values are given with the key or file that holds them. If the two differ, the code is right, and this document needs the update.

## What a screen says

- Name and group things by what people do with them, not by the types and properties behind them. Do not show a C# name, an enum member, a package ID, or the raw text of an exception as a name or a message: give each property and each enum value a display name. `ChoiceNameTests` finds the choices of the property panel that have none.
- Use the terms of video editing, such as **Linear**, **Ease Out**, and **Group**, and the word that Beutl's resources already have. Do not replace a term with a casual phrase. Headings are short and plain, such as **Details** or **Other**. Items on the timeline are elements, not clips. [UI text conventions](ui-text-conventions.md) covers menus.
- Do not add a button that is always there for what a key and a menu that exists can hold. A command gets its key, which puts it into the command palette too, and an item, with that key in it, in the menu of what it acts on. A card that comes up for a moment has only the buttons for what nothing else there does.
- Put the explanation of a choice into its tooltip, not into a line of text below the control. A value, an estimate, a limit, and an error stay visible.
- A percent or degree sign stands after the number, not in the name of the setting. `[Unit]` on the property brings it. An angle has **°**. A value has **%** where 100 stands for the whole or for the unchanged picture or sound. An adjustment from −100 to 100 has neither. `UnitNameTests` finds the settings that differ.
- Leave out what does not help in that place, such as the number of items in a group or the shortcut of a button. A tooltip has room for a shortcut.
- A text that is cut off shows in full in its tooltip. On the timeline it shows in full in its place, while the pointer is on it.

## Spacing

New margins, paddings, and gaps take a step of Fluent 2's [spacing ramp](https://fluent2.microsoft.design/layout): 2, 4, 6, 8, 10, 12, 16, 20, 24, 28, 32, 36, 40, 48, 52, or 56 px. Prefer the multiples of 4. 2, 6, and 10 are for the room inside a control.

These are fixed:

| What | Value | Where it is set |
| --- | --- | --- |
| Contents of a tool tab, from its left and right edge | 8 px | `PropertySectionStyles.axaml`, or the tab itself |
| Bar at the top of a tool tab | 38 px high, with a line below | `ToolTabBar` |
| Field, and heading of a row that opens | 32 px high | `PropertyFieldHeight` |
| Between two fields, beside and below each other | 8 px | `PropertyFieldsPanel` |
| Popup with fields | 8 px on all sides | `FlyoutPresenter` in `Popups.axaml`, the default |
| Popup with a list | 4 px on all sides | `CompactFlyoutPresenterTheme` |
| Card over the preview, its border included | 6 px around its buttons and fields, as in the bars of the timeline, or 4 px where the whole card is one button. A text starts 13 px from the left edge, and a line of text alone makes a card 36 px high | `PlayerView.axaml` |
| Head of a popup, with its title, tabs, or close button | 40 px high | `DraggablePickerFlyoutPresenter` and the other presenters beside it |
| Foot of a popup or a panel, with its buttons | 8 px around buttons that are 32 px high, with a line above | `PopupFoot`, or the panel itself |

## Alignment

Decide on a few vertical lines first. Put the start of every text, the end of every value, and the middle of every icon and color swatch on one of them. The fills are faint, so the eye follows texts and icons, and a miss of 2 px already shows.

Panels with fields, such as the property panel, use these lines:

| From the left edge of a field | px |
| --- | --- |
| A title that is not in a box | 0 |
| The name in a field | 11 |
| The middle of a grip | 13 |
| The middle of an arrow, alone or after a grip | 15 or 31 |
| The middle of the first icon in a row of icons without a field | 18 |
| The name after a grip or an arrow, or after both | 27 or 43 |

| From the right edge of a field | px |
| --- | --- |
| The end of a value, or of one before an icon or two | 12.5, or 34.5 or 62.5 |
| The middle of the last icon, swatch, or check box | 18, and 28 more for each one before it |

These are not steps of the spacing ramp, because they line up shapes of different widths. The fields of a row inside another start 11 px further in, and their second column stays in its place.

## Text

| Size | For |
| --- | --- |
| 14 px (`ControlContentThemeFontSize`) | Names, values, buttons, menu items, and the title in the bar of a tab |
| 12 px | Titles of sections, descriptions, and errors below a field |
| 10 px | `StatusLabel` |
| 16 px | The title of an `EmptyState` |
| 20 px (`SubtitleTextBlockStyle`) and 28 px (`TitleTextBlockStyle`) | Titles of dialogs and pages |

- Do not add sizes between these, such as 11, 13, or 15 px.
- In the panels of the editor every text has the normal weight, titles too. A title stands out by its place, size, and color. Dialogs, pages, and Markdown keep the semibold titles of Fluent.
- A text has the color of its [token](#colors). `TextFaintBrush` is only for marks that one can do without, such as the letters above the numbers of a vector.
- A number that changes while it is dragged or played has a fixed format and a fixed width. A layout follows the size of its tab, never the value.

## Fills and lines

- A field that holds a value has a faint fill and no border. Only the one whose text is being edited has an outline.
- The heading of a row that opens, such as an effect, has a fill as well, open or shut. What it opens lies on the bare panel below, at the same left edge, without a card around it.
- Never put a filled box on another filled box.
- A row that only names something is plain text. It has a fill while the pointer is over it or while it is selected.
- Lines divide sections and nothing else: 1 px in `LineDividerBrush`. A group of settings has one thin frame (`Border.options-group`) with lines between its rows.
- Corners take `ControlCornerRadius` (8 px), or `OverlayCornerRadius` (12 px) on popups and dialogs. Write a number only for a circle, for some corners of a box, or inside a stroke, with a comment.
- A card that lies over the preview or the timeline has the class `OverlayCard`, which brings the frame, the corners, and the shadow. A small tag on the picture and a card with only an icon keep `ControlCornerRadius`.

## Colors

Take every color from a color token of Beutl, with `DynamicResource`. A token is a brush that is named by what it is for, not by how it looks. A literal color is only for what lies on a picture or a video, which does not follow the theme.

Each theme has a value for every token: `ColorTokens.axaml` holds those of the light theme, of Dark (Classic), and of high contrast, and `BeutlDarkBorder.axaml` those of the default dark theme. Change a color there. `ColorTokenTests` finds a token that a theme lacks, and a text that does not stand out from its surface.

| Token | For | Dark | Light |
| --- | --- | --- | --- |
| `SurfaceWindowBrush` | The window, and what shows between the panels | #0E0E0E | #F4F4F6 |
| `SurfacePanelBrush` | Panels and dialogs | #0E0E0E | #FFFFFF |
| `SurfaceSunkenBrush` | What lies behind a list or the preview | #080808 | #F8F8F9 |
| `SurfacePopupBrush` | Menus and popups | #1C1C1C | #FFFFFF |
| `FillRestBrush` | A field, a button, and the heading of a row that opens | 5% white | 3.5% black |
| `FillHoverBrush` | The same under the pointer | 8% white | 6% black |
| `FillPressedBrush` | The same while it is pressed or disabled | 3% white | 2% black |
| `FillOffBrush` | A switch that is off, and the track of a slider | 10% white | 10% black |
| `ItemHoverBrush` | An item of a list or a menu, or an icon button, under the pointer | 5% white | 3% black |
| `ItemSelectedBrush` | An item that is selected | 8% white | 6% black |
| `BlockFillBrush` | The block around code, a note, or a badge | 5% white | 3% black |
| `LineDividerBrush` | Between sections | #2C2C2C | #ECECEF |
| `LineOutlineBrush` | Around a popup or a group of settings | #444444 | #DADADF |
| `LineStrongBrush` | Marks such as those of a ruler | #6A6A6A | #9C9DA3 |
| `TextPrimaryBrush` | Values and headings | #F2F2F2 | #18181B |
| `TextFieldNameBrush` | Names in fields | #DADADA | #37383C |
| `TextSecondaryBrush` | Descriptions and titles of sections | #B4B4B4 | #5B5D63 |
| `TextFaintBrush` | Marks that one can do without | #8A8A8A | #83858B |
| `TextDisabledBrush` | What is disabled | #5A5A5A | #ACAEB3 |
| `AccentBrush` | What is switched on or selected, and the main action of a screen | #2563EB, or the color chosen in the settings | The same |
| `AccentTextBrush` | A link, and an icon or a text that stands out | A light shade of the accent color | A dark shade of it |
| `OnAccentBrush` | Text on the accent color | White, or black on a light accent color | The same |
| `SuccessBrush`, `WarningBrush`, `ErrorBrush` | What succeeded, what needs care, and what failed or destroys something | #46C47F, #F5D04E, #FA6068 | #1B7F46, #8A6400, #C62F3B |
| `SuccessBackgroundBrush`, `WarningBackgroundBrush`, `ErrorBackgroundBrush` | Behind a notice of that kind | #122B1C, #2D2910, #331719 | #E4F5EA, #FDF4D3, #FDE8EA |
| `AnimatedBrush` | A keyframe, and a value that changes over time. Not the curve of a choice, as in a list of easings, which is `TextPrimaryBrush` | #F2A93B | #C76A12 |
| `ToolRazorBrush`, `ToolSlipBrush`, `ToolRollBrush`, `ToolSlideBrush` | The tools of the timeline | #FF7A59, #2BC4B6, #C58BFF, #5B9BFF | #C8431F, #0E7C73, #7C3AED, #2563EB |
| `AgentBrush` | What a turn of an agent changed, while it is played | #B49CFF | #7350D6 |

- Take the token by its meaning, also where two of them look alike now. A warning is not a keyframe, and a tool that cuts is not a failure.
- `ItemSelectedPointerOverBrush`, `ItemSelectedPressedBrush`, `AccentPointerOverBrush`, and `AccentPressedBrush` are the states of their tokens. `AccentMarkBrush` is the accent color for thin parts on a surface, such as a slider.
- The dark theme has one ground, with lines between the panels. The light theme has white panels on a gray window, with a line below the title bar only. So give a panel `SurfacePanelBrush` and what lies between panels `SurfaceWindowBrush`, although they look alike in the dark theme.
- A new color is a new token in all four themes. Add one only for a meaning that none of these has.
- The controls of FluentAvalonia and Dock follow the tokens. `FluentColorResources` has a table of their keys and the token that each takes, and `ControlFillResources` one for boxes, buttons, and switches, so a plain `TextBox`, `ComboBox`, or `Button` has the right colors already. Do not use the keys of FluentAvalonia, such as `TextFillColorSecondaryBrush`, in a view. `ColorTokenTests` finds them. Only a part that needs a `Color`, such as a stop of a gradient, takes the key without `Brush` at its end, which has the color of its token.
- High contrast has the colors of the system, and no fills: every box has a border there. The tokens take care of that, a literal color does not. Only a row of a list has a fill there while it is selected or pointed at, and every token of a text or a mark in it is then the color of the selection's text (`HighContrast` in `Beutl.Controls`), so a list needs no style for that.
- High contrast inherits the light theme, although the system's colors are dark by default. Choose between two pictures or two sets of colors with `HighContrast.HasDarkWindow`, not by `ThemeVariant.Light`.

## Shared parts

| For | Use |
| --- | --- |
| Fields in one or two columns | `PropertyFieldsPanel` |
| A number | `NumberSliderEditor` with the theme `NumberSliderFieldEditorTheme`, so that a drag anywhere on the field changes it |
| Two to four numbers | `Vector2Editor`, `Vector3Editor`, or `Vector4Editor` with `EditorStyle="Field"` |
| Text, in a view without a property editor | `TextBox` with the theme `PropertyFieldNamedTextBox`, and the name in its `Tag` |
| A choice, in such a view | `ComboBox` with the theme `PropertyFieldComboBox`, and the name in its `Tag`, inside a `Border` with `PropertyFieldBorder`, which draws the field. `PlaceholderText` is what it says while nothing is chosen |
| A choice that can be typed too | `ComboBox` with `PropertyFieldEditableComboBox` and `IsEditable="True"`, without a `Border` |
| A choice in a bar or a footer | `ComboBox` with `LiteComboBoxStyle` |
| A text that can be cut off | `TrimmedTextBlock`, which then has all of it in its tooltip |
| A dialog with fields | `LargeContentDialog`, with `FitsContentHeight` when it has only a few of them |
| Switching between a few views | `TabStrip` with `SegmentedTabStrip` |
| A number that also has names, such as a weight | `NumberSliderEditor` with the arrow of a list in `ValueListContent`, as in `FontWeightField` |
| A row of a list in a popup, which a click turns on or chooses | `ToggleButton` with the theme `PropertyListToggleButton`, and what says more in its `Tag`. With the class `box` its mark is in a box, for choosing several |
| An icon that is on or off, or a few of which one is on | `ToggleButton` with the theme `PropertyFieldIconToggleButton`, or `RadioButton` with `PropertyFieldIconRadioButton` |
| A value that is on or off | `BooleanEditor` with `EditorStyle="Field"`: the name, and a check box at the end of the field. A click anywhere on the field turns it on or off. A row of the settings has a switch instead |
| One of two or three words, all of which are in sight | A switch over the box of the field: `ChoiceSwitchEditor` for the values of an enum, or a `TabStrip` with `SegmentedTabStrip` in a `SwitchFieldPanel`, as in `FrameFitEditor` |
| A color | `ColorEditor` with `EditorStyle="Field"`, `SimpleColorPickerButton` in a list or a bar, or `SimpleColorPicker` in a popup |
| A popup that waits to be confirmed, stays open, or can be dragged | `DraggablePickerFlyoutPresenter`, with a `Title` |
| A popup with many things to pick one from | `SearchablePickerFlyout`, or `LibraryItemPickerHelper` for what is in the library |
| Any other popup | `Flyout`, whose title has the theme `PopupTitle`, and the titles of its sections `PopupSectionTitle`. One with a list has `CompactFlyoutPresenterTheme` |
| The frame of a `Popup` | `Border` with the theme `PopupBorder` |
| A field in a popup that is made in code | `PopupFields` |
| A button with words among fields | `Button` with the theme `PropertyActionButton` |
| An easing | `EasingEditor` with `EditorStyle="Field"`, which has the curve below the field. Its button opens the list of easings (`EasingPicker`) |
| The easing of a line between two keyframes | `KeyFrameEasings`, which finds the lines that the selected keyframes stand for, has the items for their menu, and opens the same list beside the line |
| Where something is, how large, and how far it is turned | `PlacementSection`, which every property that holds a `Transform` has in place of a list of transforms |
| A row of the settings | `OptionsDisplayItem` in an `OptionsGroupPanel`, and its texts in `SettingsSearchIndex`, by which the search of the settings finds it |
| An icon button in the bar of a tab | `Button` with `ToolTabBarIconButtonTheme`, and its name as the tooltip |
| A box in the bar of a tab, such as a search | `TextBox` with `ToolTabBarTextBoxTheme`: as high as the buttons, and like them without a fill until the pointer is on it |
| Kinds of things in a tool tab, which each need a page | `TabStrip` with the class `toolTabNavigation`, with their names, in a row below the bar |
| A context menu with many items, a few of which are wanted most of the time | `NearestFirstMenuFlyout`, with the group of those items first |
| A list or tab with nothing in it | `EmptyState` |
| The state of something, in a word | `StatusLabel` |

## Popups

A popup is a piece of the panel that it opens over, so look at both in one capture, not at the popup alone.

- It has the fields of the property panel, with their names in them, and not labels above plain boxes. Its title, its fields, and its buttons have the same left edge.
- The head has the title on the left, in the normal weight. Its buttons are on the right, and the last one is 6 px from the right edge, as far as from the top. So is a button at the end of a row or in the corner of a tile: as far from that side as from the top. A title that comes from a menu loses the ellipsis, which stood for the popup.
- What changes at once needs no buttons to confirm it. A popup that does has a foot like that of the export panel: **Cancel**, and then the main action in the accent color. Such a popup has no close button in its head.
- One with many things to pick one from, such as an effect or a font, looks like the library tab, with the same headings, tiles, and rows (`LibraryItemPickerFlyoutPresenter`). A search field that has the focus takes the place of the title. A click or Enter picks a thing and closes the popup, so it has no foot. Its size stays while one searches.

## Interaction

### Choices and menus

- Count the clicks. A small choice in the middle of an edit is a menu at the pointer, where one click chooses and acts. With only one option, act without asking. A dialog is for several inputs at once, or for an action that cannot be undone.
- A command with one value that has a usual size acts at once with the last one, and a card lets the user change it afterwards (`TimelineNoticeChoice`).
- A click on a row of a list of choices applies it. A check mark only says what is chosen or done; it is not the button of a row.
- The menu of a thing lists only what can be done with it as it is now, and leaves out the rest. What it is opened for most often is the nearest to the pointer (`NearestFirstMenuFlyout`).
- Every item of a menu has its name, also Copy and Delete. One that is on or off is named after what it shows, such as **Thumbnails**, and not after the change, such as "Disable Thumbnails".
- An item in the menu of a selected element that gives a value, such as a color or a lock, gives it to every selected element that can take it, in one step of the history.
- A new action on a property goes into the menu of the button at the end of its field, not into another button beside the input.
- What the buttons of an entry or a card over an object do is in its menu too.
- An element has one object that it is about, and beside it only what works on that, such as a group or a change of speed. Anything else from the library becomes an element of its own wherever it is dropped, and removing or hiding the only object removes or hides the element.

### Fields and values

- What is typed, dragged, or chosen in a field applies at once and is one step of the history. There is no button to apply it. A value that is not possible goes back to the one before.
- The settings of an item in a list open in place below its heading, not in a window. A field whose value has settings of its own, such as a stroke, opens them in a popup at the field. A popup shows what is set often, and has the rest on a page behind the row **Details**.
- The fields of something that an object can lack, such as the transform of a brush, are there from the start and show its defaults. The first edit adds it, and looking at it changes nothing.
- A field that only some choices of another field use is there while one of them is chosen, right below that field. `[UsedWhen]` on the property says which choices those are.
- What changes over time, or between the values of an effect, is a chart above the fields, which a drag on it edits too.
- A dialog that makes something starts with the settings of what is open where it was asked for.

### What takes a while

- What keeps a long task from starting is told before the button is pressed, with how to put it right.
- A task says where it was started how far it is, with the button that stops it, and then what came of it. There is no row or card once nothing is left to do.
- What takes long or fills the drive does not begin with a click on a row. It is an item of the menu that says so.
- A value that one needs for a choice is worked out in the background, and the old one stays until the new one is known.

### The pointer and the keyboard

- What has just been pressed or opened stays under the pointer.
- A drag that changes a value by the movement of the pointer hides the pointer (`PointerLockHelper`). Before the drag, the pointer is the arrow, not the hand.
- Escape leaves what is edited first, and then the selection.

## Over the picture and the timeline

- What one can see is edited where it is, and only one way of editing is there at a time. The handles of the object are away while its text or its path is edited.
- What is drawn over the picture, such as a handle, a line, or a caret, has the same size at any zoom, and a literal color with a dark or light edge, since the picture can have any color. The accent color is for what changes the object, and the amber of keyframes for what has a time.
- A guide that says where something may lie darkens the rest in place of filling the area, so that the picture keeps its colors where one works.
- A mark that has no room is left out or becomes a plain mark. It is never only an ellipsis.
- The numbers of a ruler or a graph are round at every zoom and as short as they can be (`TimeRulerTicks`, `ValueRulerTicks`).
- A button on a picture brings a solid ground, and is there only under the pointer or the keyboard.
- What has a look of its own, such as an effect or a file, is shown as a picture of it. What has none has an icon.

## Motion

- `UiMotion.Fast` (83 ms) is for feedback and small fades, `UiMotion.Normal` (167 ms) for what appears, and `UiMotion.Slow` (250 ms) for what an expander opens. A change of height takes `MotionSpring`, as in `RevealHost`, `SmoothHeight`, and `SwapPanel`.
- What a change displaces moves in the same frames and on the same curve (`ImplicitMotion`, `RevealHost`). Where that is not possible, the change shows at once: one part that glides while its neighbors jump looks worse than no motion.
- The mark of what is selected, such as the line under a tab, in the dock or in a tool tab, or the fill in a `SegmentedTabStrip`, slides to what is selected next. What that shows is there at once.
- With Reduce motion on (`UiMotion.IsReduced`), nothing travels or changes its size over time. What appears still fades in, in place.

## Before a pull request

Design every state, and look at each in a capture from a headless test (`tests/Beutl.HeadlessUITests`):

- nothing there, loading, failed, disabled or locked, and several things selected;
- a long name, a long number, and the language with the longest text;
- the narrowest and the widest size, with every heading open;
- the dark, light, and high contrast themes. The default is `BeutlDarkBorder.axaml`.

`ElementPanelTests.Lines.cs` opens every heading of the property panel and lists the texts and icons that stand on none of its lines, and `ControlFillTests.cs` checks the fills. Extend them when you add an editor or a control.
