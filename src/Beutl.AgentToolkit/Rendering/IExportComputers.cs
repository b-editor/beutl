using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Media;
using Beutl.Models;

namespace Beutl.AgentToolkit.Rendering;

/// <summary>Another computer of the user's account. State says why it cannot export now, when IsReady is false.</summary>
public sealed record ExportComputerOption(string Name, bool IsReady, string State);

/// <summary>The computers of the user's account that can export for this one.</summary>
public interface IExportComputers
{
    Task<IReadOnlyList<ExportComputerOption>> ListAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Has the other computer export, and completes when its file is in place here. onProgress gets what it is at and how much
    /// of the whole is done, from 0 to 1.
    /// </summary>
    Task<ComputerExportResult> ExportAsync(ComputerExportRequest request, Action<string, double> onProgress, CancellationToken cancellationToken);
}

/// <summary>What another computer is to export. The scene is a copy that belongs to the request.</summary>
public sealed class ComputerExportRequest
{
    internal ComputerExportRequest()
    {
    }

    internal string Computer { get; init; } = null!;

    internal SceneSnapshot.SceneCapture Scene { get; init; } = null!;

    internal Guid SceneId { get; init; }

    // The part of the scene, or null for all of it.
    internal TimeRange? Range { get; init; }

    // The oldest version of Beutl that reads the project.
    internal string MinAppVersion { get; init; } = null!;

    internal FontManager Fonts { get; init; } = null!;

    internal string OutputPath { get; init; } = null!;

    // Of this computer, with its settings. The other one looks for the same, or else for one that writes the same format.
    internal ControllableEncodingExtension Encoder { get; init; } = null!;

    internal JsonObject? Video { get; init; }

    internal JsonObject? Audio { get; init; }

    internal FrameFitMode Fit { get; init; }

    internal int Supersampling { get; init; } = 1;

    internal LoudnessTarget? Loudness { get; init; }

    // No file may be replaced by what comes back.
    internal bool KeepsExistingFiles { get; init; }
}

// File is the first of FileCount files.
public sealed record ComputerExportResult(string File, int FileCount = 1);
