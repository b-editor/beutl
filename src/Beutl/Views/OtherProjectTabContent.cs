using Avalonia.Controls;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.ViewModels.Dock;

namespace Beutl.Views;

// What a tab of a project on another computer shows.
internal sealed class OtherProjectTabContent : ContentControl
{
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is not OtherProjectDockable { Model: { } model } tab)
        {
            Content = null;
            return;
        }

        switch (tab.Part)
        {
            case OtherProjectPart.Agents:
                var agents = new AgentTabView();
                // Another one takes its place when the connection was lost.
                agents.Bind(DataContextProperty, model.Agents);
                agents.Bind(IsVisibleProperty, model.Agents.Select(static shown => shown is not null));
                Content = agents;
                break;
            case OtherProjectPart.Preview:
                Content = new OtherProjectPreview { DataContext = model };
                break;
            case OtherProjectPart.Timeline:
                Content = new TimelineTabView { DataContext = model.Timeline };
                break;
        }
    }
}
