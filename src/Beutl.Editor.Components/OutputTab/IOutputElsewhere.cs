namespace Beutl.Editor.Components.OutputTab;

// An output that another computer can make. Its files come back to this one.
internal interface IOutputElsewhere
{
    // Tells the computers apart, each of which makes one output at a time. Null while this one makes the output.
    string? ComputerKey { get; }

    string? ComputerName { get; }

    // Tells the output apart from all others, also after Beutl was started again.
    Guid Id { get; }

    // The other computer has everything that it needs from an earlier run, as when Beutl was started again. The next run goes on
    // with that export.
    bool WasSent { get; }

    // Completes when the other computer has everything that it needs, so that the project can close here.
    Task Sent { get; }

    // The run has ended here, as its editor closed, and the export goes on. Nothing has come of it yet.
    bool HasLeft { get; }

    // It was stopped with those that wait behind it.
    bool StopsQueue { get; }

    // Ends the run here, and lets the export go on.
    void Leave();
}
