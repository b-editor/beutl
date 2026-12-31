using Avalonia;
using Beutl.Editor.Services;
using Beutl.Services;
using Beutl.Testing.Headless;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.HeadlessUITests;

// Shared global-state reset for tests that open editor tabs. Must run on the Avalonia UI thread
// (awaited at the start of each [AvaloniaTest] body), where touching ProjectService / EditorService /
// BeutlApplication is safe; NUnit [SetUp]/[TearDown] run off that thread.
internal static class TestReset
{
    public static async Task ResetShellAsync()
    {
        // Editor tabs are process-global and persist across tests. Their tool tabs (e.g. the file
        // browser) hold live FileSystemWatchers on BEUTL_HOME; left open, a watcher from a prior
        // test fires into a disposed view model when a later test writes under BEUTL_HOME. Dispose
        // the tabs so those watchers are torn down.
        await DisposeOpenEditorTabsAsync();

        // Every loaded session goes, the ones in the background too, so each test starts with none.
        await TestShell.Project.CloseAllProjectsAsync();

        // What one test copied would be offered in the menus of the next.
        ((TestApp)Application.Current!).Services.GetRequiredService<CopiedElement>().Clear();
        HeadlessTestHelpers.Settle();
    }

    // Awaited rather than blocked: tab disposal pauses the player, which awaits the playback task;
    // blocking the UI thread on it would deadlock against playback callbacks posted to the dispatcher.
    private static async Task DisposeOpenEditorTabsAsync()
    {
        TestShell.Editor.SelectedTabItem.Value = null;
        foreach (EditorTabItem tab in TestShell.Editor.TabItems.ToArray())
        {
            // Test teardown discards synthetic edits; persistence is asserted by each test itself.
            await TestShell.Editor.CloseTabItem(tab, saveChanges: false);
        }

        // So are the tabs of sessions in the background, which closing them would otherwise save. One that fails to
        // dispose must not leak the rest into the next test.
        Exception? firstFailure = null;
        foreach (EditorTabItem tab in TestShell.Editor.TakeAllInactiveTabs())
        {
            try
            {
                await tab.DisposeAsync();
            }
            catch (Exception ex)
            {
                firstFailure ??= ex;
            }
        }

        if (firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();

        HeadlessTestHelpers.Settle();
    }
}
