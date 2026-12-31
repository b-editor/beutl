using Beutl.Collections.Pooled;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.Media.Mattes;
using Beutl.Media.Source;
using Beutl.ProjectSystem;

namespace Beutl.Editor;

// A picture of a video, or an image, that an element shows with its background removed. IsBetween is whether it can be made of two frames,
// of which Frame is the nearest one.
internal readonly record struct BackgroundRemovalShot(
    BackgroundMatteSubject Subject, BackgroundRemoval Effect, bool ReducesFlicker, bool IsBetween, int Frame)
{
    // The frames around a frame of a video have a say in its matte where it reduces flicker, so they are wanted as well.
    private const int Around = 2;

    public void AddWanted(ICollection<int> frames)
    {
        // The other of the two is the one before or the one after.
        int around = (ReducesFlicker && !Subject.IsStill ? Around : 0) + (IsBetween ? 1 : 0);
        for (int frame = Math.Max(0, Frame - around); frame <= Frame + around; frame++)
            frames.Add(frame);
    }
}

// The frame of a file that an effect has at a time, as it is decoded, which subjects are picked on. Its size is the one that the
// video or the image is drawn by. The picture is null where it was not asked for again, and is the caller's to dispose.
internal sealed record BackgroundRemovalPicture(BackgroundRemovalShot Shot, PixelSize Size, Bitmap? Picture);

// Finds the frames of files whose mattes a scene needs: those of the videos and images that the effect is on directly, before every
// other effect. Behind another effect, or on anything else, a matte belongs to what is drawn, which is not found here.
internal sealed class BackgroundRemovalFinder(Scene scene, SceneRenderServices services, Rational? frameRate = null)
    : ElementShotFinder<BackgroundRemovalShot>(scene, services, frameRate)
{
    // Whether anything in element, or in a scene that it shows, may remove a background. Only such elements are evaluated.
    public static bool MayShow(Element element) => MayShow(element, null);

    // With scenes, they are given every scene that element shows, also through another one.
    public static bool MayShow(Element element, ISet<Scene>? scenes)
        => ElementContents.MayHave(element, static item => item is BackgroundRemoval { IsEnabled.Value: true }, scenes);

    // The frame that effect has at time, or null where element draws none with it then, or where it cannot be read. The picture is not
    // read again where it is the known one.
    public BackgroundRemovalPicture? FindPicture(
        Element element, MediaTime time, BackgroundRemoval effect, (BackgroundMatteSubject Subject, int Frame)? known,
        CancellationToken cancellationToken = default)
    {
        BackgroundRemovalPicture? picture = null;
        Visit(
            element, time,
            media => Find(media, (shot, source) =>
            {
                if (picture == null && ReferenceEquals(shot.Effect, effect))
                    picture = Read(shot, source, known);
            }),
            cancellationToken);
        return picture;
    }

    protected override void Find(Drawable.Resource media, List<BackgroundRemovalShot> shots) => Find(media, (shot, _) => shots.Add(shot));

    private static BackgroundRemovalPicture? Read(
        BackgroundRemovalShot shot, EngineObject.Resource resource, (BackgroundMatteSubject Subject, int Frame)? known)
    {
        bool isKnown = known is { } last && last.Frame == shot.Frame && last.Subject.Path == shot.Subject.Path
            && last.Subject.Deinterlace == shot.Subject.Deinterlace;
        switch (resource)
        {
            case SourceVideo.Resource { Source: { } video }:
                if (isKnown)
                    return new BackgroundRemovalPicture(shot, video.LogicalFrameSize, null);
                if (!video.Read(shot.Frame, out Ref<Bitmap>? read))
                    return null;
                using (read)
                    return new BackgroundRemovalPicture(shot, video.LogicalFrameSize, read.Value.Clone());

            case SourceImage.Resource { Source: { Bitmap: { } bitmap } image }:
                return new BackgroundRemovalPicture(shot, image.FrameSize, isKnown ? null : bitmap.Clone());

            default:
                return null;
        }
    }

    private static void Find(Drawable.Resource media, Action<BackgroundRemovalShot, EngineObject.Resource> found)
    {
        switch (media)
        {
            case SourceVideo.Resource { Source: { IsOffline: false, IsDisposed: false } video } clip
                when video.GetOriginal() is VideoSource { HasUri: true, Uri: { IsFile: true } uri }
                     && FindFirst(clip.FilterEffect) is { } removal:
                Add(
                    found, clip, removal,
                    new BackgroundMatteSubject(
                        uri.LocalPath, video.LoadedDeinterlace, false, removal.ProjectFolder, removal.Accuracy, removal.KeptPicks,
                        removal.PaintedStrokes),
                    video.GetFrameIndex(clip.SourcePosition), clip.GetInterpolation() != null);
                break;

            // An SVG is drawn again at every size, so it has no pixels that a matte could belong to.
            case SourceImage.Resource { Source: { IsOffline: false, Picture: null } image } picture
                when image.GetOriginal() is ImageSource { HasUri: true, Uri: { IsFile: true } uri }
                     && FindFirst(picture.FilterEffect) is { } removal:
                Add(
                    found, picture, removal,
                    new BackgroundMatteSubject(
                        uri.LocalPath, default, true, removal.ProjectFolder, removal.Accuracy, removal.KeptPicks, removal.PaintedStrokes),
                    0, isBetween: false);
                break;
        }
    }

    private static void Add(
        Action<BackgroundRemovalShot, EngineObject.Resource> found, EngineObject.Resource resource, BackgroundRemoval.Resource removal,
        BackgroundMatteSubject subject, int frame, bool isBetween)
    {
        if (removal.GetOriginal() is BackgroundRemoval effect && frame >= 0)
            found(new BackgroundRemovalShot(subject, effect, removal.ReduceFlicker, isBetween, frame), resource);
    }

    // Whether a click on the preview can pick subjects for effect: it is on a video or an image, before every other effect. An effect
    // that is switched off counts where it would be once it is switched on.
    public static bool CanPick(BackgroundRemoval effect)
    {
        FilterEffect? chain = effect.FindHierarchicalParent<Drawable>() switch
        {
            SourceVideo video => video.FilterEffect.Value,
            SourceImage image => image.FilterEffect.Value,
            _ => null,
        };
        return ReferenceEquals(First(chain, effect), effect);
    }

    // Whether effect is switched on, and every group of effects around it.
    public static bool IsOn(BackgroundRemoval effect)
    {
        for (IHierarchical? item = effect; item is FilterEffect filter; item = item.HierarchicalParent)
        {
            if (!filter.IsEnabled.Value)
                return false;
        }

        return true;
    }

    // The first effect of the chain that changes the picture, where sought and the groups around it count as switched on.
    private static FilterEffect? First(FilterEffect? chain, BackgroundRemoval sought)
    {
        if (chain is FilterEffectGroup group)
        {
            FilterEffect? first = group.Children.Select(child => First(child, sought)).FirstOrDefault(static child => child != null);
            return group.IsEnabled.Value || ReferenceEquals(first, sought) ? first : null;
        }

        return ReferenceEquals(chain, sought) || chain?.IsEnabled.Value == true ? chain : null;
    }

    // The removal that the picture of the file reaches before any other effect changes it, or null where there is none.
    private static BackgroundRemoval.Resource? FindFirst(FilterEffect.Resource? effect)
    {
        TryFindFirst(effect, out BackgroundRemoval.Resource? removal);
        return removal;
    }

    // False where effect leaves the picture as it is, so that the next one gets it.
    private static bool TryFindFirst(FilterEffect.Resource? effect, out BackgroundRemoval.Resource? removal)
    {
        removal = null;
        if (effect is not { IsEnabled: true })
            return false;

        if (effect is FilterEffectGroup.Resource group)
        {
            foreach (FilterEffect.Resource child in group.Children)
            {
                if (TryFindFirst(child, out removal))
                    return true;
            }

            return false;
        }

        removal = effect as BackgroundRemoval.Resource;
        return true;
    }
}
