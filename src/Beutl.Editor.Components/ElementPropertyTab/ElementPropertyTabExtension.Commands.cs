using System.Text.RegularExpressions;
using Beutl.Editor.Components.Helpers;
using Beutl.Media;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.ElementPropertyTab;

// Changes one setting of the scene at a time from the palette, without the panel that has them all.
public sealed partial class ElementPropertyTabExtension
{
    public override IEnumerable<ContextCommandDefinition> ContextCommands =>
    [
        Command("sceneSettings.changeSceneSize", Strings.ChangeSceneSize, ChangeSizeAsync),
        Command("sceneSettings.changeSceneStart", Strings.ChangeSceneStart, ChangeStartAsync),
        Command("sceneSettings.changeSceneDuration", Strings.ChangeSceneDuration, ChangeDurationAsync),
    ];

    private static ContextCommandDefinition Command(
        string id, string displayName, Func<IEditorContext, Scene, IContextCommandInteraction, Task> execute)
        => new(id, displayName, "", [])
        {
            Scope = ContextCommandScope.Extension,
            CanExecute = execution => execution.EditorContext?.GetService<Scene>() is not null,
            ExecuteAsync = execution => execution is { Interaction: { } interaction, EditorContext: { } editorContext }
                && editorContext.GetService<Scene>() is { } scene
                    ? execute(editorContext, scene, interaction)
                    : Task.CompletedTask
        };

    private static async Task ChangeSizeAsync(IEditorContext editorContext, Scene scene, IContextCommandInteraction interaction)
    {
        string? input = await interaction.ShowInputAsync(new ContextCommandInputOptions
        {
            Placeholder = "1920x1080",
            Value = $"{scene.FrameSize.Value.Width}x{scene.FrameSize.Value.Height}",
            Validate = value => TryParseSize(value, out _) ? null : Strings.CommandPalette_SceneSizeInvalid
        });
        if (input is not null && TryParseSize(input, out PixelSize size))
            await SceneSettingsEdits.ApplyAsync(editorContext, scene, settings => settings with { FrameSize = size }, interaction.CancellationToken);
    }

    private static async Task ChangeStartAsync(IEditorContext editorContext, Scene scene, IContextCommandInteraction interaction)
    {
        MediaTime shown = scene.Start.Value;
        string? input = await interaction.ShowInputAsync(new ContextCommandInputOptions
        {
            Placeholder = Strings.CommandPalette_TimeSpanHint,
            Value = TimeText.Format(shown),
            Validate = value => ValidateTime(value, allowsZero: true)
        });
        if (input is not null
            && TimeText.TryParseStart(input, shown, scene.GetFrameRate(), out MediaTime start))
            await SceneSettingsEdits.ApplyAsync(editorContext, scene, settings => settings with { Start = start }, interaction.CancellationToken);
    }

    private static async Task ChangeDurationAsync(IEditorContext editorContext, Scene scene, IContextCommandInteraction interaction)
    {
        MediaTime shown = scene.Duration.Value;
        string? input = await interaction.ShowInputAsync(new ContextCommandInputOptions
        {
            Placeholder = Strings.CommandPalette_TimeSpanHint,
            Value = TimeText.Format(shown),
            Validate = value => ValidateTime(value, allowsZero: false)
        });
        // A time under two ticks snaps to frame zero, which is no duration.
        if (input is not null
            && TimeText.TryParse(input, shown, scene.GetFrameRate(), out MediaTime duration)
            && duration > MediaTime.Zero)
            await SceneSettingsEdits.ApplyAsync(editorContext, scene, settings => settings with { Duration = duration }, interaction.CancellationToken);
    }

    // Accepts "1920x1080" as well as "1920 x 1080", "1920×1080" and "1920,1080".
    internal static bool TryParseSize(string value, out PixelSize size)
    {
        Match match = SizeRegex().Match(value);
        if (match.Success
            && int.TryParse(match.Groups[1].ValueSpan, out int width) && width > 0
            && int.TryParse(match.Groups[2].ValueSpan, out int height) && height > 0)
        {
            size = new PixelSize(width, height);
            return true;
        }

        size = default;
        return false;
    }

    private static string? ValidateTime(string value, bool allowsZero)
    {
        if (!TimeText.TryParse(value, out MediaTime time)) return MessageStrings.InvalidString;
        if (time < MediaTime.Zero && allowsZero) return MessageStrings.ValueLessThanZero;
        return time <= MediaTime.Zero && !allowsZero ? MessageStrings.ValueLessThanOrEqualToZero : null;
    }

    [GeneratedRegex(@"^\s*(\d+)\s*[xX×,]\s*(\d+)\s*$")]
    private static partial Regex SizeRegex();
}
