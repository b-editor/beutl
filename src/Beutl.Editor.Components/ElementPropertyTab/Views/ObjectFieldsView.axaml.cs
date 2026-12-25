using Avalonia.Controls;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.Views;

namespace Beutl.Editor.Components.ElementPropertyTab.Views;

// The sections that the element panel shows of one object.
public sealed partial class ObjectFieldsView : UserControl
{
    private FallbackObjectView? _fallback;

    public ObjectFieldsView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_fallback is not null)
        {
            root.Children.Remove(_fallback);
            _fallback = null;
        }

        // An object that could not be loaded says so above what is known of it.
        if (DataContext is ObjectFieldsViewModel { Owner: { IsFallback.Value: true } owner })
        {
            _fallback = new FallbackObjectView { DataContext = owner };
            root.Children.Insert(root.Children.IndexOf(sections), _fallback);
        }
    }
}
