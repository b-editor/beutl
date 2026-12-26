using Avalonia;
using Avalonia.Controls.Primitives;
using Beutl.Controls;
using FluentAvalonia.UI.Controls;

namespace Beutl.Editor.Components.PropertyEditors.Views;

// The parts of an editor whose value can be a presenter: the expanded content is built on the first expansion, and
// the reference editor when the value first becomes a presenter, which hides the content while it lasts.
internal sealed class LazyPresenterEditorParts
{
    private readonly ToggleButton _toggle;
    private readonly Visual _content;
    private readonly Action _buildContent;
    private readonly Action _buildReference;
    private bool _contentCreated;
    private bool _referenceCreated;
    private IDisposable? _presenterSubscription;

    public LazyPresenterEditorParts(
        ToggleButton toggle,
        Visual content,
        Func<bool> canShow,
        Action buildContent,
        Action buildReference
    )
    {
        _toggle = toggle;
        _content = content;
        _buildContent = buildContent;
        _buildReference = buildReference;
        toggle.GetObservable(ToggleButton.IsCheckedProperty).Where(v => v == true).Subscribe(_ => EnsureContent());
        ExpandTransitionHelper.Attach(toggle, content, canShow: canShow);
    }

    // Fills a menu when it first opens rather than when its editor is created.
    public static void PopulateOnFirstOpening(FAMenuFlyout flyout, Action populate)
    {
        bool populated = false;
        flyout.Opening += (_, _) =>
        {
            if (populated)
                return;
            populated = true;
            populate();
        };
    }

    public void EnsureContent()
    {
        if (_contentCreated)
            return;
        _contentCreated = true;
        _buildContent();
    }

    // Follows the IsPresenter of the editor's view model, or nothing while the data context is not one.
    public void Follow(IObservable<bool>? isPresenter)
    {
        _presenterSubscription?.Dispose();
        _presenterSubscription = null;
        if (isPresenter != null)
        {
            _presenterSubscription = isPresenter.Subscribe(presenter =>
            {
                if (presenter)
                {
                    EnsureReference();
                    UiMotion.Cancel(_content);
                    _content.Opacity = 1;
                    _content.IsVisible = false;
                }
                else if (_toggle.IsChecked == true)
                {
                    EnsureContent();
                    UiMotion.Cancel(_content);
                    _content.Opacity = 1;
                    _content.IsVisible = true;
                }
            });
        }
    }

    private void EnsureReference()
    {
        if (_referenceCreated)
            return;
        _referenceCreated = true;
        _buildReference();
    }
}
