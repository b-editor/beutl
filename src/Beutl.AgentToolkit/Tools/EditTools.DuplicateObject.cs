using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Documents;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed partial class EditTools
{
    [McpServerTool(Name = "duplicate_object")]
    [Description("Duplicates one EngineObject with fresh Ids on every nested node and returns the Ids of the copy and of its Element. The copy becomes an Element of its own, drawn right over the original's Element for the same time, with the same transitions and matte and in the same groups. Elements drawn over the original stay over the copy, so their ZIndex can grow by one. For looks that composite a copy with the original, such as additive bloom, patch the returned copy (see get_effect_recipe \"additive-bloom\"). For a drawable nested in DrawableGroup.Children, use wrapInGroup=true to append the copy to its existing group; patch the returned copy ID at its actual nested path from read_document, preserving parent groups. For a drawable directly in an Element, wrapInGroup=true moves the original and the copy into a new DrawableGroup there. To duplicate whole Elements with what their groups hold, use duplicate_elements.")]
    public ToolResult<DuplicateObjectResponse> DuplicateObject(
        [Description("Id of the object to duplicate. wrapInGroup=false searches direct Element.Objects entries; wrapInGroup=true also searches drawables nested inside DrawableGroup.Children.")]
        string objectId,
        [Description("Optional owning Element Id to scope the search; omit to search every element for objectId.")]
        string? elementId = null,
        [Description("When true, wrap the original drawable and the new copy in a DrawableGroup inside the same Element. If the source drawable is already inside a DrawableGroup, the copy is appended to that existing group instead. When false, the copy gets an Element of its own.")]
        bool wrapInGroup = false,
        CancellationToken cancellationToken = default)
    {
        return Execute(() =>
        {
            IEditingSession session = sessions.RequireSession();
            // Locate, read and clone the source and mutate all on the session dispatcher, so that a LiveEditor duplicate does not
            // traverse the UI-owned scene on the MCP request thread.
            return session.EditOnSession(
                () => wrapInGroup
                    ? DuplicateObjectIntoDrawableGroup(session, objectId, elementId)
                    : DuplicateObjectAsElement(session, objectId, elementId),
                cancellationToken);
        });
    }

    private static DuplicateObjectResponse DuplicateObjectAsElement(IEditingSession session, string objectId, string? elementId)
    {
        (Scene scene, DuplicateObjectLocation location) = FindUnlockedObject(session, objectId, elementId);
        if (location.ParentGroup is not null)
        {
            throw ReconcileException.Rejected(
                $"Object '{objectId}' is inside a DrawableGroup, not directly in an Element.",
                objectId,
                "Use wrapInGroup=true to append the copy to that group.");
        }

        (Element Element, EngineObject Object) copy = default;
        session.History.ExecuteInTransaction(
            () => copy = DuplicateHelper.AddCopyOf(scene, location.Element, location.Source), CommandNames.DuplicateElement);
        session.MarkDirtyIfFileSession();
        var createdIds = new List<AppliedEntityId>();
        JsonObject json = CoreSerializer.SerializeToJsonObject(
            copy.Element,
            DocumentAdapter.CreateOptions(scene) with { BaseUri = DeclarativeDocumentApplier.ResolveBaseUri(copy.Element) });
        AddCreatedIds(json, "$/Elements", createdIds, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        return new DuplicateObjectResponse(
            true, copy.Element.Id.Value.ToString(), copy.Object.Id.Value.ToString(), createdIds);
    }

    private static (Scene Scene, DuplicateObjectLocation Location) FindUnlockedObject(
        IEditingSession session, string objectId, string? elementId)
    {
        if (session.Root is not Scene scene)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                "duplicate_object requires a scene editing session.",
                objectId));
        }

        (Guid sourceId, Guid? scopedElementId) = ParseDuplicateTarget(objectId, elementId);
        DuplicateObjectLocation location = FindObjectLocation(scene, sourceId, scopedElementId, objectId);
        // The scene is mutated directly instead of through the reconciler, so this checks the lock the reconciler's plan
        // checks for every other edit. It also refuses an element that could not be fully loaded: a duplicate is never a
        // repair, so a change of that element would not be saved, and its copy would lack what it lost.
        if (scene.IsElementLocked(location.Element))
        {
            throw new ReconcileException(Reconciler.CreateLockedElementError(scene, location.Element, objectId));
        }

        return (scene, location);
    }

    private static DuplicateObjectResponse DuplicateObjectIntoDrawableGroup(
        IEditingSession session,
        string objectId,
        string? elementId)
    {
        (_, DuplicateObjectLocation location) = FindUnlockedObject(session, objectId, elementId);
        Drawable source = RequireWrappableDrawable(location, objectId);

        // The editor's copy: Ids of its own, its own file-backed objects and renewed values.
        ObjectRegenerator.Regenerate(source, source.GetType(), out ICoreSerializable copy);
        var clone = (Drawable)copy;
        DrawableGroup group;
        PortalObject? portal = null;

        void Mutate()
        {
            if (location.ParentGroup is { } parentGroup)
            {
                group = parentGroup;
                parentGroup.Children.Add(clone);
                return;
            }

            int sourceIndex = location.Element.Objects.IndexOf(location.Source);
            if (sourceIndex < 0)
            {
                throw StaleObject(objectId);
            }

            group = new DrawableGroup
            {
                Name = { Value = string.IsNullOrWhiteSpace(source.Name.Value)
                    ? "Drawable bloom group"
                    : $"{source.Name.Value} bloom group" }
            };

            location.Element.InsertObject(sourceIndex, group);
            portal = location.Element.Objects[sourceIndex] as PortalObject;
            location.Element.Objects.Remove(location.Source);
            group.Children.Add(source);
            group.Children.Add(clone);
        }

        group = null!;
        // Already on the session dispatcher (see DuplicateObject), so the transaction runs here.
        session.History.ExecuteInTransaction(Mutate, "Agent duplicate object");
        session.MarkDirtyIfFileSession();

        List<AppliedEntityId> createdIds = CreateWrapCreatedIds(location, portal, group, clone);
        return new DuplicateObjectResponse(
            true,
            location.Element.Id.Value.ToString(),
            clone.Id.Value.ToString(),
            createdIds,
            group.Id.Value.ToString());
    }

    private static (Guid SourceId, Guid? ScopedElementId) ParseDuplicateTarget(string objectId, string? elementId)
    {
        if (!Guid.TryParse(objectId, out Guid sourceId))
        {
            throw StaleObject(objectId);
        }

        Guid? scopedElementId = null;
        if (!string.IsNullOrWhiteSpace(elementId))
        {
            if (!Guid.TryParse(elementId, out Guid parsedElementId))
            {
                throw StaleObject(objectId);
            }

            scopedElementId = parsedElementId;
        }

        return (sourceId, scopedElementId);
    }

    private static Drawable RequireWrappableDrawable(DuplicateObjectLocation location, string objectId)
    {
        if (location.Source is not Drawable source)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"Object '{objectId}' is not a Drawable and cannot be wrapped in a DrawableGroup.",
                objectId,
                "Use wrapInGroup only for drawable objects such as TextBlock, RectShape, SourceImage, or SourceVideo."));
        }

        if (location.ParentGroup is null && source is IFlowOperator)
        {
            // A flow operator placed directly on its element is preceded by its own paired portal.
            // Wrapping it moves the operator into a new group but leaves that portal behind, orphaned;
            // wrap one of its child drawables (or move it to another element) instead.
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                $"Object '{objectId}' is a flow operator on its element, so wrapping it in a new group would orphan its existing portal.",
                objectId,
                "Duplicate one of its child drawables with wrapInGroup, or move it into another element without wrapping."));
        }

        return source;
    }

    // The portal and group exist only when the source sat directly on its element; a source already
    // inside a group only gains the clone.
    private static List<AppliedEntityId> CreateWrapCreatedIds(
        DuplicateObjectLocation location,
        PortalObject? portal,
        DrawableGroup group,
        Drawable clone)
    {
        var createdIds = new List<AppliedEntityId>();
        if (portal is not null)
        {
            createdIds.Add(CreateAppliedEntityId(portal, DirectObjectPath(location.Element, portal)));
        }

        string groupPath = location.ParentGroupPath ?? DirectObjectPath(location.Element, group);
        if (location.ParentGroup is null)
        {
            createdIds.Add(CreateAppliedEntityId(group, groupPath));
        }

        createdIds.Add(CreateAppliedEntityId(clone, $"{groupPath}/Children[Id={clone.Id.Value}]"));
        return createdIds;
    }

    private static AppliedEntityId CreateAppliedEntityId(CoreObject obj, string path)
    {
        return new AppliedEntityId(
            obj.Id.Value.ToString(),
            path,
            IdentityHelper.WriteDiscriminator(obj.GetType()),
            string.IsNullOrWhiteSpace(obj.Name.Value) ? null : obj.Name.Value);
    }

    private static string DirectObjectPath(Element element, CoreObject obj)
        => $"$/Elements[Id={element.Id.Value}]/Objects[Id={obj.Id.Value}]";

    private static DuplicateObjectLocation FindObjectLocation(
        Scene scene,
        Guid objectId,
        Guid? elementId,
        string objectIdText)
    {
        foreach (Element element in scene.Children)
        {
            if (elementId is not null && element.Id.Value != elementId)
            {
                continue;
            }

            foreach (EngineObject obj in element.Objects)
            {
                if (obj.Id.Value == objectId)
                {
                    return new DuplicateObjectLocation(element, obj, null);
                }

                if (obj is DrawableGroup group
                    && TryFindObjectInDrawableGroup(
                        element,
                        group,
                        DirectObjectPath(element, group),
                        objectId,
                        out DuplicateObjectLocation? location))
                {
                    return location;
                }
            }
        }

        throw StaleObject(objectIdText);
    }

    private static bool TryFindObjectInDrawableGroup(
        Element element,
        DrawableGroup group,
        string groupPath,
        Guid objectId,
        [NotNullWhen(true)] out DuplicateObjectLocation? location)
    {
        foreach (Drawable child in group.Children)
        {
            if (child.Id.Value == objectId)
            {
                location = new DuplicateObjectLocation(element, child, group, groupPath);
                return true;
            }

            if (child is DrawableGroup childGroup
                && TryFindObjectInDrawableGroup(
                    element, childGroup, $"{groupPath}/Children[Id={childGroup.Id.Value}]", objectId, out location))
            {
                return true;
            }
        }

        location = null;
        return false;
    }

    private static ReconcileException StaleObject(string objectId)
    {
        return new ReconcileException(new ToolError(
            ErrorCode.StaleHandle,
            $"No object with Id '{objectId}' exists in a timeline element.",
            objectId));
    }
}
