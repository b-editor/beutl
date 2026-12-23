using Beutl.ProjectSystem;

namespace Beutl.Editor.Services;

/// <summary>
/// Structural commands that mutate the scene graph (<c>Scene.Children</c> /
/// <c>Scene.Groups</c>). Distinct from <see cref="IElementAttributeService"/>:
/// these use a per-call history command name. Each method commits at most one entry for what it changes.
/// An edit still pending at a call keeps a history entry of its own, and inside
/// <see cref="HistoryManager.ExecuteInTransaction"/> a call joins that transaction.
/// </summary>
public interface IElementStructureService
{
    void Delete(Scene scene, IReadOnlyList<Element> elements, bool ripple = false);

    void Split(Scene scene, IReadOnlyList<Element> targets, MediaTime at);

    void Group(Scene scene, IReadOnlyCollection<Guid> ids);

    void Ungroup(Scene scene, IReadOnlyCollection<Guid> ids);
}
