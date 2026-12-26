using Beutl.RuntimeComponents;

namespace Beutl.Editor.Components.Helpers;

// What an installation is doing, and why it failed, in the language of the editor.
internal static class RuntimeComponentText
{
    public static string DescribeProgress(RuntimeComponentProgress progress) =>
        progress switch
        {
            { Text: { } text } => text,
            { Stage: RuntimeComponentInstallStage.Downloading } => Format(
                ComponentStrings.Downloading,
                FormatAmount(progress)
            ),
            { Stage: RuntimeComponentInstallStage.Verifying } => ComponentStrings.Verifying,
            { Stage: RuntimeComponentInstallStage.Extracting } => ComponentStrings.Extracting,
            { Stage: RuntimeComponentInstallStage.Finishing } => ComponentStrings.Finishing,
            _ => ComponentStrings.Preparing,
        };

    // The message of what has no words here, which is in the words of who threw it.
    public static string DescribeFailure(RuntimeComponentFailure failure) =>
        failure switch
        {
            { Kind: RuntimeComponentFailureKind.Offline, Host: { } host } => Format(
                ComponentStrings.FailureOffline,
                host
            ),
            { Kind: RuntimeComponentFailureKind.ServerError, Host: { } host, StatusCode: { } status } => Format(
                ComponentStrings.FailureServer,
                host,
                (int)status
            ),
            { Kind: RuntimeComponentFailureKind.Stalled, Host: { } host } => Format(
                ComponentStrings.FailureStalled,
                host
            ),
            { Kind: RuntimeComponentFailureKind.Damaged } => ComponentStrings.FailureDamaged,
            { Kind: RuntimeComponentFailureKind.DiskFull } => ComponentStrings.FailureDiskFull,
            { Kind: RuntimeComponentFailureKind.InUse } => ComponentStrings.FailureInUse,
            { Kind: RuntimeComponentFailureKind.Unsupported } => ComponentStrings.Unsupported,
            _ => failure.Message,
        };

    // In whole megabytes, and from a gigabyte on in tenths of one.
    public static string FormatSize(long bytes)
    {
        SizeUnit unit = SizeUnit.For(bytes);
        return $"{unit.Format(bytes)} {unit.Name}";
    }

    // "48 / 87 MB", both in the unit of the whole.
    private static string FormatAmount(RuntimeComponentProgress progress)
    {
        if (progress.BytesTotal is not { } total)
            return FormatSize(progress.BytesDone);
        SizeUnit unit = SizeUnit.For(total);
        return $"{unit.Format(progress.BytesDone)} / {unit.Format(total)} {unit.Name}";
    }

    private static string Format(string format, params object[] arguments) =>
        string.Format(CultureInfo.CurrentCulture, format, arguments);

    private readonly record struct SizeUnit(string Name, double Bytes, string NumberFormat)
    {
        public static SizeUnit For(long bytes) =>
            bytes switch
            {
                < 1 << 20 => new("KB", 1 << 10, "0"),
                < 1 << 30 => new("MB", 1 << 20, "0"),
                _ => new("GB", 1 << 30, "0.0"),
            };

        public string Format(long bytes) => (bytes / Bytes).ToString(NumberFormat, CultureInfo.CurrentCulture);
    }
}
