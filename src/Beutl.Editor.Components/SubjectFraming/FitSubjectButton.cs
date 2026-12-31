using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Beutl.Editor.Components.Helpers;
using FluentAvalonia.UI.Controls;
using FluentIcons.Avalonia.Fluent;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.SubjectFraming;

// Asks how the picture is to follow the people in it, and starts.
internal sealed class FitSubjectButton : Button
{
    public FitSubjectButton()
    {
        this[!ThemeProperty] = new DynamicResourceExtension("PropertyActionButton");
        AutomationProperties.SetName(this, Strings.FitSubject);
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                new FluentIcon { FontSize = 16, Icon = Icon.PersonCircle },
                new TextBlock { Text = Strings.FitSubject, VerticalAlignment = VerticalAlignment.Center },
                new FluentIcon { FontSize = 12, Icon = Icon.ChevronDown, VerticalAlignment = VerticalAlignment.Center },
            },
        };
    }

    protected override Type StyleKeyOverride => typeof(Button);

    // The menu that was opened last, for tests.
    internal FAMenuFlyout? Menu { get; private set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DataContextProperty)
            this[!IsVisibleProperty] = (DataContext as FitSubjectViewModel)?.IsShown.ToBinding() ?? Observable.Return(false).ToBinding();
    }

    protected override void OnClick()
    {
        base.OnClick();
        Open();
    }

    internal void Open()
    {
        if (DataContext is not FitSubjectViewModel viewModel) return;

        var menu = new FAMenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        Add(FramingWay.WhenNeeded, Strings.FitSubject_WhenNeeded, Strings.FitSubject_WhenNeeded_Description);
        Add(FramingWay.Always, Strings.FitSubject_Always, Strings.FitSubject_Always_Description);
        Add(FramingWay.Fixed, Strings.FitSubject_Fixed, Strings.FitSubject_Fixed_Description);
        if (viewModel.CanPickPerson)
        {
            var item = new FAMenuFlyoutItem { Text = Strings.FitSubject_PickOther, Tag = "PickPerson" };
            UsageTracking.SetFeature(item, "PropertyPanel.FitSubjectPickPerson");
            item.Click += (_, _) => viewModel.PickPerson();
            menu.Items.Add(new FAMenuFlyoutSeparator());
            menu.Items.Add(item);
        }

        Menu = menu;
        menu.ShowAt(this);

        void Add(FramingWay way, string text, string description)
        {
            var item = new FAMenuFlyoutItem { Text = text, Tag = way };
            ToolTip.SetTip(item, description);
            UsageTracking.SetFeature(item, $"PropertyPanel.FitSubject{way}");
            item.Click += (_, _) => viewModel.Start(way);
            menu.Items.Add(item);
        }
    }
}
