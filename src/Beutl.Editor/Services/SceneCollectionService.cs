using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services.Captions;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.Services;

// What came of collecting elements into a scene. Crossed is an element that is now in front of or behind what it was not before.
internal sealed record SceneCollection(Scene Scene, IReadOnlyList<Element> Placed)
{
    public Element? Crossed { get; init; }

    public int Locked { get; init; }

    // Whether something of it was drawn together with an element that stayed outside, such as the picture below or a matte.
    public bool LooksDifferent { get; init; }
}

// HasLostSettings says whether the scene was placed with settings that its elements did not take over, such as a position.
internal sealed record SceneExpansion(IReadOnlyList<Element> Elements, bool HasLostSettings);

// Makes one placed scene of several elements, and the elements of a placed scene again.
internal sealed class SceneCollectionService(
    HistoryManager history, EditorConfig configuration, DecoderRegistry decoders, IProjectScenes scenes)
{
    private const int MaxNameLength = 40;

    public static bool CanCollect(Scene scene, IReadOnlyCollection<Element> elements)
        => scene.Uri is not null && elements.Count(element => !scene.IsElementLocked(element) && element.Objects.Count > 0) > 1;

    // The scene has the frame of this one, so that nothing in it moves, and lasts from the first of the elements to the last. It goes on the
    // first of their rows, or in front of what lies between them.
    public SceneCollection Collect(Scene scene, IReadOnlyCollection<Element> elements)
    {
        HashSet<Element> moving = [.. elements.Where(element => !scene.IsElementLocked(element))];
        MediaTime start = moving.Min(static element => element.Start.Value);
        var range = TimeRange.FromRange(start, moving.Max(static element => element.Range.End));
        Element[] pictures = [.. moving.Where(HasPicture)];
        Element[] sounds = [.. moving.Where(static element => element.Objects.Any(static obj => obj is Sound))];
        Element[] others = [.. scene.Children.Where(element => !moving.Contains(element) && element.Range.Intersects(range))];
        bool looksDifferent = pictures.Any(picture => UsesBackdrop(picture, others))
                              || pictures.Any(picture => TakesMatteFrom(scene, picture, others)) || others.Any(other => TakesMatteFrom(scene, other, pictures));

        Scene made = CreateScene(scene, moving, range);
        List<(SceneInput Input, SceneInput Own)> forwarded = ForwardInputs(scene, made, -range.Start);
        Element? crossed = null;
        var placed = new List<Element>();
        history.ExecuteInTransaction(() =>
        {
            int layer = pictures.Length > 0 ? MakeRow(scene, moving, pictures, others, range, out crossed) : -1;
            if (layer >= 0)
                placed.Add(PlacedScene.CreatePicture(made, scene.FrameSize.Value, made.Name.Value, range, layer));
            if (sounds.Length > 0)
            {
                int first = pictures.Length > 0 && sounds.Intersect(pictures).Any() ? layer + 1 : sounds.Min(static sound => sound.ZIndex.Value);
                int row = FindFreeRow(scene, first, int.MaxValue, range, CompositionTarget.Audio, moving, taken: layer)!.Value;
                placed.Add(PlacedScene.CreateSound(made, made.Name.Value, range, row));
            }

            foreach (Element element in placed)
                ((IScenePlacement)element.Objects[0]).InputValues.AddRange(forwarded.Select(static item => CreateLinkedValue(item.Own, item.Input)));
            GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, [.. moving, .. placed]);
            foreach (Element element in moving)
                scene.RemoveChild(element);
            scene.RemoveElementsFromGroups([.. moving.Select(static element => element.Id.Value)]);
            // After the elements have gone, whose Ids are those of the ones in the new scene.
            scenes.Add(made);
            history.Record(() => scenes.Add(made), () => scenes.Remove(made));
            Add(scene, placed);
            if (placed.Count > 1)
                scene.Groups.Add([.. placed.Select(static element => element.Id.Value)]);
            boxes?.Apply();
        }, CommandNames.CollectIntoScene);
        return new SceneCollection(made, placed)
        {
            Crossed = crossed,
            Locked = elements.Count - moving.Count,
            LooksDifferent = looksDifferent,
        };
    }

    // The texts of a scene that can be made its inputs, each with the name of its input.
    public static IReadOnlyList<(TextBlock Text, string Name)> FindTexts(Scene scene)
        =>
        [
            .. Order(scene.Children)
                .SelectMany(static element => CaptionTextUtilities.FindTextBlocks(element).Select(text => (text, element.Name.Value)))
                .Where(item => SceneInputOperations.CanLink(scene, [item.text.Text]) && SceneInputOperations.CanCreate([item.text.Text])
                    && !item.text.Text.HasExpression)
                .Select(static item => (item.text, string.IsNullOrWhiteSpace(item.Value) ? GraphicsStrings.TextBlock : item.Value)),
        ];

    // Lets each placement of the scene have texts of its own. Says how many there are.
    public int MakeTextsInputs(Scene scene)
    {
        IReadOnlyList<(TextBlock Text, string Name)> texts = FindTexts(scene);
        var inputs = new SceneInput[texts.Count];
        if (texts.Count == 0) return 0;

        if (scenes.FindHistory(scene) is { } own)
        {
            own.ExecuteInTransaction(Create, CommandNames.MakeTextsInputs);
            return texts.Count;
        }

        history.ExecuteInTransaction(() =>
        {
            Create();
            try
            {
                scenes.Save(scene);
            }
            catch
            {
                Remove();
                throw;
            }

            history.Record(
                () =>
                {
                    foreach ((SceneInput input, (TextBlock text, _)) in inputs.Zip(texts))
                    {
                        scene.Inputs.Add(input);
                        SceneInputOperations.Link(input, [text.Text]);
                    }

                    scenes.Save(scene);
                },
                () =>
                {
                    Remove();
                    scenes.Save(scene);
                });
        }, CommandNames.MakeTextsInputs);
        return texts.Count;

        void Remove()
        {
            foreach ((SceneInput input, (TextBlock text, _)) in inputs.Zip(texts))
            {
                text.Text.Expression = null;
                scene.Inputs.Remove(input);
            }
        }

        void Create()
        {
            for (int i = 0; i < texts.Count; i++)
            {
                (TextBlock text, string name) = texts[i];
                string unique = name;
                for (int number = 2; scene.Inputs.Any(input => input.Name.Value == unique); number++)
                    unique = $"{name} {number}";
                inputs[i] = SceneInputOperations.Create(scene, [text.Text], text.Start);
                inputs[i].Name.Value = unique;
                SceneInputOperations.Link(inputs[i], [text.Text]);
            }
        }
    }

    public static bool CanExpand(Scene scene, Element element)
        => scene.Uri is not null && !scene.IsElementLocked(element) && FindPlacement(element) is { } found && found.Scene.Children.Count > 0;

    // Puts what the scene shows and plays there back onto the timeline, with the values that this placement gives its inputs. The scene stays
    // in the project.
    public SceneExpansion Expand(Scene scene, Element element)
    {
        (Scene inner, EngineObject first) = FindPlacement(element)!.Value;
        MediaTime offset = ((ITimeMappedSource)first).OffsetPosition.Value;
        // The picture and the sound of it go together, where they show the same part. Another picture of it that is linked stays.
        Element[] placed =
        [
            element,
            .. DuplicateHelper.FindWithGroupSiblings(scene, [element.Id.Value])
                .Where(item => item != element && item.Range == element.Range && !scene.IsElementLocked(item)
                    && FindPlacement(item) is { } other && other.Scene == inner && other.Content is Sound != first is Sound
                    && ((ITimeMappedSource)other.Content).OffsetPosition.Value == offset)
                .Take(1),
        ];
        MediaTime shift = element.Start.Value - inner.FromWindowTime(offset);
        MediaTime end = shift + inner.FromWindowTime(inner.Duration.Value);
        TimeRange shown = TimeRange.FromRange(element.Start.Value, end < element.Range.End ? end : element.Range.End);
        Element? picture = placed.FirstOrDefault(static item => FindPlacement(item)!.Value.Content is not Sound);
        Element? sound = placed.FirstOrDefault(static item => FindPlacement(item)!.Value.Content is Sound);
        Element[] sources =
        [
            .. inner.Children.Where(child => child.Range.AddStart(shift).Intersects(shown)
                && child.Objects.Any(obj => PlacementOf(child, obj) is not null)),
        ];
        bool hasLostSettings = inner.FrameSize.Value != scene.FrameSize.Value || placed.Any(item => HasSettings(item, inner, scene));
        ObjectRegenerator.Regenerate(sources, out Element[] copies);
        SceneLayerSnapshot layers = SceneLayerSnapshot.Build(inner);
        int firstRow = sources.Length > 0 ? sources.Min(static source => source.ZIndex.Value) : 0;
        int rows = sources.Length > 0 ? sources.Max(static source => source.ZIndex.Value) - firstRow + 1 : 0;
        int row = placed.Min(static item => item.ZIndex.Value);
        history.ExecuteInTransaction(() =>
        {
            // Each placement has values of its own.
            var values = new Dictionary<(Element Placement, Guid Holder), (PlacedSceneInput Placed, IProperty[] Properties)>();
            foreach (Element item in new[] { picture, sound }.OfType<Element>())
            {
                foreach (SceneInput input in inner.Inputs.Where(static input => input.Holder.Value is not null))
                {
                    var value = new PlacedSceneInput((IScenePlacement)FindPlacement(item)!.Value.Content, inner, input, () => element.Start.Value);
                    values.Add((item, input.Holder.Value!.Id.Value), (value, [.. input.GetValueProperties()]));
                }
            }

            var leaving = placed.ToHashSet();
            GroupBoxKeeper? boxes = GroupBoxKeeper.Capture(scene, [.. placed, .. copies]);
            if (scene.Children.Any(other => !leaving.Contains(other) && other.Range.Intersects(shown)
                    && other.ZIndex.Value >= row && other.ZIndex.Value < row + rows)
                || Enumerable.Range(row, rows).Any(scene.IsLayerLocked))
            {
                var insertion = new SceneRowInsertion(scene, row, rows, leaving);
                // In front of everything where something cannot make room.
                if (insertion.CanApply) insertion.Apply();
                else row = scene.GetFirstFreeLayer();
            }

            foreach ((Element source, Element copy) in sources.Zip(copies))
            {
                Move(copy, shift, row - firstRow, scene);
                foreach (EngineObject obj in copy.Objects.Where(obj => PlacementOf(source, obj) is null).ToArray())
                    copy.RemoveObject(obj);
                // What was hidden or silent, with its row or with the placement, stays so.
                EngineObject[] off =
                [
                    .. copy.Objects.Where(obj => !IsOn(PlacementOf(source, obj)!)
                        || layers.ShouldSkip(source.ZIndex.Value, IsForSound(source, obj) ? CompositionTarget.Audio : CompositionTarget.Graphics)),
                ];
                if (off.Length == copy.Objects.Count)
                    copy.IsEnabled.Value = false;
                else
                    foreach (EngineObject obj in off) obj.IsEnabled.Value = false;
                if (picture is { IsVisibleInOutput.Value: false } && HasPicture(copy))
                    copy.IsVisibleInOutput.Value = false;
            }

            Add(scene, copies);
            foreach ((Element copy, EngineObject root) in copies.SelectMany(static copy => copy.Objects, static (copy, root) => (copy, root)).ToArray())
            {
                foreach (IExpressionProperty property in ChildObjects.Walk(root, static obj => obj is ProjectItem).OfType<CoreObject>()
                             .SelectMany(static obj => obj.Properties).OfType<IExpressionProperty>().ToArray())
                {
                    if (!PropertyLinks.TryGetLink(property, out Guid id, out string? name)
                        || !values.TryGetValue((PlacementOf(copy, root)!, id), out var value))
                    {
                        continue;
                    }

                    int index = Array.FindIndex(value.Properties, other => other.Name == name);
                    if (index >= 0)
                        SceneInputOperations.Replace(property, value.Placed.Value.GetValueProperties()[index], element.Start.Value);
                }
            }

            foreach ((PlacedSceneInput value, _) in values.Values)
                value.Dispose();
            foreach (Element item in placed)
                scene.RemoveChild(item);
            scene.RemoveElementsFromGroups([.. placed.Select(static item => item.Id.Value)]);
            scene.Groups.AddRange(DuplicateHelper.MapGroups(inner.Groups, sources, copies));
            copies = Trim(scene, copies, shown);
            boxes?.Apply();
        }, CommandNames.ExpandScene);
        return new SceneExpansion(copies, hasLostSettings);

        Element? PlacementOf(Element source, EngineObject obj) => IsForSound(source, obj) ? sound : picture;

        static bool IsOn(Element item) => item.IsEnabled.Value && FindPlacement(item) is not { Content.IsEnabled.Value: false };
    }

    // Leaves what lies in the range. The scene can have more frames than this one, so what is cut off can be shorter than one of them, but
    // nothing shorter stays.
    private Element[] Trim(Scene scene, Element[] elements, TimeRange range)
    {
        MediaTime frame = SceneTimeRangeService.GetFrameDuration(scene);
        // These are copies. Their locks, also those of groups that are not cut themselves, are lifted until all are cut.
        HashSet<Element> locked = [.. elements.Where(static element => element.IsLocked.Value)];
        foreach (Element element in locked)
            element.IsLocked.Value = false;
        // What could not be cut for another reason stays whole.
        IReadOnlyList<Element> backs = Split(range.Start, IsShownAfterStart);
        Element[] early = [.. elements.Where(element => element.Start.Value < range.Start && !IsShownAfterStart(element))];
        Remove(early);
        elements = [.. elements.Except(early), .. backs];
        Remove(Split(range.End, IsShownBeforeEnd));
        Element[] late = [.. elements.Where(element => element.Range.End > range.End && !IsShownBeforeEnd(element))];
        Remove(late);
        Element[] kept = [.. elements.Except(late)];
        foreach (Element element in kept.Where(locked.Contains))
            element.IsLocked.Value = true;
        return kept;

        bool IsShownAfterStart(Element element) => SceneTimeRangeService.SnapToFrame(scene, element.Range.End) - range.Start >= frame;

        bool IsShownBeforeEnd(Element element) => range.End - SceneTimeRangeService.SnapToFrame(scene, element.Start.Value) >= frame;

        IReadOnlyList<Element> Split(MediaTime at, Func<Element, bool> leavesAFrame)
        {
            Element[] crossing = [.. elements.Where(element => element.Range.Contains(at) && element.Start.Value != at && leavesAFrame(element))];
            // Only those that can be cut get a part, in this order.
            Element[] cut = [.. crossing.Where(element => !scene.IsElementLocked(element))];
            IReadOnlyList<Element> parts = ElementStructureService.SplitCore(
                scene, cut, at, decoders, autoAdjustDuration: false, allowsShortParts: true);
            // One that is locked ends there too, and both parts stay locked.
            locked.UnionWith([.. cut.Zip(parts).Where(pair => locked.Contains(pair.First)).Select(static pair => pair.Second)]);
            return parts;
        }

        void Remove(IEnumerable<Element> gone)
        {
            Element[] all = [.. gone];
            foreach (Element element in all)
                scene.RemoveChild(element);
            scene.RemoveElementsFromGroups([.. all.Select(static element => element.Id.Value)]);
        }
    }

    private Scene CreateScene(Scene scene, HashSet<Element> elements, TimeRange range)
    {
        (string name, Uri uri) = scenes.Reserve(FindName(elements) ?? Strings.Scene);
        var made = new Scene(scene.FrameSize.Value.Width, scene.FrameSize.Value.Height, name)
        {
            Uri = uri,
            FrameRate = { Value = scene.FrameRate.Value },
            SampleRate = { Value = scene.SampleRate.Value },
            ChannelLayout = { Value = scene.ChannelLayout.Value },
            Duration = { Value = range.Duration },
        };
        int firstRow = elements.Min(static element => element.ZIndex.Value);
        // In the order of the scene, which decides between elements of one row.
        foreach (Element element in scene.Children.Where(elements.Contains))
        {
            Element copy = ObjectRegeneration.CopyForMove(element);
            Move(copy, -range.Start, -firstRow, made);
            made.Children.Add(copy);
        }

        HashSet<Guid> ids = [.. elements.Select(static element => element.Id.Value)];
        made.Groups.AddRange(scene.Groups.Select(group => group.Intersect(ids)).Where(static group => group.Count > 1));
        foreach (TimelineLayer layer in scene.Layers.Where(layer => elements.Any(element => element.ZIndex.Value == layer.ZIndex.Value)).ToArray())
        {
            ObjectRegenerator.Regenerate(layer, out TimelineLayer copy);
            copy.ZIndex.Value -= firstRow;
            copy.IsSolo.Value = false;
            made.Layers.Add(copy);
        }

        return made;
    }

    // What follows an input of the scene gets one of the new scene to follow, as a placement can only give values to the inputs of the scene
    // that it shows.
    private static List<(SceneInput Input, SceneInput Own)> ForwardInputs(Scene scene, Scene made, MediaTime delta)
    {
        var forwarded = new List<(SceneInput Input, SceneInput Own)>();
        ILookup<Guid, (IProperty Property, string Name)> links = ChildObjects.Walk(made.Children, static obj => obj is Scene)
            .OfType<CoreObject>().SelectMany(static obj => obj.Properties)
            .Select(static property => (Property: property, IsLink: PropertyLinks.TryGetLink(property, out Guid id, out string? name), Id: id, Name: name))
            .Where(static link => link.IsLink).ToLookup(static link => link.Id, static link => (link.Property, link.Name!));
        foreach (SceneInput input in scene.Inputs)
        {
            if (input.Holder.Value is not { } holder || !links.Contains(holder.Id.Value)) continue;

            ObjectRegenerator.Regenerate(input, out SceneInput own);
            // All of them count from the beginning of the scene.
            foreach (IKeyFrame keyFrame in ChildObjects.Walk(own, static obj => obj is ProjectItem).OfType<IKeyFrameAnimation>()
                         .SelectMany(static animation => animation.KeyFrames).ToArray())
            {
                keyFrame.KeyTime.Value += delta;
            }

            made.Inputs.Add(own);
            foreach ((IProperty property, string name) in links[holder.Id.Value])
                SceneInputOperations.Follow(property, own.Holder.Value!.Id.Value, name);
            forwarded.Add((input, own));
        }

        return forwarded;
    }

    // The value of a placement for an input of its scene that shows an input of the scene around it.
    private static SceneInputValue CreateLinkedValue(SceneInput own, SceneInput followed)
    {
        var value = new SceneInputValue
        {
            InputId = { Value = own.Id.Value },
            Holder = { Value = (EngineObject)Activator.CreateInstance(own.Holder.Value!.GetType())! },
        };
        value.PropertyNames.AddRange(own.PropertyNames);
        foreach (IProperty property in value.GetValueProperties())
            SceneInputOperations.Follow(property, followed.Holder.Value!.Id.Value, property.Name);
        return value;
    }

    // The first text, without its tags and on one line.
    private static string? FindName(IEnumerable<Element> elements)
    {
        foreach (TextBlock text in Order(elements).SelectMany(static element => CaptionTextUtilities.FindTextBlocks(element, shownOnly: true)))
        {
            string[] words = CaptionTextUtilities.ToSubtitleText(text.Text.Value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            string name = string.Join(' ', words);
            if (new StringInfo(name) is { LengthInTextElements: > MaxNameLength } whole)
                name = whole.SubstringByTextElements(0, MaxNameLength).TrimEnd();
            if (name.Length > 0) return name;
        }

        return null;
    }

    private static IOrderedEnumerable<Element> Order(IEnumerable<Element> elements)
        => elements.OrderBy(static element => element.ZIndex.Value).ThenBy(static element => element.Start.Value);

    // Puts an element that is in no scene elsewhere in time and on other rows, for the scene that it goes into.
    private static void Move(Element element, MediaTime delta, int rows, Scene to)
    {
        element.FollowMarker.Value = null;
        element.FollowBeat.Value = null;
        element.Start.Value += delta;
        element.ZIndex.Value += rows;
        if (element.MatteSourceZIndex.Value is { } source) element.MatteSourceZIndex.Value = source + rows;
        element.Uri = ElementFileNaming.GetUri(to.Uri!, element.Id.Value);
        foreach (IKeyFrame keyFrame in ChildObjects.Walk(element, static obj => obj is ProjectItem).OfType<IKeyFrameAnimation>()
                     .Where(static animation => animation.UseGlobalClock.Value).SelectMany(static animation => animation.KeyFrames).ToArray())
        {
            keyFrame.KeyTime.Value += delta;
        }
    }

    private void Add(Scene scene, IReadOnlyList<Element> elements)
    {
        foreach (Element element in elements)
        {
            element.Uri = ElementFileNaming.GetUri(scene.Uri!, element.Id.Value);
            scene.AddChild(element, ElementOverlapHandling.Allow, configuration.AutoAdjustSceneDuration.Value);
        }
    }

    // The row for the picture of the scene. What was behind the elements stays behind it, and what was in front of them in front, unless
    // something lies between them: that is behind it then.
    private static int MakeRow(
        Scene scene, HashSet<Element> moving, Element[] pictures, Element[] others, TimeRange range, out Element? crossed)
    {
        Element[] shown = [.. others.Where(static other => other.IsEnabled.Value && HasPicture(other))];
        int below = shown.Where(other => Meets(other, static (own, row) => own > row)).Select(static other => other.ZIndex.Value).DefaultIfEmpty(-1).Max();
        crossed = shown.FirstOrDefault(other => other.ZIndex.Value <= below && Meets(other, static (own, row) => own < row));
        int above = shown.Where(other => other.ZIndex.Value > below && Meets(other, static (own, row) => own < row))
            .Select(static other => other.ZIndex.Value).DefaultIfEmpty(int.MaxValue).Min();
        int first = Math.Max(pictures.Min(static picture => picture.ZIndex.Value), below + 1);
        if (FindFreeRow(scene, first, above, range, CompositionTarget.Graphics, moving) is { } free) return free;

        var insertion = new SceneRowInsertion(scene, first, 1, moving);
        if (insertion.CanApply)
        {
            insertion.Apply();
            return first;
        }

        crossed ??= shown.First(other => other.ZIndex.Value == above);
        return FindFreeRow(scene, first, int.MaxValue, range, CompositionTarget.Graphics, moving)!.Value;

        bool Meets(Element other, Func<int, int, bool> compare)
            => pictures.Any(picture => picture.Range.Intersects(other.Range) && compare(picture.ZIndex.Value, other.ZIndex.Value));
    }

    // The first row from there on that has room, is not locked or off, and belongs to no group that the elements are not in.
    internal static int? FindFreeRow(
        Scene scene, int first, int end, TimeRange range, CompositionTarget target, HashSet<Element> moving, int taken = -1)
    {
        SceneLayerSnapshot layers = SceneLayerSnapshot.Build(scene);
        GroupElement[] groups =
        [
            .. scene.GroupElements.Where(group => !moving.Contains(group.Element) && group.Element.Range.Intersects(range)
                && !group.GetMembers(scene).Exists(moving.Contains)),
        ];
        int last = scene.GetFirstFreeLayer() + 1;
        for (int row = first; row < end; row++)
        {
            if (row != taken && !scene.IsLayerLocked(row) && (row > last || !layers.ShouldSkip(row, target, ignoreSolo: true))
                && !scene.Children.Any(other => other.ZIndex.Value == row && !moving.Contains(other) && other.Range.Intersects(range))
                && !groups.Any(group => row > group.Layer && row <= group.LastLayer))
            {
                return row;
            }
        }

        return null;
    }

    // Whether the element is drawn together with what lies below it and stays outside.
    private static bool UsesBackdrop(Element element, Element[] others)
        => others.Any(other => other.ZIndex.Value < element.ZIndex.Value && other.Range.Intersects(element.Range) && HasPicture(other))
           && element.Objects.OfType<Drawable>().Any(static drawable =>
               drawable is SourceBackdrop || drawable.BlendMode.Value != BlendMode.SrcOver || drawable.BlendMode.Expression is not null);

    // Whether the object is a sound or helps one, as the portal of a group of sounds does.
    private static bool IsForSound(Element element, EngineObject obj)
        => obj is Sound || (FlowInputDiagnostics.GetOutputKind(obj.GetType()) == FlowInputKind.None
                            && element.Objects.Any(static other => other is Sound)
                            && element.Objects.All(static other => (FlowInputDiagnostics.GetOutputKind(other.GetType()) & ~FlowInputKind.Sound) == 0));

    private static bool HasPicture(Element element) => element.Objects.Any(obj => !IsForSound(element, obj));

    private static bool TakesMatteFrom(Scene scene, Element element, Element[] others)
        => element.HasTrackMatte && element.GetMatteSourceZIndex(scene, element.Start.Value) is { } layer
           && others.Any(other => other.ZIndex.Value == layer && other.Range.Intersects(element.Range));

    private static (Scene Scene, EngineObject Content)? FindPlacement(Element element)
        => element.Objects.FirstOrDefault(static obj => obj is IScenePlacement) is { } content && PlacedScene.Find(content) is { } scene
            ? (scene, content)
            : null;

    // Whether the scene looks or sounds other than one that was just placed.
    private static bool HasSettings(Element element, Scene inner, Scene scene)
    {
        EngineObject content = FindPlacement(element)!.Value.Content;
        Element plain = content is Drawable
            ? PlacedScene.CreatePicture(inner, scene.FrameSize.Value, "", element.Range, element.ZIndex.Value)
            : PlacedScene.CreateSound(inner, "", element.Range, element.ZIndex.Value);
        return element.Objects.Count > 1 || element.EnterTransition.Value is not null || element.ExitTransition.Value is not null
               || element.HasTrackMatte || !JsonNode.DeepEquals(Describe(content), Describe(plain.Objects[0]));

        static JsonObject Describe(EngineObject content)
        {
            JsonObject json = CoreSerializer.SerializeToJsonObject(content);
            foreach (string name in (string[])[nameof(ITimeMappedSource.OffsetPosition), nameof(IScenePlacement.InputValues)])
                json.Remove(name);
            RemoveIds(json);
            return json;
        }

        static void RemoveIds(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject obj:
                    obj.Remove(nameof(CoreObject.Id));
                    foreach ((_, JsonNode? member) in obj)
                        RemoveIds(member);
                    break;
                case JsonArray array:
                    foreach (JsonNode? item in array)
                        RemoveIds(item);
                    break;
            }
        }
    }
}
