using Beutl.Audio;
using Beutl.Graphics;
using Beutl.ProjectSystem;

namespace Beutl.Editor.Html;

// A video of a composition has one start and one length in the file, for its picture and for its sound. Where only the picture is trimmed or split, or only
// the sound is moved or trimmed, the two are not at one time any longer, and the file gives the sound a clip of its own for as long (#6523).
internal sealed partial class HtmlCompositionSync
{
    /// <summary>A sound that got a clip of its own in the file, the element that it is, and the picture that it was the sound of.</summary>
    private sealed record SoundSetApart(Element Element, Element Picture, HtmlSoundApart Text);

    // Gives the sounds clips of their own that are not where their pictures are after the edits. Returns the text with the clips, which nothing is written of
    // yet, and the sounds, whose elements stand for the new clips already.
    private (string Text, SoundSetApart[] Sounds) SetSoundsApart(Placement placement, string text, KeyValuePair<DirtyKey, DirtyKinds>[] touched)
    {
        if (!touched.Any(edit => (edit.Value & DirtyKinds.Timing) != 0))
        {
            return (text, []);
        }

        HtmlCompositionPlan plan = HtmlCompositionPlanner.Plan(placement.Path, text, GetMediaLength);
        List<HtmlCompositionElements.TiedElement> tied = InOrderOfFollowing(placement, plan, HtmlCompositionElements.Find(_scene, placement.Path));
        var sounds = new List<SoundSetApart>();
        foreach (IGrouping<string, (HtmlPlannedElement Item, Element? Element)> clip in Match(plan, tied)
                     .Where(match => match.Item.Clip is { Kind: HtmlClipKind.Video, HasAudio: true })
                     .ToLookup(match => match.Item.ClipId, StringComparer.Ordinal))
        {
            (_, Element? picture) = clip.FirstOrDefault(match => match.Item.Role == HtmlElementRole.Clip);
            (HtmlPlannedElement? planned, Element? sound) = clip.FirstOrDefault(match => match.Item.Role == HtmlElementRole.Audio);
            if (picture is null || sound is null || planned is null
                // The sound goes along where its picture is only moved.
                || !(IsTouched(sound, DirtyKinds.Timing) ? !IsTouched(picture, DirtyKinds.Timing) : IsTouched(picture, DirtyKinds.Length))
                || HasSameTime(picture, sound)
                || IsAtAnotherSpeed(picture, sound, planned.Clip!)
                || HtmlCompositionWriter.SetSoundApart(text, clip.Key) is not { } apart)
            {
                continue;
            }

            text = apart.Text;
            sounds.Add(new SoundSetApart(sound, picture, apart.Sound));
        }

        if (sounds.Count > 0)
        {
            TieSounds(placement, sounds, isApart: true);
            // The elements of the new clips are where the file puts them.
            HtmlCompositionPlan planApart = HtmlCompositionPlanner.Plan(placement.Path, text, GetMediaLength);
            foreach (HtmlPlannedElement item in planApart.Elements.Where(item => sounds.Any(sound => sound.Text.SoundId == item.ClipId)))
            {
                placement.Raw[item.ClipId] = ToRaw(item);
            }
        }

        return (text, [.. sounds]);

        bool IsTouched(Element element, DirtyKinds kinds)
            => touched.Any(edit => ReferenceEquals(edit.Key.Owner, element) && (edit.Value & kinds) != 0);

        // A picture and its sound go at one speed, and the one that was not given another follows.
        static bool IsAtAnotherSpeed(Element picture, Element sound, HtmlClipInfo clip)
        {
            double speed = HtmlMediaDefaults.Rate(clip.PlaybackRate) * 100;
            return picture.Objects.OfType<SourceVideo>().Any(video => Math.Abs(video.Speed.Value - speed) > 0.001)
                || sound.Objects.OfType<Sound>().Any(heard => Math.Abs(heard.Speed.Value - speed) > 0.001);
        }
    }

    // A sound that is as long as its picture again, and plays the same, needs no clip of its own, as after undo. One whose clip somebody has changed in the
    // file keeps it, and so does one whose video has another picture now.
    private (WrittenEdits Written, SoundSetApart[] Sounds) PutSoundsBack(Placement placement, WrittenEdits written)
    {
        var sounds = new List<SoundSetApart>();
        foreach (SoundSetApart sound in placement.SoundsApart)
        {
            if (_scene.Children.Contains(sound.Element)
                && HtmlCompositionElements.FindTie(sound.Element)?.ClipId.Value == sound.Text.SoundId
                && written.Following.FirstOrDefault(t => t.ClipId == sound.Text.ClipId && IsPicture(t)) is { Element: var picture }
                && ReferenceEquals(picture, sound.Picture)
                && HasSameTime(picture, sound.Element)
                && picture.Objects.OfType<SourceVideo>().FirstOrDefault() is { } seen
                && sound.Element.Objects.OfType<Sound>().FirstOrDefault() is { } heard
                && SameTime(heard.OffsetPosition.Value, seen.OffsetPosition.Value)
                && Math.Abs(heard.Speed.Value - seen.Speed.Value) < 0.001f
                && HtmlCompositionWriter.PutSoundBack(written.Text, sound.Text) is { } together)
            {
                written = written with { Text = together };
                sounds.Add(sound);
            }
        }

        TieSounds(placement, sounds, isApart: false);
        return (written, [.. sounds]);
    }

    private static bool HasSameTime(Element picture, Element sound)
        => SameTime(sound.Start.Value, picture.Start.Value) && SameTime(sound.Length.Value, picture.Length.Value);

    // Copies and other pieces of the sound go with it. What follows from an edit is no step of the history.
    private void TieSounds(Placement placement, IReadOnlyCollection<SoundSetApart> sounds, bool isApart)
    {
        using (HistoryReplay.Enter())
        {
            foreach (SoundSetApart sound in sounds)
            {
                (string from, string to) = isApart ? (sound.Text.ClipId, sound.Text.SoundId) : (sound.Text.SoundId, sound.Text.ClipId);
                TieSounds(HtmlCompositionElements.Find(_scene, placement.Path), from, to);
            }
        }
    }

    private void TieSounds(List<HtmlCompositionElements.TiedElement> tied, string from, string to)
    {
        using (Suppress())
        {
            foreach (HtmlCompositionElements.TiedElement sound in tied.Where(t => t.Content == HtmlElementContent.Sound && t.ClipId == from))
            {
                sound.Tie.ClipId.Value = to;
                if (_followers.TryGetValue((from, sound.Element.Id.Value), out Follower? follower))
                {
                    _followers.TryAdd((to, sound.Element.Id.Value), new Follower(follower.Order));
                }
            }
        }
    }

    // The file can give a sound a clip of its own, or back to its video, without the scene: it was written elsewhere, or one of the two is older than the
    // other. The elements go on being that sound, with all that a person has made of them.
    private void TieSoundsToFile(HtmlCompositionPlan plan)
    {
        List<HtmlCompositionElements.TiedElement> tied = HtmlCompositionElements.Find(_scene, plan.Path);
        foreach (string id in tied.Where(t => t.Content == HtmlElementContent.Sound && !plan.Elements.Any(item => Fits(t, item))).Select(t => t.ClipId).ToHashSet())
        {
            HtmlPlannedElement? item = plan.Elements.FirstOrDefault(item =>
                item.ClipId != id
                && PartOf(item) == PartOf(item.ClipId, sound: true)
                && (HtmlCompositionWriter.IsSoundOf(item.ClipId, id) || HtmlCompositionWriter.IsSoundOf(id, item.ClipId))
                && !tied.Any(t => t.Content == HtmlElementContent.Sound && t.ClipId == item.ClipId)
                && !_scene.SourceParts.Contains(plan.Path, PartOf(item)));
            if (item is not null)
            {
                TieSounds(tied, id, item.ClipId);
            }
        }
    }

    // What was done to the elements, with the sounds by the clips of their own. Such a clip is made as its video, and the sound can be somewhere else
    // since before this.
    private static KeyValuePair<DirtyKey, DirtyKinds>[] WithSoundsApart(KeyValuePair<DirtyKey, DirtyKinds>[] touched, SoundSetApart[] sounds)
        =>
        [
            .. touched.Where(edit => !sounds.Any(sound => ReferenceEquals(sound.Element, edit.Key.Owner))),
            .. sounds.Select(sound => KeyValuePair.Create(
                new DirtyKey(sound.Text.SoundId, sound.Element), DirtyKinds.Timing | DirtyKinds.Media | DirtyKinds.Part)),
        ];
}
