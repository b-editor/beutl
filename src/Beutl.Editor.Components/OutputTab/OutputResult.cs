using System.Text.Json.Nodes;

namespace Beutl.Editor.Components.OutputTab;

internal enum OutputEnd
{
    Finished,
    Stopped,
    Failed,
}

// What came of the last run of an output, which is saved with it. File is the first one it wrote, where the output names it, and
// Bytes the size of all of them.
internal sealed record OutputResult(OutputEnd End, DateTimeOffset At, TimeSpan Took, string? File = null, long Bytes = 0)
{
    // Why it failed, for the user, and what the exception said where that is something else.
    public string? Error { get; init; }

    public string? Detail { get; init; }

    // It failed over the folder that it writes to, so another one helps.
    public bool IsFolderAtFault { get; init; }

    // The name of the computer that made it, or null for this one.
    public string? Computer { get; init; }

    // How much of Took went into preparing what the render draws with, which says nothing of how fast it renders.
    public TimeSpan Preparation { get; init; }

    // The loudness in LUFS that the sound was given, or null where it was left as it is mixed.
    public double? Loudness { get; init; }

    // The chapters that the file got, as a description on a video site lists them, or null where it got none.
    public string? Chapters { get; init; }

    // error is what to tell the user, or null for what the exception says. detail goes with it.
    public static OutputResult OfFailure(Exception failure, DateTimeOffset at, TimeSpan took, string? error, string? detail = null)
    {
        error ??= failure.Message;
        return new OutputResult(OutputEnd.Failed, at, took)
        {
            Error = error,
            Detail = detail ?? (failure.Message == error ? null : failure.Message),
            IsFolderAtFault = OutputFailureText.IsFolderAtFault(failure),
        };
    }

    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            [nameof(End)] = End.ToString(),
            [nameof(At)] = At.ToString("O", CultureInfo.InvariantCulture),
            [nameof(Took)] = Took.ToString("c", CultureInfo.InvariantCulture),
        };
        if (File is not null) json[nameof(File)] = File;
        if (Bytes > 0) json[nameof(Bytes)] = Bytes;
        if (Error is not null) json[nameof(Error)] = Error;
        if (Detail is not null) json[nameof(Detail)] = Detail;
        if (IsFolderAtFault) json[nameof(IsFolderAtFault)] = true;
        if (Computer is not null) json[nameof(Computer)] = Computer;
        if (Preparation > TimeSpan.Zero) json[nameof(Preparation)] = Preparation.ToString("c", CultureInfo.InvariantCulture);
        if (Loudness is { } loudness) json[nameof(Loudness)] = loudness;
        if (Chapters is not null) json[nameof(Chapters)] = Chapters;
        return json;
    }

    // Null when the file holds none, or one that cannot be read: the output then counts as one that never ran.
    public static OutputResult? FromJson(JsonNode? node)
    {
        try
        {
            if (node is not JsonObject json || !Enum.TryParse(json[nameof(End)]?.GetValue<string>(), out OutputEnd end)) return null;

            return new OutputResult(
                end,
                DateTimeOffset.Parse(json[nameof(At)]!.GetValue<string>(), CultureInfo.InvariantCulture),
                TimeSpan.ParseExact(json[nameof(Took)]!.GetValue<string>(), "c", CultureInfo.InvariantCulture),
                json[nameof(File)]?.GetValue<string>(),
                json[nameof(Bytes)]?.GetValue<long>() ?? 0)
            {
                Error = json[nameof(Error)]?.GetValue<string>(),
                Detail = json[nameof(Detail)]?.GetValue<string>(),
                IsFolderAtFault = json[nameof(IsFolderAtFault)]?.GetValue<bool>() ?? false,
                Computer = json[nameof(Computer)]?.GetValue<string>(),
                Preparation = json[nameof(Preparation)]?.GetValue<string>() is { } preparation
                    ? TimeSpan.ParseExact(preparation, "c", CultureInfo.InvariantCulture)
                    : TimeSpan.Zero,
                Loudness = json[nameof(Loudness)]?.GetValue<double>(),
                Chapters = json[nameof(Chapters)]?.GetValue<string>(),
            };
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or NullReferenceException or OverflowException)
        {
            return null;
        }
    }
}

// An output context that knows more of its last run than the file it was to write.
internal interface IOutputRunReport
{
    // The first file that the last run wrote, with the size of all of them, or null when it wrote none.
    (string File, long Bytes)? Written { get; }

    // What to tell the user of a failure, or null for what the exception says.
    string? DescribeFailure(Exception failure);

    // What goes with it, or null for what the exception says when that is something else.
    string? DescribeDetail(Exception failure) => null;

    // How long the last run prepared before it rendered.
    TimeSpan Preparation => default;

    // The loudness in LUFS that the last run gave its sound, or null when it left it alone.
    double? Loudness => null;

    // The list of the chapters that the last run put into its file, or null when there were none.
    string? Chapters => null;
}

// Failures that every output can run into, in the words of the user.
internal static class OutputFailureText
{
    public static string? Describe(Exception failure) => failure switch
    {
        UnauthorizedAccessException => ExportStrings.Failure_Denied,
        DirectoryNotFoundException => ExportStrings.Failure_NoFolder,
        _ when IsDiskFull(failure) => ExportStrings.Failure_DiskFull,
        _ => null,
    };

    public static bool IsFolderAtFault(Exception failure) => Describe(failure) is not null;

    // ERROR_DISK_FULL and ERROR_HANDLE_DISK_FULL on Windows, ENOSPC on Linux and macOS.
    public static bool IsDiskFull(Exception failure)
        => failure is IOException && (OperatingSystem.IsWindows()
            ? failure.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027)
            : failure.HResult == 28);
}
