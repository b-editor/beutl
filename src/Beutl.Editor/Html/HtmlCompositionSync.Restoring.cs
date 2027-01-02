namespace Beutl.Editor.Html;

// Undo takes what an agent's turn did to a file back with the step that read it, and redo does it again. What a person does to a file with another
// program stays out of the history, and a file that somebody has written since keeps its text.
internal sealed partial class HtmlCompositionSync
{
    private readonly List<string> _keptFiles = [];

    /// <summary>
    /// The files whose text undo and redo have left as it is since this was last asked, because somebody else has written it. What is returned is
    /// forgotten.
    /// </summary>
    public IReadOnlyList<string> TakeKeptFiles()
    {
        lock (_gate)
        {
            string[] taken = [.. _keptFiles];
            _keptFiles.Clear();
            return taken;
        }
    }

    // For the step that is being made, which has read what an agent's turn did to the file.
    private void RecordText(Placement placement, string before, object versionBefore, string after)
    {
        object versionAfter = placement.Version;
        _host.Record(
            () => ReplaceText(placement, versionBefore, after, versionAfter),
            () => ReplaceText(placement, versionAfter, before, versionBefore));
    }

    // The file is written once undo or redo is through with the elements, before what it did to them is.
    private void ReplaceText(Placement placement, object expected, string text, object version)
    {
        if (_disposed)
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            placement.NoteReplay();
            if (ReferenceEquals(placement.Version, expected))
            {
                placement.Version = version;
                placement.Replacement = text;
            }
            else
            {
                placement.IsTextKept = true;
            }

            ScheduleFlushUnderGate();
        }
    }

    private void WriteReplacements(bool isReported)
    {
        Placement[] placements;
        lock (_gate)
        {
            // Undo can have taken the last elements of a composition out of the scene.
            placements =
            [
                .. _placements.Values.Concat(_retired.Select(retired => retired.Placement))
                    .Where(placement => placement.Replacement is not null || placement.IsTextKept),
            ];
        }

        foreach (Placement placement in placements)
        {
            if (placement.Replacement is { } text)
            {
                if (!TryReadText(placement, out string current))
                {
                    placement.Replacement = null;
                    continue;
                }

                // Another scene with the same composition can have put the text back already.
                bool isBack = string.Equals(current, text, StringComparison.Ordinal);
                if (!isBack && !string.Equals(current, placement.LastText, StringComparison.Ordinal))
                {
                    placement.Version = new object();
                    placement.IsTextKept = true;
                }
                else if (!isBack && !TryWriteText(placement, text, isReported))
                {
                    // The next write tries it again.
                    continue;
                }
                else
                {
                    placement.LastText = text;
                    placement.HasChangedElements = true;
                    placement.HasReplacedText = true;
                }

                placement.Replacement = null;
            }

            if (placement.IsTextKept)
            {
                placement.IsTextKept = false;
                lock (_gate)
                {
                    _keptFiles.Add(placement.Path);
                }

                _host.Report(new HtmlCompositionReport(placement.Path, HtmlCompositionReportKind.TextKept, []));
            }
        }
    }

    // The elements are those of the text by now. The sync learns what the text holds, such as which clips are new the next time.
    private void LearnReplacedText(Placement placement)
    {
        placement.HasReplacedText = false;
        if (placement.LastText is { } text && !HoldsOnlyCopies(placement))
        {
            ReconcileText(placement, text, historyName: null, arranges: placement.IsUndo != true);
        }
    }
}
