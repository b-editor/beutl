using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Beutl.Extensibility;

namespace Beutl.UnitTests.Api.SettingsSync;

// One command with a default shortcut on Windows and Linux, for the settings sync tests of shortcuts.
internal sealed class SettingsSyncTestCommands : ViewExtension
{
    public const string CommandId = "test.settingsSync.command";

    public override IEnumerable<ContextCommandDefinition> ContextCommands =>
        [
            new ContextCommandDefinition(
                CommandId,
                "Synced command",
                null,
                [
                    new ContextCommandKeyGesture("Ctrl+K", OSPlatform.Windows),
                    new ContextCommandKeyGesture("Ctrl+K", OSPlatform.Linux),
                ]
            ),
        ];

    // The slots of a gesture array as keymap.json stores them, read as values: JSON text escapes the "+".
    public static string?[] Gestures(JsonNode? array) =>
        [.. array!.AsArray().Select(gesture => gesture?.GetValue<string>())];
}
