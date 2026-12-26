using System.Runtime.InteropServices;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Beutl.Api.Services;

namespace Beutl.HeadlessUITests;

// Redo has the same default keys in the main window and in the graph editor, so a key that redoes in
// one place redoes in the other too: Ctrl+Y and Ctrl+Shift+Z on Windows and Linux, Cmd+Shift+Z on macOS.
[TestFixture, NonParallelizable]
public sealed class RedoShortcutTests
{
    [AvaloniaTest]
    [TestCase("main.redo")]
    [TestCase("graphEditor.redo")]
    public void Redo_has_the_same_default_keys_everywhere(string commandId)
    {
        ContextCommandEntry entry = TestShell
            .MainViewModel.ContextCommandManager.GetDefinitions()
            .Single(e => e.Definition.Id == commandId);

        Assert.Multiple(() =>
        {
            foreach (OSPlatform platform in new[] { OSPlatform.Windows, OSPlatform.Linux })
            {
                KeyGesture[] gestures = DefaultGestures(entry, platform);
                Assert.That(
                    gestures,
                    Does.Contain(new KeyGesture(Key.Y, KeyModifiers.Control)),
                    $"{commandId} on {platform}"
                );
                Assert.That(
                    gestures,
                    Does.Contain(new KeyGesture(Key.Z, KeyModifiers.Control | KeyModifiers.Shift)),
                    $"{commandId} on {platform}"
                );
            }

            Assert.That(
                DefaultGestures(entry, OSPlatform.OSX),
                Does.Contain(new KeyGesture(Key.Z, KeyModifiers.Meta | KeyModifiers.Shift)),
                $"{commandId} on macOS"
            );
        });
    }

    private static KeyGesture[] DefaultGestures(ContextCommandEntry entry, OSPlatform platform) =>
        [
            .. (entry.Definition.KeyGestures ?? [])
                .Where(gesture => gesture.Platform == platform && gesture.KeyGesture is not null)
                .Select(gesture => KeyGesture.Parse(gesture.KeyGesture!)),
        ];
}
