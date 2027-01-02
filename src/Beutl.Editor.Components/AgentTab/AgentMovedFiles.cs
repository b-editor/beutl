using Beutl.Agents;

namespace Beutl.Editor.Components.AgentTab;

// Where the files of a project went that renames moved while its threads went on. What was written before still names them by their
// old paths. Any thread can ask.
internal sealed class AgentMovedFiles
{
    // Each gives the new path of a file that one rename moved, or null.
    private volatile Func<string, string?>[] _moves = [];
    private bool _isOneMove;

    public bool IsEmpty => _moves.Length == 0;

    public void Add(Func<string, string?> map) => _moves = [.. _moves, map];

    // For what is kept up to date with each move in turn. A later move can have taken the file on before this one is applied, so the
    // file need not be found there.
    public static AgentMovedFiles OfOneMove(Func<string, string?> map) => new() { _moves = [map], _isOneMove = true };

    // The path that a file has now. One that is still there stays, and so does one that is found nowhere.
    public string Find(string path)
    {
        Func<string, string?>[] moves = _moves;
        if (moves.Length == 0 || string.IsNullOrEmpty(path) || path.StartsWith('\\') || path.StartsWith("//", StringComparison.Ordinal)
            || path.Contains('\0') || !Path.IsPathFullyQualified(path))
            return path;

        if (_isOneMove)
            return moves[0](path) ?? path;

        bool? exists = null;
        // The path can be of any time between the moves, so the latest ones are tried first.
        for (int first = moves.Length - 1; first >= 0; first--)
        {
            if (moves[first](path) is not { } moved)
                continue;
            exists ??= Path.Exists(path);
            if (exists == true)
                return path;
            for (int next = first + 1; next < moves.Length; next++)
                moved = moves[next](moved) ?? moved;
            if (Path.Exists(moved))
                return moved;
        }
        return path;
    }

    // The same list when nothing in it has moved.
    private IReadOnlyList<T>? Move<T>(IReadOnlyList<T>? items, Func<T, T> move) where T : class
    {
        if (IsEmpty || items is not { Count: > 0 })
            return items;
        T[] moved = [.. items.Select(item => item is null ? item! : move(item))];
        return moved.Where((item, index) => !ReferenceEquals(item, items[index])).Any() ? moved : items;
    }

    private string? FindOptional(string? path) => path is null ? null : Find(path);

    public IReadOnlyList<AgentUserAttachment>? Move(IReadOnlyList<AgentUserAttachment>? files)
        => Move(files, file => Find(file.Path) is var path && path != file.Path ? file with { Path = path } : file);

    public IReadOnlyList<AgentContextMention>? Move(IReadOnlyList<AgentContextMention>? mentions)
        => Move(mentions, mention => FindOptional(mention.Path) is var path && path != mention.Path ? mention with { Path = path } : mention);

    public IReadOnlyList<AgentReviewNote>? Move(IReadOnlyList<AgentReviewNote>? notes)
        => Move(notes, note => FindOptional(note.ImagePath) is var path && path != note.ImagePath ? note with { ImagePath = path } : note);

    public AgentUserMessage Move(AgentUserMessage message)
    {
        var files = Move(message.Attachments);
        var mentions = Move(message.Mentions);
        var notes = Move(message.Notes);
        return ReferenceEquals(files, message.Attachments) && ReferenceEquals(mentions, message.Mentions) && ReferenceEquals(notes, message.Notes)
            ? message : message with { Attachments = files, Mentions = mentions, Notes = notes };
    }

    public AgentDraft? Move(AgentDraft? draft)
    {
        if (draft is null)
            return null;
        var files = Move(draft.Attachments, file => Find(file.Path) is var path && path != file.Path ? file with { Path = path } : file)!;
        var mentions = Move(draft.Mentions);
        var notes = Move(draft.Notes);
        return ReferenceEquals(files, draft.Attachments) && ReferenceEquals(mentions, draft.Mentions) && ReferenceEquals(notes, draft.Notes)
            ? draft : draft with { Attachments = files, Mentions = mentions, Notes = notes };
    }
}
