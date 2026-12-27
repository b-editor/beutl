using Beutl.Editor.Html;

namespace Beutl.UnitTests.Editor.Html;

/// <summary>Where the clips of a composition go among the elements that a person has put around them.</summary>
[TestFixture]
public sealed class HtmlLayerRoomTests
{
    // A clip that stays on its layer. The number of a clip is its place in the document.
    private static HtmlClipMove On(int layer, int clip, double start = 0, double end = 10)
        => new(new HtmlClipLayerInput($"clip {clip}", start, end, null, clip, null), IsSound: false, layer, layer, Stays: true);

    // A clip that goes to another layer, or is new.
    private static HtmlClipMove To(int layer, int clip, int? from = null, double start = 0, double end = 10, bool sound = false)
        => new(new HtmlClipLayerInput($"clip {clip}", start, end, null, clip, null), sound, from, layer, Stays: false);

    private static HtmlClipNeighbor Other(int layer, double start = 0, double end = 10, bool sound = false) => new(start, end, layer, sound);

    private static HtmlLayerRoom Make(
        HtmlClipMove[] clips, HtmlClipNeighbor[] others, HtmlClipNeighbor[]? leaving = null, int[]? taken = null, int[]? locked = null, int[]? held = null, int pageLayer = 0)
        => HtmlLayerRoom.Make(
            clips, leaving ?? [], others, taken ?? [], new HashSet<int>(locked ?? []), new HashSet<int>([.. locked ?? [], .. held ?? []]), pageLayer);

    private static string Describe(HtmlLayerRoom room)
        => string.Join(", ", room.Clips.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key} on {entry.Value}")
            .Concat(room.Shifts.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key} to {entry.Value}"))
            .Concat(room.Blocked.Order().Select(key => $"{key} blocked")));

    [Test]
    public void A_retimed_picture_keeps_its_side_of_the_page()
    {
        Assert.That(Describe(Make([To(1, 0, 1)], [Other(2), Other(3)], pageLayer: 3)), Is.EqualTo("clip 0 on 1"));
        Assert.That(Describe(Make([To(9, 0, 1)], [Other(3)], pageLayer: 3)), Is.EqualTo("clip 0 on 2"));
        Assert.That(Describe(Make([To(0, 0, 0)], [Other(3)], pageLayer: 3)), Is.EqualTo("clip 0 on 0"));
        Assert.That(Describe(Make([To(0, 0, 0)], [Other(0), Other(3)], pageLayer: 3)), Is.EqualTo("clip 0 on 0, 0 to 1"));
        Assert.That(Describe(Make([To(0, 0, 3)], [Other(3)], pageLayer: 3)), Is.EqualTo("clip 0 on 4"));
    }

    [Test]
    public void Pictures_make_room_below_the_page_before_new_and_higher_pictures_take_their_layers()
    {
        HtmlClipNeighbor[] others = [Other(0, end: 1), Other(1), Other(2), Other(3)];
        HtmlClipMove[] clips = [To(0, 0, 0), To(1, 1), To(2, 2, 5, start: 1)];
        Assert.That(Describe(Make(clips, others, pageLayer: 3)),
            Is.EqualTo("clip 0 on 0, clip 1 on 5, clip 2 on 6, 0 to 1, 1 to 2, 2 to 3, 3 to 4"));
        Assert.That(Describe(Make([clips[0]], others, held: [3], pageLayer: 3)), Is.EqualTo("clip 0 blocked"));
    }

    [TestCase(1)]
    [TestCase(0.9995)]
    public void Pictures_touching_at_an_edge_can_share_layer_zero(double start)
    {
        Assert.That(Describe(Make([To(0, 0, 0, start)], [Other(0, end: 1), Other(3)], pageLayer: 3)), Is.EqualTo("clip 0 on 0"));
    }

    [Test]
    public void Sounds_take_free_layers_and_overlapping_pictures_keep_paint_order_below_the_page()
    {
        HtmlLayerRoom room = Make([To(1, 0, 1), To(1, 1, 2), To(0, 2, 0, sound: true), To(3, 3, 3, sound: true)], [Other(3)], pageLayer: 3);
        Assert.That(Describe(room), Is.EqualTo("clip 0 on 1, clip 1 on 2, clip 2 on 0, clip 3 on 4"));
    }

    [Test]
    public void A_clash_with_a_staying_picture_stays_below_a_deleted_or_short_page([Values] bool deleted)
    {
        HtmlLayerRoom room = Make([On(1, 0, 1, 3), To(5, 1, 1, 2, 4)], deleted ? [] : [Other(3, 0, 1.5)], pageLayer: 3);
        Assert.That(Describe(room), Is.EqualTo("clip 1 on 2"));
    }

    [Test]
    public void Inserting_below_a_deleted_page_keeps_a_new_picture_above_the_shifted_boundary()
    {
        HtmlLayerRoom room = Make([To(1, 0, 1), On(2, 1, start: 1), To(3, 2)], [Other(0), Other(1, 0, 1)], pageLayer: 3);
        Assert.That(Describe(room), Is.EqualTo("clip 0 on 1, clip 2 on 5, 1 to 2, 2 to 3"));
    }

    [Test]
    public void A_staying_picture_cannot_pass_the_locked_layer_of_a_deleted_page()
    {
        HtmlLayerRoom room = Make([To(1, 0, 1), On(2, 1, start: 1)], [Other(0), Other(1, 0, 1)], taken: [3], locked: [3], pageLayer: 3);
        Assert.That(Describe(room), Is.EqualTo("clip 0 blocked"));
    }

    [Test]
    public void Mixed_layers_keep_picture_order_and_respect_locks_on_both_sides_of_the_page()
    {
        var random = new Random(6242);
        for (int round = 0; round < 500; round++)
        {
            int page = random.Next(10);
            var others = new List<HtmlClipNeighbor>();
            if (round % 3 != 0)
                others.Add(Other(page, end: round % 3 == 1 ? 1.5 : 10));

            var clips = new List<HtmlClipMove>();
            for (int layer = 0; layer < 12; layer++)
            {
                if (layer == page)
                    continue;

                int start = random.Next(5);
                if (layer == page - 1 && round % 2 == 0)
                    clips.Add(On(layer, layer, start, start + 4));
                else if (random.Next(3) == 0)
                    others.Add(Other(layer, start, start + 4));
                else
                    clips.Add(To(random.Next(2) == 0 ? layer : random.Next(12), layer, layer, start, start + 4, sound: random.Next(5) == 0));
            }

            // Swap two moving pictures on the same side, as a change of paint order in the file would.
            int[] pair = [.. Enumerable.Range(0, clips.Count).Where(i => !clips[i].IsSound && !clips[i].Stays && clips[i].From < page).Take(2)];
            if (pair.Length == 2)
            {
                HtmlClipMove a = clips[pair[0]], b = clips[pair[1]];
                clips[pair[0]] = a with { Clip = a.Clip with { Order = b.Clip.Order } };
                clips[pair[1]] = b with { Clip = b.Clip with { Order = a.Clip.Order } };
            }

            clips.Add(To(random.Next(12), 12));
            int[] locked = [.. others.Where(_ => random.Next(5) == 0).Select(o => o.Layer)];
            HtmlLayerRoom room = Make([.. clips], [.. others], locked: locked, pageLayer: page);
            string state = $"round {round}, page {page}, locked {string.Join(",", locked)}: {Describe(room)}";
            int Shift(int layer) => room.Shifts.GetValueOrDefault(layer, layer);
            int Layer(HtmlClipMove move) => room.Clips.TryGetValue(move.Clip.Key, out int layer) ? layer : Shift(move.From!.Value);
            Assert.That(locked.Where(room.Shifts.ContainsKey), Is.Empty, state);
            Assert.That(others.Select(o => Shift(o.Layer)), Is.Unique, state);
            if (others.Any(o => o.Layer == page))
                Assert.That(room.PageLayer, Is.EqualTo(Shift(page)), state);
            clips.RemoveAll(c => c.From is null && room.Blocked.Contains(c.Clip.Key));
            foreach (HtmlClipMove a in clips)
            {
                int layer = Layer(a);
                Assert.That(layer, Is.GreaterThanOrEqualTo(0), state);
                if (a.From is null)
                    Assert.That(layer, Is.GreaterThan(room.PageLayer), state);
                else if (!a.IsSound)
                    Assert.That(layer, a.From < page ? Is.LessThan(room.PageLayer) : Is.GreaterThan(room.PageLayer), state);

                foreach (HtmlClipMove b in clips.Where(b => HtmlClipLayers.PaintOrder.Compare(a.Clip, b.Clip) < 0 && HtmlClipLayers.Overlaps(a.Clip, b.Clip)))
                {
                    Assert.That(layer, Is.Not.EqualTo(Layer(b)), state);
                    if (!a.IsSound && !b.IsSound && !room.Blocked.Contains(a.Clip.Key) && !room.Blocked.Contains(b.Clip.Key))
                        Assert.That(layer, Is.LessThan(Layer(b)), state);
                }

                foreach (HtmlClipNeighbor other in others.Where(o => HtmlClipLayers.Overlaps(a.Clip.Start, a.Clip.End, o.Start, o.End)))
                {
                    Assert.That(layer, Is.Not.EqualTo(Shift(other.Layer)), state);
                    if (!a.IsSound && a.From is { } from && (layer < Shift(other.Layer)) != (from < other.Layer))
                    {
                        Assert.That(clips.Any(b => !b.IsSound && HtmlClipLayers.Overlaps(a.Clip, b.Clip)
                            && (layer > Shift(other.Layer) ? Layer(b) >= Shift(other.Layer) && Layer(b) < layer
                                : Layer(b) <= Shift(other.Layer) && Layer(b) > layer)), Is.True, state);
                    }
                }
            }
        }
    }

    [Test]
    public void A_new_clip_goes_under_a_logo_which_moves_up_with_what_is_right_above_it()
    {
        HtmlLayerRoom room = Make([On(2, 0), To(3, 1)], [Other(3), Other(4), Other(6)]);

        Assert.That(Describe(room), Is.EqualTo("clip 1 on 3, 3 to 4, 4 to 5"), "layer 5 was empty, so the element on 6 stays");
    }

    [Test]
    public void A_layer_that_only_has_a_name_or_a_setting_is_not_empty()
    {
        HtmlLayerRoom room = Make([On(2, 0), To(3, 1)], [Other(3)], taken: [3, 4]);

        Assert.That(Describe(room), Is.EqualTo("clip 1 on 3, 3 to 4, 4 to 5"));
    }

    [Test]
    public void A_new_clip_with_a_lane_above_a_logo_takes_a_free_layer_under_it()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Describe(Make([On(2, 0), To(9, 1)], [Other(5)])), Is.EqualTo("clip 1 on 4"));
            Assert.That(Describe(Make([On(2, 0), To(9, 1)], [Other(3)])), Is.EqualTo("clip 1 on 3, 3 to 4"), "there is none");
        }
    }

    [Test]
    public void Several_new_clips_all_go_under_a_logo()
    {
        HtmlLayerRoom room = Make([On(2, 0), To(3, 1), To(4, 2)], [Other(3)]);

        Assert.That(Describe(room), Is.EqualTo("clip 1 on 3, clip 2 on 4, 3 to 5"));
    }

    [Test]
    public void Clips_that_take_the_place_of_all_the_others_go_under_a_logo_too()
    {
        HtmlClipMove[] clips = [To(1, 0), To(5, 1)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Describe(Make(clips, [Other(3)], leaving: [Other(1), Other(2)])), Is.EqualTo("clip 0 on 1, clip 1 on 2"));
            Assert.That(Describe(Make(clips, [Other(3)])), Is.EqualTo("clip 0 on 1, clip 1 on 5"), "with nothing to say that the element was over clips");
        }
    }

    [Test]
    public void What_is_under_all_the_clips_stays_under_them()
    {
        // The clip that is painted first is new, on the lane of the one that was the lowest.
        HtmlLayerRoom room = Make([To(1, 0), To(2, 1, from: 2)], [Other(1)]);

        Assert.That(Describe(room), Is.EqualTo("clip 0 on 2, clip 1 on 3"));
    }

    [Test]
    public void What_is_between_two_clips_stays_between_them()
    {
        // Two scenes on one layer, a sticker over them and a title over that. The second scene is made to play into the first.
        HtmlLayerRoom room = Make([On(2, 0, 0, 5), To(3, 1, from: 2, 4, 10), On(4, 2)], [Other(3)]);

        Assert.That(Describe(room), Is.EqualTo("clip 1 on 3, 3 to 4, 4 to 5"));
    }

    [Test]
    public void A_lane_does_not_put_a_clip_on_the_other_side_of_an_element()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Describe(Make([To(5, 0, from: 1)], [Other(2)])), Is.EqualTo("clip 0 on 1"));
            Assert.That(Describe(Make([On(1, 0), To(2, 1, from: 3)], [Other(2)])), Is.EqualTo("clip 1 on 3"));
        }
    }

    [Test]
    public void A_clip_that_the_file_puts_under_another_goes_under_what_is_over_that_one()
    {
        // The order of the two has changed: what was the clip on layer 3, over a sticker that is over the other clip, is painted first now.
        HtmlLayerRoom room = Make([To(1, 0, from: 3), To(2, 1, from: 1)], [Other(2)]);

        Assert.That(Describe(room), Is.EqualTo("clip 0 on 1, clip 1 on 2, 2 to 3"), "the sticker stays over the clip that it was over");
    }

    [Test]
    public void The_lane_of_a_new_clip_says_on_which_side_of_an_element_between_clips_it_goes()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Describe(Make([On(1, 0), To(3, 1), On(4, 2)], [Other(2)])), Is.EqualTo("clip 1 on 3"));
            Assert.That(Describe(Make([On(1, 0), To(2, 1), On(4, 2)], [Other(2)])), Is.EqualTo("clip 1 on 2, 2 to 3"));
        }
    }

    [Test]
    public void A_clip_that_only_plays_at_another_time_makes_room_too()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Describe(Make([To(1, 0, from: 1, 0, 8)], [Other(1, 6, 10)])), Is.EqualTo("clip 0 on 1, 1 to 2"));
            Assert.That(Describe(Make([To(1, 0, from: 1, 0, 5)], [Other(1, 6, 10)])), Is.EqualTo("clip 0 on 1"), "nothing is in its way");
        }
    }

    [Test]
    public void A_sound_is_on_no_side_and_makes_nothing_move()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Describe(Make([On(2, 0), To(4, 1, sound: true)], [Other(4), Other(5, 0, 3)])), Is.EqualTo("clip 1 on 6"), "a sound of the file");
            Assert.That(Describe(Make([On(2, 0), To(3, 1)], [Other(3, sound: true)])), Is.EqualTo("clip 1 on 4"), "a sound of a person's own");
            Assert.That(
                Describe(Make([On(2, 0), To(3, 1)], [Other(3, sound: true), Other(4)])), Is.EqualTo("clip 1 on 4, 4 to 5"), "with a logo over the sound");
        }
    }

    [Test]
    public void A_clip_that_is_passed_by_one_which_goes_around_an_element_goes_over_that_again()
    {
        // The file wants clip 1 over clip 0, on layer 2, which is under clip 2. An element under clip 0 keeps that on layer 4, so clip 1 goes on 5.
        HtmlClipMove[] clips = [To(1, 0, from: 4, 4, 10), To(2, 1, from: 1, 0, 5), On(3, 2, 0, 3)];
        HtmlClipNeighbor[] others = [Other(3, 6, 10)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Describe(Make(clips, others)), Is.EqualTo("clip 0 on 4, clip 1 on 5, clip 2 on 6"));
            clips[2] = clips[2] with { IsHeld = true };
            Assert.That(Describe(Make(clips, others)), Is.EqualTo("clip 0 on 4, clip 1 on 5"), "clip 2 is locked");
        }
    }

    [Test]
    public void What_is_locked_does_not_move_and_a_clip_that_would_need_it_to_has_no_layer()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Describe(Make([On(2, 0), To(3, 1)], [Other(3), Other(4)], held: [4])), Is.EqualTo("clip 1 blocked"));
            Assert.That(Describe(Make([On(2, 0), To(3, 1)], [Other(3), Other(5)], held: [5])), Is.EqualTo("clip 1 on 3, 3 to 4"), "layer 4 is empty");
            Assert.That(Describe(Make([On(2, 0, 0, 5), To(3, 1, from: 2, 4, 10)], [Other(3)], locked: [3])), Is.EqualTo("clip 1 blocked"));
            Assert.That(Describe(Make([On(2, 0), To(3, 1)], [], taken: [3], locked: [3])), Is.EqualTo("clip 1 on 4"), "nothing is on the locked layer");
        }
    }

    [Test]
    public void A_logo_passes_locked_layers_above_it_on_which_nothing_is_seen()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                Describe(Make([On(2, 0), To(3, 1)], [Other(3), Other(4, sound: true), Other(5)], held: [4])),
                Is.EqualTo("clip 1 on 3, 3 to 5, 5 to 6"));
            Assert.That(
                Describe(Make([On(2, 0), To(3, 1)], [Other(3), Other(4, sound: true), Other(5)], held: [4, 5])), Is.EqualTo("clip 1 blocked"),
                "the picture over the sounds is locked as well");
            Assert.That(
                Describe(Make([On(2, 0), To(3, 1)], [Other(3), Other(5)], taken: [4], locked: [4])), Is.EqualTo("clip 1 on 3, 3 to 5, 5 to 6"),
                "the locked layer is empty");
            Assert.That(
                Describe(Make([On(2, 0), To(3, 1)], [Other(3), Other(4, sound: true)])), Is.EqualTo("clip 1 on 3, 3 to 4, 4 to 5"),
                "sounds that are not locked keep their place after the logo");
        }
    }

    [Test]
    public void A_logo_does_not_pass_a_clip_that_has_just_been_put_on_the_layer_of_locked_sounds()
    {
        // The file moves clip 0, which is over the logo, to the layer of a sound that has ended by then, and gains a clip under the logo.
        HtmlLayerRoom room = Make(
            [To(4, 0, from: 5, 2, 5), On(2, 1, 0, 1), To(3, 2, null, 0, 1)], [Other(3), Other(4, 0, 1, sound: true)], held: [4]);

        Assert.That(Describe(room), Is.EqualTo("clip 0 on 4, clip 2 blocked"));
    }

    [Test]
    public void However_a_file_changes_no_two_elements_share_a_layer_and_what_a_person_has_put_over_a_clip_stays_over_it()
    {
        var random = new Random(6113);
        int shifts = 0, blocks = 0;
        for (int round = 0; round < 400; round++)
        {
            HtmlClipLayerInput Clip(int order)
            {
                double start = random.Next(10) / 2d;
                return new HtmlClipLayerInput(
                    order.ToString(), start, start + (random.Next(1, 8) / 2d), random.Next(3) == 0 ? random.Next(-2, 3) : null, order,
                    random.Next(4) == 0 ? null : random.Next(5));
            }

            bool IsSound(HtmlClipLayerInput clip) => clip.Key == "3";
            HtmlClipLayerInput[] file = [.. Enumerable.Range(0, 5).Select(Clip)];
            Dictionary<string, int> layers = HtmlClipLayers.Assign(file).ToDictionary(entry => entry.Key, entry => entry.Value + 1);
            // The person's own: a background under all the clips, a logo over all of them, and some wherever there is room.
            var others = new List<HtmlClipNeighbor> { new(0, 20, 1, false), new(0, 20, layers.Values.Max() + 1 + random.Next(3), false) };
            for (int i = 0; i < 6; i++)
            {
                double start = random.Next(12) / 2d;
                var other = new HtmlClipNeighbor(start, start + (random.Next(1, 8) / 2d), random.Next(2, 9), random.Next(3) == 0);
                if (!others.Any(o => o.Layer == other.Layer && o.PlaysWith(other))
                    && !file.Any(c => layers[c.Key] == other.Layer && HtmlClipLayers.Overlaps(c.Start, c.End, other.Start, other.End)))
                {
                    others.Add(other);
                }
            }

            int[] held = random.Next(2) == 0 ? [others[random.Next(others.Count)].Layer] : [];
            for (int edit = 0; edit < 6; edit++)
            {
                // The file gives a clip another time or another place, or gains one.
                int index = random.Next(file.Length + (edit < 3 ? 1 : 0));
                HtmlClipLayerInput another = Clip(index);
                HtmlClipReading reading = index < file.Length && random.Next(2) == 0 ? HtmlClipReading.Retimed : HtmlClipReading.Relayered;
                if (index == file.Length)
                {
                    file = [.. file, another];
                }
                else
                {
                    file[index] = reading == HtmlClipReading.Retimed
                        ? file[index] with { Start = another.Start, End = another.End }
                        : file[index] with { ZIndex = another.ZIndex, TrackIndex = another.TrackIndex };
                }

                HtmlPlacedClip[] placed =
                    [.. file.Select((clip, i) => new HtmlPlacedClip(clip, layers.GetValueOrDefault(clip.Key), IsSound(clip), i == index ? reading : HtmlClipReading.Same))];
                IReadOnlyDictionary<string, int> given = HtmlClipLayers.Rearrange(placed);
                HtmlLayerRoom room = Make(
                    [
                        .. placed.Select(clip => new HtmlClipMove(
                            clip.Clip,
                            clip.IsSound,
                            layers.TryGetValue(clip.Clip.Key, out int from) ? from : null,
                            given.GetValueOrDefault(clip.Clip.Key, clip.Layer),
                            Stays: !given.ContainsKey(clip.Clip.Key) && clip.Reading != HtmlClipReading.Retimed)),
                    ],
                    [.. others],
                    held: held);

                string state = $"round {round}, edit {edit}: clip {index} {reading}\nbefore: {string.Join(", ", layers)} | {string.Join(", ", others)}\nfile: {string.Join(", ", file)}\nresult: {Describe(room)}";
                Assert.That(held.Where(room.Shifts.ContainsKey), Is.Empty, state);
                if (room.Blocked.Count > 0)
                {
                    Assert.That(held, Is.Not.Empty, state);
                    blocks++;
                    break;
                }

                int Shift(int layer) => room.Shifts.GetValueOrDefault(layer, layer);
                Dictionary<string, int> after = file.ToDictionary(clip => clip.Key, clip => room.Clips.TryGetValue(clip.Key, out int own) ? own : Shift(layers[clip.Key]));
                shifts += room.Shifts.Count;
                foreach (HtmlClipLayerInput a in file)
                {
                    foreach (HtmlClipLayerInput b in file.Where(b => b.Key != a.Key && HtmlClipLayers.Overlaps(a, b)))
                    {
                        Assert.That(after[a.Key], Is.Not.EqualTo(after[b.Key]), $"{a.Key} and {b.Key} are on layers of their own\n{state}");
                        if (!IsSound(a) && !IsSound(b))
                        {
                            Assert.That(after[a.Key] < after[b.Key], Is.EqualTo(HtmlClipLayers.PaintOrder.Compare(a, b) < 0), $"{a.Key} and {b.Key} are in paint order\n{state}");
                        }
                    }

                    foreach (HtmlClipNeighbor other in others.Where(o => HtmlClipLayers.Overlaps(a.Start, a.End, o.Start, o.End)))
                    {
                        Assert.That(after[a.Key], Is.Not.EqualTo(Shift(other.Layer)), $"{a.Key} and {other} are on layers of their own\n{state}");
                        if (!other.IsSound && !IsSound(a) && layers.TryGetValue(a.Key, out int own) && own < other.Layer && after[a.Key] > Shift(other.Layer))
                        {
                            Assert.That(
                                file.Any(b => b.Key != a.Key && !IsSound(b) && HtmlClipLayers.Overlaps(a, b) && after[b.Key] >= Shift(other.Layer) && after[b.Key] < after[a.Key]),
                                Is.True, $"{other} stays over {a.Key}, unless that is painted over a clip which is over the element\n{state}");
                        }

                        if (!other.IsSound && !IsSound(a) && layers.TryGetValue(a.Key, out own) && own > other.Layer && after[a.Key] < Shift(other.Layer))
                        {
                            Assert.That(
                                file.Any(b => b.Key != a.Key && !IsSound(b) && HtmlClipLayers.Overlaps(a, b) && HtmlClipLayers.PaintOrder.Compare(b, a) > 0
                                    && (after[b.Key] <= Shift(other.Layer) || (layers.TryGetValue(b.Key, out int was) && was < other.Layer))),
                                Is.True, $"{other} stays under {a.Key}, unless that is painted under a clip which is under the element\n{state}");
                        }
                    }

                    if (!IsSound(a))
                    {
                        Assert.That(after[a.Key], Is.GreaterThan(Shift(others[0].Layer)).And.LessThan(Shift(others[1].Layer)), $"{a.Key} is under the logo and over the background\n{state}");
                    }
                }

                // What was on one layer still is, and what was above it is above it. Only locked sounds may be passed.
                HtmlClipNeighbor[] stayed = [.. others, .. file.Where(c => layers.ContainsKey(c.Key) && !room.Clips.ContainsKey(c.Key)).Select(c => new HtmlClipNeighbor(c.Start, c.End, layers[c.Key], IsSound(c)))];
                int[] kept = [.. stayed.Select(o => o.Layer).Distinct().Order()];
                Assert.That(kept.Select(Shift), Is.Unique, state);
                Assert.That(kept.Where(layer => !held.Contains(layer) || stayed.Any(o => o.Layer == layer && !o.IsSound)).Select(Shift), Is.Ordered, state);
                others = [.. others.Select(other => other with { Layer = Shift(other.Layer) })];
                layers = after;
            }
        }

        Assert.That(shifts, Is.GreaterThan(200), "elements are in the way often enough for this to say something");
        Assert.That(blocks, Is.GreaterThan(20), "and so are locked ones");
    }
}
