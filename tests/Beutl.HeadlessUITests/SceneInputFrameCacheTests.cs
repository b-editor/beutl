using Avalonia.Headless.NUnit;
using Beutl.Animation;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class SceneInputFrameCacheTests
{
    [AvaloniaTest]
    public async Task Editing_an_input_drops_the_frames_of_every_element_but_renaming_it_does_not()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("frame-cache-scene-input");
        FrameCacheManager cache = editor.FrameCacheManager.Value;
        bool enabled = cache.IsEnabled;
        Rational rate = editor.Player.GetFrameRate();
        int firstFrame = (int)MediaTime.FromSeconds(1).ToFrame(rate, MidpointRounding.AwayFromZero);
        MediaTime pastEnd = editor.Scene.Start.Value + editor.Scene.Duration.Value + MediaTime.FromSeconds(2);
        await TestShell.AddElementAsync(editor, () => new RectShape(), pastEnd, MediaTime.FromSeconds(2));
        int lastFrame = (int)(pastEnd + MediaTime.FromSeconds(1)).ToFrame(rate, MidpointRounding.AwayFromZero);
        var holder = new RectShape { Width = { Value = 10 } };
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = 10 },
        });
        holder.Width.SetKeyFrameAnimation(animation);
        var input = new SceneInput { Name = { Value = "Width" } };
        input.PropertyNames.Add(nameof(RectShape.Width));
        input.Holder.Value = holder;
        editor.Scene.Inputs.Add(input);
        editor.HistoryManager.Commit("Add input");
        cache.IsEnabled = true;
        try
        {
            Add(cache, firstFrame);
            Add(cache, lastFrame);
            holder.Width.Value = 20;
            editor.HistoryManager.Commit("Change input value");
            Assert.Multiple(() =>
            {
                Assert.That(Contains(cache, firstFrame), Is.False);
                Assert.That(Contains(cache, lastFrame), Is.False);
            });

            Add(cache, firstFrame);
            Add(cache, lastFrame);
            input.Name.Value = "Renamed";
            editor.HistoryManager.Commit("Rename input");
            Assert.Multiple(() =>
            {
                Assert.That(Contains(cache, firstFrame), Is.True);
                Assert.That(Contains(cache, lastFrame), Is.True);
            });

            ((KeyFrame<float>)animation.KeyFrames[0]).Value.Value = 30;
            editor.HistoryManager.Commit("Change input keyframe");
            Assert.Multiple(() =>
            {
                Assert.That(Contains(cache, firstFrame), Is.False);
                Assert.That(Contains(cache, lastFrame), Is.False);
            });

            Add(cache, firstFrame);
            editor.Scene.Inputs.Remove(input);
            editor.HistoryManager.Commit("Remove input");
            Assert.That(Contains(cache, firstFrame), Is.False);
        }
        finally
        {
            cache.Clear();
            cache.IsEnabled = enabled;
        }
    }

    private static void Add(FrameCacheManager cache, int frame)
    {
        using Ref<Bitmap> bitmap = Ref<Bitmap>.Create(new Bitmap(16, 16));
        cache.Add(frame, bitmap);
    }

    private static bool Contains(FrameCacheManager cache, int frame)
    {
        if (!cache.TryGet(frame, out Ref<Bitmap>? cached))
        {
            return false;
        }

        cached.Dispose();
        return true;
    }
}
