using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Beutl.Serialization;
using Beutl.Services.ProjectSync;

namespace Beutl.Services.ComputerExports;

// How another computer has set up an export that is made here. Video and Audio are the settings of its encoder.
internal sealed record HostedExportSettings(
    string FileName, RemoteComputerExportFormat Format, JsonElement? Video, JsonElement? Audio, string FrameFit, int Supersampling, long? SizeLimit,
    LoudnessTarget? Loudness)
{
    // What the other computer asks for, unless it is none that this one gives a sound.
    public static LoudnessTarget? ReadLoudness(double? lufs, double? peakLimit)
        => lufs is { } loudness && LoudnessTarget.IsLoudness(loudness)
            ? new LoudnessTarget(loudness, peakLimit is { } limit && LoudnessTarget.IsPeakLimit(limit) ? limit : LoudnessTarget.DefaultPeakLimitDb)
            : null;
}

// A file that an export reads. Streams is what it needs of a media file.
internal sealed record HostedExportFile(string Path, MediaMode? Streams);

// What an export for another computer is made from.
internal abstract class HostedExportSource(HostedExportSettings settings)
{
    // Decoders can be short of memory, or of the graphics card.
    protected const int MaxDecoders = MediaCheck.MaxDecoders;

    public HostedExportSettings Settings => settings;

    // The scene from the start to the end of what is exported, with its fonts, which can be those of fonts too. On a worker, and once.
    public abstract (Scene Scene, FontManager Fonts) Open(FontManager fonts);

    // The names of those that cannot be read here. files has all that the export reads.
    public abstract IEnumerable<string> FindUnreadable(IReadOnlyList<HostedExportFile> files, DecoderRegistry decoders, CancellationToken cancellationToken);
}

// A scene of this computer, as it was when the other one has asked for the export.
internal sealed class OwnScene(HostedExportSettings settings, SceneSnapshot.SceneCapture capture, RemoteComputerExportRange? range)
    : HostedExportSource(settings)
{
    // Stands for the export, so that it is not made again for another request as long as the scene and the files that it reads are
    // the same. Looks at the drive, so not on the thread of the window.
    public static RemoteContent Identify(RemoteComputerExportSceneParams parameters, SceneSnapshot.SceneCapture capture, IEnumerable<string> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long size = 0;
        Add(parameters with { Request = default });
        AddObject(capture.Scene);
        foreach (SceneSnapshot.CapturedObject reference in capture.References) AddObject(reference.Json);
        // Expressions can read these.
        Add(capture.Project.Name.Value);
        Add(capture.Project.Variables.Value);
        // The scene stays the same when a page is edited, or a sound is made anew under its name.
        foreach (string file in files.SelectMany(file => ProjectReader.FindNeighbours(file).Append(file)).Distinct().Order(StringComparer.Ordinal))
        {
            Add(file);
            Add(FileStamp.Of(file));
        }

        return new RemoteContent(Convert.ToHexStringLower(hash.GetHashAndReset()), size);

        // Without the fingerprints of the media of a scene. They come from the background some time after it was opened, and only help to
        // find a file that has moved.
        void AddObject(JsonObject obj) => Add(obj.Where(member => member.Key != MediaFingerprintFile.SceneProperty).ToArray());

        void Add<T>(T part)
        {
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(part, RemoteJson.Options);
            hash.AppendData(json);
            size += json.Length;
        }
    }

    // What is exported of the scene.
    public static TimeRange GetRange(Scene scene, RemoteComputerExportRange? range) => range is null
        ? new TimeRange(scene.Start.Value, scene.Duration.Value)
        : new TimeRange(scene.Start.Value + MediaTime.FromSeconds(range.Start), MediaTime.FromSeconds(range.Length));

    public override (Scene Scene, FontManager Fonts) Open(FontManager fonts)
    {
        Scene scene = SceneSnapshot.Materialize(capture);
        TimeRange exported = GetRange(scene, range);
        (scene.Start.Value, scene.Duration.Value) = (exported.Start, exported.Duration);
        // Its project can be closed meanwhile, and takes its own along.
        FontManager own = fonts.Fork();
        own.LoadProjectFonts(capture.Project);
        return (scene, own);
    }

    // The export would leave them out, and nobody would be told on the other computer.
    public override IEnumerable<string> FindUnreadable(IReadOnlyList<HostedExportFile> files, DecoderRegistry decoders, CancellationToken cancellationToken)
        => files.AsParallel().WithDegreeOfParallelism(MaxDecoders).WithCancellation(cancellationToken)
            .Where(file => !File.Exists(file.Path) || (file.Streams is { } streams && !MediaCheck.CanOpen(decoders, file.Path, streams)))
            .Select(file => Path.GetFileName(file.Path));
}

// A project that the other computer has sent, in the folder of the export: its files under the names that the project has for them.
internal sealed class SentProject(RemoteComputerExportJob job, string folder)
    : HostedExportSource(new HostedExportSettings(
        job.FileName, job.Format, job.VideoSettings, job.AudioSettings, job.FrameFit, job.Supersampling, job.SizeLimit,
        HostedExportSettings.ReadLoudness(job.Loudness, job.PeakLimit)))
{
    private const int MaxMessages = 10;

    // ContentsChanged when some of the files have not been sent.
    public static SentProject Read(RemoteContentStore contents, RemoteContent content, string folder)
    {
        if (!content.IsValid || !contents.Contains(content)) throw Missing([content]);

        RemoteComputerExportJob? job;
        try
        {
            using FileStream stream = File.OpenRead(contents.GetPath(content));
            job = JsonSerializer.Deserialize<RemoteComputerExportJob>(stream, RemoteJson.Options);
        }
        catch (JsonException ex)
        {
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, ex.Message);
        }

        if (job is null || job.Files.Any(file => !file.Content.IsValid))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The job of the export is not valid.");
        RemoteContent[] missing = [.. job.Files.Select(file => file.Content).Where(file => !contents.Contains(file)).Distinct()];
        return missing.Length == 0 ? new SentProject(job, folder) : throw Missing(missing);
    }

    public static RemoteRpcException Missing(IReadOnlyList<RemoteContent> contents) => new(
        RemoteErrorCodes.ContentsChanged, "The host does not have all the files of the export.",
        RemoteJson.ToElement(new RemoteContentsChanged([.. contents.Take(RemoteContentList.MaxCount).Select(content => content.Sha256)])));

    // Puts the files where the project expects them.
    public void Place(RemoteContentStore contents)
    {
        foreach (RemoteComputerExportFile file in job.Files)
        {
            string path = FindFile(file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // The project knows its files by name, and the store by their contents. The file stays while the export needs it,
            // whatever becomes of the store.
            FileCopies.Link(contents.GetPath(file.Content), path);
        }
    }

    // The path comes from the other computer, whose system may allow names that this one does not.
    private string FindFile(string path)
    {
        string[] parts = path.Split('/');
        if (Array.Exists(parts, part => part is "" or "." or ".." || part.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new ComputerExportException(new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Media, [path]));
        return Path.Combine([folder, .. parts]);
    }

    // Without what the project cannot be read with, such as an extension, the video would come out different and nobody would be told.
    public override (Scene Scene, FontManager Fonts) Open(FontManager fonts)
    {
        var folders = new SharedMediaFolders([new(RemoteComputerExportJob.FolderName, folder)], Path.Combine(Path.GetDirectoryName(folder)!, "elsewhere"));
        using (SharedMediaFolders.Use(folders))
        using (DeserializationIncidents.Capture capture = DeserializationIncidents.BeginCapture())
        {
            Project project = CoreSerializer.RestoreFromUri<Project>(UriHelper.CreateFromPath(FindFile(job.Project)));
            HashSet<Guid?> unreadable = [.. job.Unreadable ?? []];
            DeserializationIncidents.DeserializationIncident[] incidents =
                [.. capture.Incidents.Where(incident => !unreadable.Contains(incident.ObjectId))];
            if (incidents.Length > 0) throw new ComputerExportException(Describe(incidents));

            // An application of its own keeps the expressions of the project from reaching the projects that are open here.
            _ = new BeutlApplication { Projects = { project } };
            Scene scene = project.Items.OfType<Scene>().FirstOrDefault(scene => scene.Id.Value == job.Scene)
                ?? throw new InvalidDataException("The project of the export does not have its scene.");
            // The fonts that came with the project go before those of this computer.
            FontManager own = fonts.Fork();
            own.LoadExportFonts(project, job.Fonts is { } known ? ReadFonts(known) : null);
            return (scene, own);
        }
    }

    private static RemoteComputerExportProblem Describe(DeserializationIncidents.DeserializationIncident[] incidents)
    {
        (string? Type, string? Message)[] objects =
        [
            .. incidents.Select(incident => (
                incident.TypeName ?? (incident.Fallback?.TryGetTypeName(out string? name) == true ? name : null),
                incident.Message ?? incident.Fallback?.ErrorMessage)),
        ];
        string[] unknown = [.. objects.Select(obj => obj.Type).OfType<string>().Where(type => TypeFormat.ToType(type) is null).Distinct()];
        return unknown.Length > 0
            ? new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Types, unknown)
            : new RemoteComputerExportProblem(RemoteComputerExportProblemKind.Other,
                Message: string.Join('\n', objects.Select(obj => $"{obj.Type}: {obj.Message}").Distinct().Take(MaxMessages)));
    }

    private static ExportFonts ReadFonts(RemoteComputerExportFonts fonts) => new(
        fonts.Faces.DistinctBy(face => face.Name).ToDictionary(face => face.Name, face => new Typeface(
            new FontFamily(face.Family), Enum.TryParse(face.Style, out FontStyle style) ? style : FontStyle.Normal, (FontWeight)face.Weight)),
        new FontFamily(fonts.Default), [.. fonts.Fallback.Select(name => new FontFamily(name))], fonts.Emoji is { } emoji ? new FontFamily(emoji) : null);

    // What the other computer reads has to open here too, where the system can have other codecs.
    public override IEnumerable<string> FindUnreadable(IReadOnlyList<HostedExportFile> files, DecoderRegistry decoders, CancellationToken cancellationToken) =>
    [
        // A file of this computer that happens to be where the project looks is not the one that was meant.
        .. files.Select(file => file.Path).Where(path => RemoteFilePaths.IsOutside(folder, path)).Select(path => Path.GetFileName(path)),
        .. ExportSourceValidator.GetMissingPaths(files.Select(file => file.Path).ToHashSet()).Select(path => Path.GetRelativePath(folder, path).Replace(Path.DirectorySeparatorChar, '/')),
        .. job.Files.Where(file => file.Streams is not null)
            .AsParallel().WithDegreeOfParallelism(MaxDecoders).WithCancellation(cancellationToken)
            .Where(file => Enum.TryParse(file.Streams, out MediaMode streams) && !MediaCheck.CanOpen(decoders, FindFile(file.Path), streams))
            .Select(file => file.Path),
    ];
}
