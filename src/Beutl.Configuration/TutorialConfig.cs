using System.ComponentModel;

using Beutl.Collections;
using Beutl.Serialization;

namespace Beutl.Configuration;

// A tutorial finished on one machine is not offered again on another.
[DroppedMembers("ShowTutorialsOnStartup")]
[SyncScope(SettingSyncScope.Shared)]
public sealed partial class TutorialConfig : ConfigurationBase
{
    public TutorialConfig()
    {
        ScanProperties<TutorialConfig>();
    }

    public IProperty<CoreList<string>> CompletedTutorialIds { get; } = Property.CreateValue<CoreList<string>>([]);

    public void MarkCompleted(string tutorialId)
    {
        if (!CompletedTutorialIds.Value.Contains(tutorialId))
        {
            CompletedTutorialIds.Value.Add(tutorialId);
            OnChanged();
        }
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs args)
    {
        base.OnPropertyChanged(args);
        if (args.PropertyName is not (nameof(Id) or nameof(Name)))
        {
            OnChanged();
        }
    }
}
