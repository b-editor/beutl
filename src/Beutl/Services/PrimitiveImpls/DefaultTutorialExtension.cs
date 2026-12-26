using Beutl.Services.Tutorials;

namespace Beutl.Services.PrimitiveImpls;

public class DefaultTutorialExtension : TutorialExtension
{
    private readonly ITutorialService _tutorials;
    private readonly TutorialWindow _window;

    // The tutorials act in the window that tutorials runs them in.
    public DefaultTutorialExtension(ITutorialService tutorials)
    {
        ArgumentNullException.ThrowIfNull(tutorials);

        _tutorials = tutorials;
        _window = new TutorialWindow(() =>
            (tutorials as TutorialServiceHandler)?.Window is { } window
                ? (window.EditorService, window.ProjectService)
                : null
        );
    }

    public override IReadOnlyList<TutorialDefinition> GetTutorials()
    {
        return
        [
            WelcomeTutorial.Create(),
            TimelineBasicsTutorial.Create(_tutorials, _window),
            AnimationEditTutorial.Create(_tutorials, _window),
        ];
    }
}
