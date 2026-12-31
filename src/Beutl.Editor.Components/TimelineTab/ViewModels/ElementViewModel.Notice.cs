using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.Editor.Components.TimelineTab.ViewModels;

public sealed partial class ElementViewModel
{
    // What the notice of the timeline says of this element.
    internal ReadOnlyReactivePropertySlim<string?> NoticeLabel { get; private set; } = null!;

    private void InitializeNoticeLabel()
        => NoticeLabel = Timeline.Notice
            .Select(notice => notice?.Labels?.GetValueOrDefault(Model))
            .ToReadOnlyReactivePropertySlim()
            .AddTo(_disposables);
}
