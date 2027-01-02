using System.Globalization;
using Beutl.Editor.Html;
using Beutl.Editor.Services.Captions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Services;

namespace Beutl.Editor.Services;

internal sealed record SceneFileImportResult(
    ElementAddResult AddResult, int FirstCaptionIndex, IReadOnlyList<string> FilesWithSkippedCues)
{
    public Element? FirstCaption => AddResult.Items.Count > FirstCaptionIndex
        ? AddResult.Items[FirstCaptionIndex].PrimaryElement
        : null;
}

internal sealed class SceneFileImporter(
    IElementAdder adder,
    DecoderRegistry decoders,
    ObjectTemplateService templates,
    INotificationService notifications,
    Func<bool> hasFileSourceOverride,
    IEditorContext editor)
{
    private static readonly MediaTime s_defaultLength = MediaTime.FromSeconds(5);

    public async Task<SceneFileImportResult?> AddAsync(
        Scene scene,
        IReadOnlyList<string> files,
        MediaTime start,
        int layer,
        Point? position = null,
        Func<IReadOnlyList<CaptionTemplate>, Task<CaptionTemplate?>>? chooseCaptionTemplate = null,
        Func<ElementDescription, ElementDescription>? place = null,
        CancellationToken cancellationToken = default)
    {
        if (files.Count == 0) return null;

        // A drag starts with whichever file was grabbed, so base the layout on the names.
        var byName = StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.NumericOrdering);
        string[] ordered = [.. files.Distinct(StringComparer.Ordinal)
            .OrderBy(Path.GetFileName, byName)
            .ThenBy(static file => file, StringComparer.Ordinal)];
        string[] captions = [.. ordered.Where(CaptionFileImport.IsCaptionFile)];
        CaptionTemplate? captionTemplate = null;
        if (captions.Length > 0)
        {
            if (chooseCaptionTemplate is not null)
            {
                IReadOnlyList<CaptionTemplate> choices = CaptionFileImport.GetTemplates(templates);
                captionTemplate = choices.Count == 1 ? choices[0] : await chooseCaptionTemplate(choices);
                if (captionTemplate is null || !editor.IsEnabled.Value) return null;
            }
            else
            {
                captionTemplate = CaptionPresentationDefaults.CreateDefaultText(Strings.Subtitle_DefaultTemplate);
            }
        }

        // Template files and media containers may have to be opened to lay out the batch.
        string[] clipFiles = [.. ordered.Except(captions)];
        List<ElementDescription> descriptions = await Task.Run(
            () => CreateClipDescriptions(clipFiles, start, layer, position, cancellationToken),
            cancellationToken);
        if (descriptions.Count == 0 && captions.Length == 0)
        {
            // Let the element adder explain the refusal when no file is recognized.
            descriptions.Add(new ElementDescription(start, s_defaultLength, layer, new ElementSource.File(ordered[0]), Position: position));
        }

        if (editor.GetService(typeof(VideoFileRanges)) is VideoFileRanges ranges)
            descriptions = [.. descriptions.Select(description => WithChosenRange(description, ranges))];
        if (place is not null) descriptions = [.. descriptions.Select(place)];
        int firstCaptionIndex = descriptions.Count;
        IReadOnlyList<string> skippedCues = captionTemplate is null ? []
            : await CaptionFileImport.AppendDescriptionsAsync(
                scene, captions, descriptions, captionTemplate, notifications, cancellationToken);
        if (descriptions.Count == 0) return null;

        ElementAddResult result = await adder.AddAsync(descriptions, cancellationToken);
        return new SceneFileImportResult(result, firstCaptionIndex, skippedCues);
    }

    private static ElementDescription WithChosenRange(ElementDescription description, VideoFileRanges ranges)
        => description.Source is ElementSource.File file && ranges.Find(file.FileName) is { } range
            ? description with { SourceRange = (range.Time, range.FrameCount, range.FrameRate) }
            : description;

    public void ReportSkippedCues(IReadOnlyList<string> files)
    {
        foreach (string file in files)
        {
            notifications.ShowWarning(
                Strings.AddElement,
                string.Format(CultureInfo.CurrentCulture, Strings.SubtitleFile_SomeSkipped, Path.GetFileName(file)));
        }
    }

    private List<ElementDescription> CreateClipDescriptions(
        IReadOnlyList<string> files, MediaTime start, int layer, Point? position, CancellationToken cancellationToken)
    {
        var clips = new List<(string File, ObjectTemplateItem? Template)>();
        var sounds = new List<string>();
        var pages = new List<string>();
        IReadOnlyList<string> video = decoders.FileExtensions.RegisteredVideo;
        IReadOnlyList<string> audio = decoders.FileExtensions.RegisteredAudio;
        bool includeUnmatchedFiles = hasFileSourceOverride();
        int clipLayerCount = 0;
        foreach (string file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(Path.GetExtension(file), ".json", StringComparison.OrdinalIgnoreCase)
                && templates.TryLoadFromFile(file) is { } template
                && ElementTemplateResolver.CanCreateDescription(template))
            {
                clips.Add((file, template));
            }
            else if (HtmlCompositionFiles.IsHtml(file))
            {
                pages.Add(file);
            }
            else if (MediaFileMatcher.IsImage(file))
            {
                clips.Add((file, null));
            }
            else if (IsScene(file))
            {
                clips.Add((file, null));
                // As a video, it can have a sound of its own on the next layer.
                clipLayerCount = Math.Max(clipLayerCount, 2);
            }
            else if (MediaFileMatcher.Matches(file, video)
                     && (files.Count == 1 || !MediaFileMatcher.Matches(file, audio) || HoldsVideo(file, decoders)))
            {
                clips.Add((file, null));
                // A video's own sound uses the next layer.
                clipLayerCount = Math.Max(clipLayerCount, 2);
            }
            else if (MediaFileMatcher.Matches(file, audio))
            {
                sounds.Add(file);
            }
            else if (includeUnmatchedFiles)
            {
                // A package can replace the file handler and accept formats the built-in decoders do not know.
                clips.Add((file, null));
            }
        }

        if (clips.Count > 0)
            clipLayerCount = Math.Max(clipLayerCount, 1);

        var descriptions = new List<ElementDescription>(clips.Count + sounds.Count);
        foreach ((string file, ObjectTemplateItem? template) in clips)
        {
            ElementDescription description = template is null
                ? new ElementDescription(start, s_defaultLength, layer, new ElementSource.File(file), Position: position)
                : ElementTemplateResolver.CreateDescription(template, start, layer);
            descriptions.Add(description with { FollowsPrevious = true });
        }

        foreach (string page in pages)
        {
            descriptions.Add(CreatePageDescription(page, start, layer));
        }

        foreach (string sound in sounds)
        {
            descriptions.Add(new ElementDescription(start, s_defaultLength, checked(layer + clipLayerCount), new ElementSource.File(sound))
            {
                FollowsPrevious = true,
                PlaceOnSeparateAudioTrack = clips.Count > 0,
            });
        }
        return descriptions;
    }

    // An HTML file with clips of its own is a composition, which goes onto the timeline as the elements of its clips, at the
    // times that it gives them and above what the scene holds. Any other page is one element that draws it, from its own start.
    private static ElementDescription CreatePageDescription(string file, MediaTime start, int layer)
    {
        if (HasClips(file))
        {
            return new ElementDescription(start, null, layer, new ElementSource.File(file)) { StacksAboveScene = true };
        }

        return new ElementDescription(
            start,
            s_defaultLength,
            layer,
            new ElementSource.EngineObject(() => CreatePageClip(file)),
            Name: Path.GetFileNameWithoutExtension(file))
        {
            FollowsPrevious = true,
        };
    }

    // The file of a scene, which is put on the timeline as the scene of the project that it is.
    internal static bool IsScene(string file)
        => string.Equals(Path.GetExtension(file), ".scene", StringComparison.OrdinalIgnoreCase);

    internal static bool HasClips(string file)
    {
        try
        {
            // A page larger than a composition can be is one element, and reading it whole to find out what it has would cost more
            // than the page.
            if (IsLargerThanAComposition(file))
            {
                return false;
            }

            return HtmlCompositionReader.Read(File.ReadAllText(file)).Clips.Count > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The element adder reports a file that cannot be read.
            return false;
        }
    }

    internal static HtmlClip CreatePageClip(string file)
    {
        var clip = new HtmlClip { Source = { Value = HtmlSource.Open(file) } };
        // The variables are declared at the start of a page; a page larger than a composition can be is not read whole to find them.
        if (!IsLargerThanAComposition(file))
        {
            clip.SyncVariables(HtmlVariableDeclaration.ReadFile(file), removeUndeclared: true);
        }

        return clip;
    }

    // A file that cannot be told the size of is read, and reports why it cannot be.
    private static bool IsLargerThanAComposition(string file)
    {
        try
        {
            return new FileInfo(file).Length > HtmlCompositionPlanner.MaxFileBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Some containers, such as .webm, are registered for both video and audio.
    private static bool HoldsVideo(string file, DecoderRegistry decoders)
    {
        try
        {
            using var reader = MediaReader.Open(file, new MediaOptions(MediaMode.AudioVideo), decoders);
            return reader.HasVideo;
        }
        catch (Exception)
        {
            // The element adder reports a file that cannot be opened.
            return true;
        }
    }
}
