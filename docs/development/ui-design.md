# UI design rules

These rules apply to every screen that Beutl draws: the editor, its windows and dialogs, the settings, and the package tools. They describe new views, and the part of an existing view that a change lays out anew. An existing view that differs is not a bug by itself, and no pull request has to bring it in line.

Where rules meet, the first of these that has an answer counts:

1. This document.
2. The shared control or style that Beutl has for the job (see [Shared parts](#shared-parts)).
3. [Fluent 2](https://fluent2.microsoft.design/), the design system behind FluentAvalonia.

Values are given with the key or file that holds them. If the two differ, the code is right, and this document needs the update.

## What a screen says

- Name and group things by what people do with them, not by the types and properties behind them. Do not show a C# name, an enum member, a package ID, or the raw text of an exception as a name or a message: give each property and each enum value a display name. `ChoiceNameTests` finds the choices of the property panel that have none.
- Use the terms of video editing, such as **Linear**, **Ease Out**, and **Group**, and the word that Beutl's resources already have. Do not replace a term with a casual phrase. Headings are short and plain, such as **Details** or **Other**. Items on the timeline are elements, not clips. [UI text conventions](ui-text-conventions.md) covers menus.
- Do not add a button that is always there for what a key and a menu that exists can hold. A command gets its key, which puts it into the command palette too, and an item, with that key in it, in the menu of what it acts on. A card that comes up for a moment has only the buttons for what nothing else there does.
- Put the explanation of a choice into its tooltip, not into a line of text below the control. A value, an estimate, a limit, and an error stay visible.
- A percent or degree sign stands after the number, not in the name of the setting. `[Unit]` on the property brings it. An angle has **°**. A value has **%** where 100 stands for the whole or for the unchanged picture or sound. An adjustment from −100 to 100 has neither. `UnitNameTests` finds the settings that differ.
- Leave out what does not help in that place, such as the number of items in a group or the shortcut of a button. A tooltip has room for a shortcut.
- What another computer does starts with its name, such as **Studio PC · 43%**. While nothing is heard of it, that text has the color of a warning and not that of a failure, as the work goes on there.
- Where a row has one line below its name, what the user may want to act on takes the place of what one can do without, such as **Conflicting changes** in place of the folder of a project (`ProjectSyncLine`). It has the accent color when there is something new, and that of a warning when the user has to decide.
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
- Colors that an agent draws over pictures and elements of any color are in `AgentEditMarks.Colors`, one for each agent that works at the same time.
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
| One of two or three words, all of which are in sight | A switch over the box of the field: `TabStrip` with `SegmentedTabStrip` in a `SwitchFieldPanel`, as in `FrameFitEditor` |
| A color | `ColorEditor` with `EditorStyle="Field"`, `SimpleColorPickerButton` in a list or a bar, or `SimpleColorPicker` in a popup |
| A popup that waits to be confirmed, stays open, or can be dragged | `DraggablePickerFlyoutPresenter`, with a `Title` |
| A popup with many things to pick one from | `SearchablePickerFlyout`, or `LibraryItemPickerHelper` for what is in the library |
| Any other popup | `Flyout`, whose title has the theme `PopupTitle`, and the titles of its sections `PopupSectionTitle`. One with a list has `CompactFlyoutPresenterTheme` |
| The frame of a `Popup` | `Border` with the theme `PopupBorder` |
| A field in a popup that is made in code | `PopupFields` |
| A button with words among fields | `Button` with the theme `PropertyActionButton` |
| An easing | `EasingEditor` with `EditorStyle="Field"`, which has the curve below the field. Its button opens the list of easings (`EasingPicker`) |
| The easing of a keyframe | `KeyFrameEasings`, which has the items for its menu and opens the same list |
| Where something is, how large, and how far it is turned | `PlacementSection`, which every property that holds a `Transform` has in place of a list of transforms |
| A row of the settings | `OptionsDisplayItem` in an `OptionsGroupPanel`, and its texts in `SettingsSearchIndex`, by which the search of the settings finds it |
| An icon button in the bar of a tab | `Button` with `ToolTabBarIconButtonTheme`, and its name as the tooltip |
| A box in the bar of a tab, such as a search | `TextBox` with `ToolTabBarTextBoxTheme`: as high as the buttons, and like them without a fill until the pointer is on it |
| Kinds of things in a tool tab, which each need a page | `TabStrip` with the class `toolTabNavigation`, with their names, in a row below the bar |
| A context menu with many items, a few of which are wanted most of the time | `NearestFirstMenuFlyout`, with the group of those items first |
| A list or tab with nothing in it | `EmptyState` |
| The state of something, in a word | `StatusLabel` |
| Things of several computers, or of the cloud, in one list | A heading with the name of the computer, or **Cloud**, above those of each (`ProjectListHeadingView`), with a dot while another computer is there. What the heading says is not said again on each of them. With only those of this computer there are no headings |
| Whether a computer is there, in a word | A dot in the color of its state before the word, as in `OtherComputersSection` |
| A project that stays on another computer | `OtherProjectView`, in the place of the editor and with its parts: the same tabs, Agent tab, timeline and export panel. What needs the project here is left out and not disabled. A bar above the picture says what can be done, and in the color of a warning when that computer is away. What was there last stays, dimmed, until it is back |

## Popups

A popup is a piece of the panel that it opens over, so look at both in one capture, not at the popup alone.

- It has the fields of the property panel, with their names in them, and not labels above plain boxes. Its title, its fields, and its buttons have the same left edge.
- The head has the title on the left, in the normal weight. Its buttons are on the right, and the last one is 6 px from the right edge, as far as from the top. So is a button at the end of a row or in the corner of a tile: as far from that side as from the top. A title that comes from a menu loses the ellipsis, which stood for the popup.
- What changes at once needs no buttons to confirm it. A popup that does has a foot like that of the export panel: **Cancel**, and then the main action in the accent color. Such a popup has no close button in its head.
- One with many things to pick one from, such as an effect or a font, looks like the library tab, with the same headings, tiles, and rows (`LibraryItemPickerFlyoutPresenter`). A search field that has the focus takes the place of the title. A click or Enter picks a thing and closes the popup, so it has no foot. Its size stays while one searches.

## The transcript

- What is said in the scene is running text, one paragraph after another with the time of its first word before it (`TranscriptTabView`). It is made from the elements as they are now, so an edit on the timeline changes the text, and an edit of the text the timeline.
- Words are selected as in a text: with a click, by dragging, with Shift, and with the arrow keys. A click also moves the playhead there. **Delete** cuts them out of the picture and the sound that are linked, and what comes later moves up on every layer.
- What was cut stays in the text, struck through, and comes back alone with **Restore**. The menu of the bar hides it.
- Filler words have a dotted line below them, and a long silence is a small fill with its length. The buttons of the bar select all of a kind, and a click on one of them leaves it out.
- The foot has what can be done with the selection. Without one it shows how long the speech is, or how far the transcription or the download of its models is, and **Add Subtitles**, in the accent color while there are words without a subtitle, and then **Subtitle Template**.
- Subtitles follow the words that they were made from (`TranscriptSubtitles`): a cut or a correction changes their text and their time, one without words goes, and comes back with them. One that is locked, or whose text or length was changed by hand, stays as it is. Its place and its look do not count.
- Music can have words too. **Layers to Transcribe** in the menu of the bar chooses the layers that are listened to, and the menu of an element starts with its layer alone. Before the first transcription a split button does both: its arrow opens a list with the language and check boxes for the layers that stays open while one picks layers, the line above it says what is chosen, and its left part starts. With sound on one layer the list has only the language.
- The language is the one of the last transcription, and at first that of Beutl. It is only for what is written down from then on: the row of what has no text yet has a split button of its own, whose arrow chooses the language of that, so two layers can be in two languages. **Transcribe Again** has all languages, and each one starts at once. Text that is there stays until the models of another language are downloaded, and when that fails, a row above the foot offers another try.

## The property panel

- While nothing is selected, it shows the scene (`ScenePanelView`), with the head and the fields that an element has. A scene without elements starts with the first steps, such as importing media.
- What an effect is still working out, such as the removal of a background, is a row above its fields (`EffectStatusRow`): what happens, how far it is and about how long it takes, a thin bar, and the button that stops it, goes on, or tries again. There is no row once nothing is left to do. What one field of an element makes the computer work out has that row right below the field, which then takes the whole width (`FrameInterpolationField`).
- One effect that can work in two ways has a switch for them as its first field, whose words say what the result is and not how it is made, such as **Keep** with **Voice Only** and **Other Sounds Too** (`NoiseReductionPropertiesEditor`). Below it are only the fields of the way that is chosen, and each way keeps its own values.
- Something that a result leaves out and that one may want to put right, such as the frames on which a picked subject is not seen, is told in that row too, as a warning with a link that moves the playhead there. It is only told once the work is done and nothing else has the row.
- A choice that is made on the preview, such as which subjects stay (`BackgroundRemovalSubjects`), has a switch in the panel. Taking the choice starts it, and a button below the field starts it again. The field is only there where a click has an effect.
- What a model gets wrong is put right on the preview with a brush (`CutoutBrushSession`): a button in the panel starts it, what goes is red, and a bar has the kind, the size, and how far a stroke reaches. A stroke that keeps something reaches 25 frames on each side unless the user says otherwise, and one that removes something only its own frame, as a gap has mostly closed a moment later. With a reach, what was painted is cut out along its edge. Without one, it holds as it was painted. A row below the button tells in how many places it was put right, and takes all of it back.
- What is typed or chosen applies at once and is one step of the history. There is no button to apply it. A value that is not possible, such as a duration of zero, goes back to the one before, and a text that is no value stays to be corrected, as in every field.
- The curve behind the name of a field says how its value gets from key to key, or how a loop repeats that (`MovementButton`). A loop is an expression that the window of the menu's **Loop…** reads and writes (`KeyFrameLoop`), so the diamond does not mark it as one.
- A click on that curve opens a window for what is changed most often: the values, the easing, and the loop, whose field leads to its window. Both windows have the two ways to all of the keyframes (`KeyFrameEditingButtons`), which are the graph editor and the inline view on the timeline. The window of the easing goes when one of them is taken. That of the loop stays, so that the curve can be watched there.
- Easings are chosen from one list everywhere (`EasingPicker`): the window of a moving field, a field, the menu of a keyframe, and the graph editor. A switch takes a way at once, such as **Ease Out**, and keeps the kind that was there. Below it are the kinds as cards with their names, and below those the handles of a spline or the values of a spring. The tooltip of a card tells its whole name and how strong it is.
- The menu of a keyframe has **Linear** and the three ways with a dot at the one that is there, and **More easings…**, which opens the list at the keyframe. It is the same in the preview, in the inline view, and in the graph editor. An easing that is none of the four has its name at the end of that last item.
- An easing is named for the way that leads to its keyframe. The graph editor's **Easy Ease** operations, which change the handles on both sides of a keyframe, have names of their own.
- An element that shows another scene has a field for each input of that scene (`PlacedSceneInputsSectionViewModel`), after the fields that say which scene it is and how it plays. A sound has those that the sounds of the scene use, a picture the others, and one that both use is in both, each with its own value. A field shows the scene's value until an edit gives this element one of its own. Without inputs there is no section. Several selected elements have the section together when they show the same scene; an edit then goes to each of them, and so does the way back to the scene's value.
- The parameters of a script (`ScriptParametersEditor`) look like those inputs: a section with a field for each, which has the name of the parameter and the editor of its value. The button in the title adds one and asks for its name at once, and the menu of the field renames, moves, and deletes it. In a script effect the same title and fields come below the script.
- A dot in the accent color right behind the name of a field (`PropertyEditor.NameMark`) says that its value is not the one it would have without a change here, and the tooltip says which that is. The menu then has the way back, such as **Revert to Scene Value**, in the place of **Reset**.
- The field of a file that a person has named, as an input of a scene, has that name first and the name of the file below it.
- The words of a switch are never cut. In a narrow panel the switch moves below its name, in the same box, as the text of a field for text is.
- **Reframe to Subject** (`FitSubjectButton`) is right below how a picture is fitted into the frame, and only there while the frame leaves a part of the picture out, or would if the picture filled it. What it makes are keyframes of X, or of Y where the picture is higher than the frame.
- **Duplicate with Another Aspect Ratio** of the scene, which the menu of a scene in the file tab has too, opens the copy without asking for anything but the shape (`SceneReframer`). What fills the frame fills the new one, texts go to where no app covers an upright video, what lies on each other stays together, and the rest keeps its place in proportion. The copy is on its own from then on.
- A video that is added fits the frame, and so does an image that is larger than the frame (`InitialFrameFit`). The fit stays with the picture and follows the size of the scene, so its scale starts at 100%.

## The node graph

- An input that has a value is a field of the property panel, with its port at the edge of the node beside the value. It offers what the field in the panel does: the diamond, the menu, and the window of a brush.
- A wire takes the place of the value alone. The name stays, and a row of one line keeps its height, so nothing below it moves when a wire comes or goes. A field of several lines, such as a text, shrinks to the line of its name.
- What the object in an input has, such as the brush of a stroke, opens in place below a heading, since a window has no ports. The swatch in the heading still opens the window.
- Every name in a node starts at one line (`FieldLayout.NodeTextInset`), which leaves room for the arrow of a heading. Where a node is made narrow, its own name goes on in the next line, and the names of its inputs are cut off.
- Ports without a field stand in two columns, the inputs at the left and the outputs at the right (`NodeRowsPanel`), so that the wires from one effect to the next are straight. A wire drops anywhere on such a row, and takes the port that it can end at.
- An input that does nothing as things are, such as the width of a text that does not wrap, has no row unless it is connected.
- A choice is always a list there, as a node has no room for its words beside each other. Properties that share a row in the panel, such as a width and a height, have a row each, with a port of its own.
- What comes from outside the graph has a node of its own with its ports at the right, such as the inputs of the scene (`SceneInputsNode`), so that the graph shows where a value comes from. A menu that connects a field to one adds that node and the wire, not a mark in the field.

## The preview

- What one can see is edited where it is: a drag moves an object, a double click edits its text or its path or opens the scene that it shows, and a gradient whose window is open has its line and its colors over what it fills. Only one of these is there at a time. While a gradient or a text is edited, the handles and the bar of the object are away.
- **Render and Play** renders the selected range, or the time of the selected elements, before it plays it. The green line of the ruler says how far it is. Only when it takes more than a second does a card at the lower edge of the preview tell the count and the time left, with **Cancel** as its only button. Space plays what is ready, and what is ready stays after a cancel or an edit.
- The bar beside what was selected in the preview (`PreviewSelectionBar`) has a few buttons for what is done most often. Nothing is only in it: the menu of the preview has the same actions with their names, and more. A selection made on the timeline does not bring it up, a drag and the playback take it away, and it can be switched off.
- What the bar offers follows from the properties of the object, such as a fill or a source (`PreviewSelectionViewModel`), so an object of an extension has it too.
- The bar is above the object, below it where the preview ends, or over its top where the object fills the preview.
- The keys for what is selected are those of the timeline, whether the timeline or the preview has the focus. Escape leaves what is edited first, and then the selection.
- What is drawn over the frame, such as a handle or a path, has fixed colors with a dark edge, as any picture can be under it, and keeps its size at any zoom. Accent is for what changes the object, and the amber of keyframes for what has a time.
- What Beutl does by itself for a while shows in the place of the choice that allows it. While playback cannot keep up at the resolution **Auto**, its box has the one in use in `AccentTextBrush`, such as **1/2**, with the reason in the tooltip and without a change of its width (`PlayerView.LoweredResolutionLabel`). A notice would come and go with the content.
- A guide that says where something may lie, such as the area that an app leaves free (`AppSafeArea`), darkens the rest in place of filling the area, so that the picture keeps its colors where one works. Of several chosen, only what is free in all of them stays bright.
- The path of a selected object that moves (`MotionPathOverlay`) is there without being asked for, and nothing shows for one that does not move. A hollow diamond is a keyframe of X or Y alone, and stays on its line until the pointer is clearly off it. What cannot be changed is pale.
- While inputs are added to the scene, a click on an element opens a menu of its properties at the pointer (`SceneInputChoiceList`), and selects nothing. The menu stays open for the next choice, has what is changed most often first, and takes the element's fields from the property panel. The next click at the same place is for the element below, and one in a group comes before the group. The handles and the bar are away meanwhile, with every tool but the hand.
- What an agent has just changed has a frame and a tag that says what it was (`AgentMarkOverlay`), and a ring on the timeline. It says what is done, since an edit is there at once. The tag goes on with the agent, and thin frames stay after its turn until the user does the next thing. The selection, the playhead, and what the user is doing stay as they are: what is selected keeps its handles and gets the tag alone, and a change at another time has a button at the bottom that goes there.
- What a turn of an agent changed can be played on its own, as it is and as it was (`AgentTurnPlayback`). The preview shows copies of the scene then, so nothing in it can be picked. Its controls (`AgentTurnPlaybackBar`) are in the place of the seek bar and the footer, whose height stays the same (`Player.FooterCover`), and nothing but a frame and a tag for the first two seconds of each change lies on the picture. **Before** is left of **After**. What the user does next, such as an edit or a press on the timeline, ends it where it is (a paused change can still be stepped through by its frames), and **Exit** and Escape go back to where the playhead was.
- A selected video or image that is larger than the frame is there as a whole while nothing plays (`CroppedPictureOverlay`): what the frame leaves out is dark, and lies under the frame. One can take hold of it there as well.
- While a video is looked at for the people in it, a tag at the upper left says how far that is, with a button that stops it (`SubjectFramingSession`). It also says for a while that nobody was found. The picture stays in the middle until then, and can be edited.
- Where a video follows somebody, a click on anybody else in it has it follow them for that shot. The box around them and its tag say so before the click. **Choose Another Person** makes the preview small enough for all of the picture meanwhile, with a box around everybody, and Escape or a click beside them goes back.
- What is dragged stops at the middle and the edges of the frame, and where its middle is in line with that of another object (`PlacementSnap`). A line shows which one it is, and nothing stops the object while the Ctrl or the Command key is held.
- Lines, handles, and bars have the same size at any zoom. A line over the picture has a literal color, and one that has to be found, such as a caret, has a thin edge in white or black as well, since the picture can have any color.
- What is typed, dragged, or chosen is in the picture at once. A drag is one step of the history, and so is the editing of a text, from the first letter until it is left. While it goes on, the undo keys take back what was typed, a word at a time.
- While subjects are picked (`SubjectPickOverlay`), the preview shows the frame of the file uncut where the element has it, with the handles and the bar away. What is picked is tinted in the accent color, more weakly what a click at the pointer would pick, and each click leaves a dot, white where it adds and red where it takes away. Each click is one step of the history. A bar at the bottom (`subjectPickBar`) says what to click, takes the last click of this picking back, and has **Cancel** (Escape), which takes back those of this picking, and **Done** (Enter) in the accent color, which keeps them. Nothing under the bar is picked. Playback, another element, and another tool end picking as **Done** does. Picking that ends with nothing picked leaves the field at all of them.
- While colors are matched (`ColorMatchView`), the element and its reference take the place of the frame, beside each other and each with a seek bar. The color cast goes by itself, and a click on the same thing in both says how light the element has to be. A click on another element in the timeline makes that one the reference. The bar below is the one of picking subjects, and nothing is written before **Done**.
- A new text has letters, which are selected, so that what is typed takes their place. A text that is left without letters gets its old ones back, since it could not be found again.

## The timeline

- An element is filled with its color. Where it shows pictures or a waveform, it is dark with a tint of its color, and the name is on a tag in the color at its start (`ElementNameHost`). The tag is only as wide as the name and leaves most of the element to the media.
- An element whose media are still on their way from another computer is dark as well, and how much of them is there stands after its name (`MediaArrivals`). The preview says it for what is at the present time, in its lower left corner.
- The name stays at the left edge of the view while its element scrolls past it.
- A click on the edge of an element chooses an edit point, which the keys then move, and no element is selected meanwhile. The middle of a cut takes both sides, and beside it a click takes one. A second click leaves what is linked with the element out, and the next one takes it again. A drag moves what a click there chooses, and leaves it chosen.
- A chosen edit point has a bracket of 1 px in the color of text on the border of the element at each edge that moves (`ElementEdgeMarks`), and a faint one shows what a click would choose. The brackets and the second line of the readout turn to the error color where the point cannot go on, and the line says why.
- A keyframe is a filled diamond, and the outline of one is where a loop repeats a keyframe. In a graph, what a loop makes is dashed.
- While something is still worked out for an element, such as the removal of its background, a thin line at its bottom shows which part of it is done (`ElementAnalysisLine`). The marks of keyframes move up to stand above it, and there is no line once all of it is done.
- A frame that has something of its own, such as the clicks that pick a subject, has a round dot on the element (`ElementPickMarks`), above the line of the analysis and above the marks of keyframes where there are any. A line through the dot says how far that reaches, as what a brush put right on one frame does on the frames around.
- The name of a marker is on a tag in the ruler, below the times, and ends before the next marker. The tag is a handle: a drag on it moves the marker.
- A tag that has no room for more than an ellipsis is left out, or is a plain mark for a marker.
- An element that is not rendered, because its layer is off or others are soloed, is dimmed, and so is one that is locked or disabled. Lay the ground of the timeline over it (`veil` in `ElementView.axaml`) in place of an opacity, which would show a waveform through the name.
- The times on the ruler are round at every zoom and as short as they can be, such as `0:05`, and `10f` between two seconds (`TimeRulerTicks`).
- The times and their ticks stand on the middle line of the ruler. Only while the scene has markers do they move up, above the tags of the markers, so that no half of the ruler is empty.
- The values beside a graph follow the same rules (`ValueRulerTicks`): round at every zoom, with ticks that divide them into round steps, in the text and the tick color of the times. A line across the graph is where a tick is.
- The handle of the start of the scene is the right half of the one at the present time, and that of the end is its left half (`TimelineScale`). The present time is drawn over both.
- Where the sound is over 0 dB by more than the settings say, 1 dB at first, is red (`ClippingMonitor`): over the waveform of an element that is too loud on its own, and on the lower edge of the ruler where the scene as a whole is, which several quiet elements can be together. A mark is at least one pixel wide, and its tooltip has the peak. While nothing is too loud, nothing is there. The panel of the element has a row below the volume then, with a link that lowers it.
- The horizontal scroll bar is a line that grows into a picture of the whole timeline while the pointer is on it (`TimelineOverview`). It lies over the lowest layer then and moves none. A drag of its frame scrolls, a drag of the frame's edges zooms, and a double click shows everything and then what was there before. It moves the view and never the playhead. It stays shut while an element is dragged over it, while one scrolls, and in a scene without elements.
- What the timeline does with several elements over a while, such as measuring how loud they are, is told by a card in the place of the bar for the selection (`TimelineNotice`): how far it is, with the button that stops it, then what came of it, with the way back. What has changed on an element is a label on it. Both go with the next edit or selection.
- Elements that are put to each other by what is in them, such as recordings by their sound (`SoundSyncer`), leave the picture where it is, as titles and music are placed by it. What fits nowhere stays and is named in the card, and nothing is put anywhere by a guess. What was put together is linked.
- A command with one value that has a usual size, such as how long a still is, does it at once with the last one and lets the card change it: a switch between a few words (`TimelineNoticeChoice`), each of which does the step over. So there is no question before, and still one step to undo.
- What stands still, as at a speed of 0%, has the mark of a pause before its name.

## The library

- A tab stands for what one looks for: elements, effects, transitions, audio, or easings. A search looks through every tab that is shown, and the kind with the best match comes first.
- What has a look of its own is a picture (`LibraryThumbnailRecipes`) that moves under the pointer or the keyboard: an effect and a transition on the frame that the preview shows, an object alone. What is only heard has a drawing, and what needs a file or settings before it does anything has an icon (`LibraryEntryLooks`).
- A new object of the timeline takes a place in one of the categories (`LibraryElementCategories`). What an extension registers has its group as the category.
- A picture can have any color, so a button on it brings a solid ground. It is there only under the pointer or the keyboard, and a state that stays, such as a pin, is a small mark.
- The heading of a category stays at the top while its entries scroll by, and opens a menu of the other categories.
- What is added without a drag goes to where one works: an object to the playhead, an effect on the selected elements, a transition to the end that is nearer the playhead, and an easing on the selected keyframes. The tooltip of the button says where, or why it cannot. What was added is selected, or the element that it went on.
- What the buttons of an entry do is in its menu too, which the menu key and Shift+F10 open. The buttons take no focus, since Tab goes to the entries as a whole.
- An element that takes what is dragged over it, such as an effect, has a line in the accent color around it.

## The file tab

- A tab stands for where files are: in the project, on this device, or in a storage. From 600 px on, a column beside the files has these places and the kinds of media in place of the tabs (`FileBrowserTabView`). A storage that needs an account is there only while the user is signed in (`IFileBrowserStorageProvider.IsAvailable`).
- The project lists its media by kind, whatever folder they are in. Folders are only on the page of this device. While the project has no media, the tab opens on that page, where the first ones come from. It stays on the page that is open when media come or go. In an open folder, a click on the tab of this device goes back to its places.
- A file is a picture with its name, as an entry of the library is, and goes to the playhead in the same ways: its button, a double click, Enter, or its menu. Opening it in another app is in the menu, and a setting gives it the double click and Enter (`EditorConfig.FileDoubleClickAction`).
- Where files are tiles, folders are rows above them, as many beside each other as fit (`FileTileLayout`). In a list, and where there is room for one, they are below each other.
- On the page of this device a click selects a place and a double click opens it, as in a folder. In the column beside the files one click opens it, as the column is there to go from place to place.
- A long name is cut in the middle (`FileNameText`), since names of footage differ at their end.
- The picture of a sound is how loud it is along its length (`SoundBars`). It is an average of short pieces, as the highest values of a finished track are the same from its start to its end.
- A sound is heard before it is used: with the button on its picture, with the space bar, or from its menu. One at a time plays, and not while the scene does. A line goes over its picture, and its button stays as long as it is heard, so that the sound can be stopped wherever the pointer is. It also stops once its file is not listed any more.
- The pointer over the tile of a video goes through its pictures, from the left edge to the right one. In a list the pictures are too small for that.
- What is heard or looked through is closed before its file is moved, renamed, or deleted (`FileBrowserTabViewModel.CloseFilesAsync`), as Windows allows none of that while the file is open.
- The picture and the length of a file are read once it comes into view (`FileSystemItemViewModel.ShowDetails`), and only the last few hundred stay. A folder can hold thousands of videos.
- A deleted file goes to the trash of the system without a question. Only where there is no trash does a dialog ask.
- A file whose name is taken asks with a menu at the pointer: keep both, replace, or do not add. One answer can hold for all files. What is replaced goes to the trash, where there is one.
- The folders for materials and templates in the Beutl home, and those of a package, are shown with a name for people in place of the one on the disk (`FolderNames`).
- The drives are those that the file manager of the system shows, without the ones that only have backups (`MacOSVolumes`).
- What is dropped on a shared media folder or a location is copied there, and on the favorites becomes one of them. Dragging a place moves nothing.
- What the project uses has a check mark, in every listing (`IProjectMediaUse`). Used media from outside the project's folder are listed with its own, and those that are gone with a warning in place of the picture and their name in the color of one. A double click on one of those opens the tab that finds it.
- The other scenes of the project are a kind of media. They go to the playhead as files do, or are dragged to where they are to be, and what is for files only, such as renaming, is not in their menu. The file of a scene can be dropped too, but only one of this project.
- A shared media folder that is not on this computer stays listed, dimmed, with the button that downloads or finds it.

## Interaction

- Count the clicks. A small choice in the middle of an edit is a menu at the pointer, where one click chooses and acts. With only one option, act without asking. A dialog is for several inputs at once, or for an action that cannot be undone.
- A dialog that makes something starts with the settings of what is open where it was asked for, such as the size and the frame rate of the open scene for a new one. Fixed values are for when nothing is open.
- What keeps a long task from starting is told before the button is pressed, above the settings of the task, with how to put it right. Where Beutl can do that itself, the notice has a link for it, as in the export panel (`ExportNoticeViewModel`).
- A value that one needs for a choice, such as how loud the scene is now, is in small text right below the row, with what the choice changes at its right end (`ExportLoudnessViewModel`). It is worked out in the background, and what was there before an edit stays until the new value is known.
- A click on a row of a list of choices applies it, as in the list of dock layouts. A check mark only says what is chosen or done; it is not the button of a row.
- A new action on a property goes into the menu of the button at the end of its field, not into another button beside the input. That button also shows the state of the property: keyframes, an expression, or a link.
- The menu of a thing lists only what can be done with it as it is now, such as the analyses that a sound has, and leaves out the rest. A menu that shows what cannot be used is too long to find anything in.
- What takes long or fills the drive, such as getting a project from another computer, does not begin with a click on its row. A click opens the project where it is, and the item of the menu that copies it says so.
- An item in the menu of a selected element that gives a value, such as a color or a lock, gives it to every element that is selected with it, in one step of the history. Those that cannot take it stay as they are, as a locked element keeps its color but can be unlocked. The check of such an item shows the state of the element that was clicked, or of the first of the others while that one cannot take the value. A click gives the other state to all of them, so they are the same afterwards, and a second click turns them back.
- A menu that pastes something says at the end of each item what that is, in a few words, such as the effects or the first values that are not the default (`ItemDetail`). A native menu has it below the name. A list of the same things, where several can be chosen, shows the choice in the preview at once and takes it back when it closes without its main button (`PasteSettingsFlyout`).
- What is pasted on an element that has its own never piles up: an effect takes the place of the one of its kind, and the others stay (`ElementSettings`). What an element shows, and when, is not a setting.
- What a menu is opened for most often is the nearest to the pointer (`NearestFirstMenuFlyout`). The groups of the menu are in the opposite order when it opens above the pointer.
- Every item of a menu has its name, also Copy and Delete. A row of icons without names saves room, but one has to find out what they stand for.
- An item of a menu that is on or off is named after what it shows, such as **Thumbnails**, and is checked while that is there. It is not named after the change, such as "Disable Thumbnails".
- What is done to a part of a text, such as giving it a reading, is in the menu that the text has while it is edited (`PropertyEditor.TextMenu`), after a separator. It is off while nothing suitable is selected.
- One value that a command still needs, such as that reading, is a field in a small popup below the text. Enter or a click elsewhere applies it, as in any field, and Escape leaves everything as it was.
- A length that belongs to the size of a text, such as its letter and line spacing, is a percentage of that size, so that it looks the same after the size changes.
- The settings of an effect, or of another item in a list, open in place below its heading, not in a window. A field whose value has settings of its own, such as a stroke, opens them in a popup at the field.
- The fields of something that an object can lack, such as the transform of a brush, are there from the start and show its defaults. The first edit adds it, and looking at it changes nothing.
- A number that only some choices of another field use, such as the height of a text's box, has a field while one of them is chosen (`IOptionalEditor`), in the row below that field. The choice gives it a value that suits the scene, in the same step of the history.
- A handle in the preview that changes something else than the scale of an object, such as the length of the lines of a wrapped text, is filled with the accent color and longer than the others.
- What an effect does over time, or between its values, is a chart above its fields, which a drag on it edits too (`DelayAnimationPropertiesEditor`, `CompressorPropertiesEditor`). The chart is left out while the effect does nothing.
- A popup shows what is set often. Its other settings are on a page behind, which the row **Details** at its end opens and Escape leaves first, as in the window of a brush (`BrushEditorFlyoutPresenter`).
- A drag that changes a value by the movement of the pointer hides the pointer (`PointerLockHelper`). Before the drag, the pointer is the arrow, not the hand.
- What has just been pressed or opened stays under the pointer.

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
