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
using Beutl.ProjectSystem;
using Beutl.Serialization;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Tools;

public sealed partial class EditTools
{
    [McpServerTool(Name = "duplicate_object")]
    [Description(
        "Duplicates one EngineObject with fresh Ids on every nested node and returns the new object's Id. With wrapInGroup=false, the source must be a direct Element.Objects entry and the copy is appended there. For new grouped effects such as additive bloom, prefer this mode and arrange [original, copy, PortalObject(Count=0, Clear=false), DrawableGroup] with empty group Children, or use captured timeline layers. Isolate unrelated content in separate Elements outside the portal span, preserving timing and draw order. For a drawable already nested in DrawableGroup.Children, use wrapInGroup=true to append the copy to its existing group; patch the returned copy ID at its actual nested path from read_document, preserving parent groups. For a direct drawable, wrapInGroup=true creates a nested group around the source and copy. See get_effect_recipe \"additive-bloom\"."
    )]
    public ToolResult<DuplicateObjectResponse> DuplicateObject(
        [Description(
            "Id of the object to duplicate. wrapInGroup=false searches direct Element.Objects entries; wrapInGroup=true also searches drawables nested inside DrawableGroup.Children."
        )]
            string objectId,
        [Description("Optional owning Element Id to scope the search; omit to search every element for objectId.")]
            string? elementId = null,
        [Description(
            "When true, wrap the original drawable and the new copy in a DrawableGroup inside the same Element. If the source drawable is already inside a DrawableGroup, the copy is appended to that existing group instead."
        )]
            bool wrapInGroup = false,
        CancellationToken cancellationToken = default
    )
    {
        return Execute(() =>
        {
            IEditingSession session = sessions.RequireSession();
            if (wrapInGroup)
            {
                // Locate/read/clone the source and mutate all on the session dispatcher so a
                // LiveEditor wrap does not traverse the UI-owned scene on the MCP request thread.
                return session.EditOnSession(
                    () => DuplicateObjectIntoDrawableGroup(session, objectId, elementId),
                    cancellationToken
                );
            }

            // Read the source document, clone, and plan/apply all inside the reconcile dispatch so a
            // LiveEditor duplicate does not read the UI-owned scene on the MCP request thread.
            string elementId2 = string.Empty;
            string copyId = string.Empty;
            ReconcileResult result = ReconcilerFor(session)
                .ApplyFromCurrent(
                    session,
                    desired =>
                    {
                        (JsonObject element, JsonArray objects, JsonObject source) = FindObjectInElements(
                            desired,
                            objectId,
                            elementId
                        );
                        elementId2 = ReadId(element) ?? string.Empty;
                        JsonObject copy = CopyObject(session.Root, elementId2, ReadId(source) ?? objectId);
                        copyId = ReadId(copy) ?? string.Empty;
                        objects.Add(copy);
                        return (desired, CollectionReconciler.CollectIds(copy));
                    },
                    cancellationToken
                );

            return new DuplicateObjectResponse(
                result.Plan.Valid,
                elementId2,
                copyId,
                CreateCreatedIdSummary(result.Plan)
            );
        });
    }

    private static DuplicateObjectResponse DuplicateObjectIntoDrawableGroup(
        IEditingSession session,
        string objectId,
        string? elementId
    )
    {
        if (session.Root is not Scene scene)
        {
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.ValidationRejected,
                    "duplicate_object wrapInGroup requires a scene editing session.",
                    objectId
                )
            );
        }

        (Guid sourceId, Guid? scopedElementId) = ParseDuplicateTarget(objectId, elementId);
        DuplicateObjectLocation location = FindObjectLocation(scene, sourceId, scopedElementId, objectId);
        // This path mutates the scene directly instead of through the reconciler, so it checks the
        // lock the reconciler's plan checks for every other edit. It also refuses an element that could
        // not be fully loaded: wrapping is never a repair, so the change would not be saved.
        if (scene.IsElementLocked(location.Element))
        {
            throw new ReconcileException(Reconciler.CreateLockedElementError(scene, location.Element, objectId));
        }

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
                Name =
                {
                    Value = string.IsNullOrWhiteSpace(source.Name.Value)
                        ? "Drawable bloom group"
                        : $"{source.Name.Value} bloom group",
                },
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
            group.Id.Value.ToString()
        );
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
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Object '{objectId}' is not a Drawable and cannot be wrapped in a DrawableGroup.",
                    objectId,
                    "Use wrapInGroup only for drawable objects such as TextBlock, RectShape, SourceImage, or SourceVideo."
                )
            );
        }

        if (location.ParentGroup is null && source is IFlowOperator)
        {
            // A flow operator placed directly on its element is preceded by its own paired portal.
            // Wrapping it moves the operator into a new group but leaves that portal behind, orphaned;
            // wrap one of its child drawables (or move it to another element) instead.
            throw new ReconcileException(
                new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Object '{objectId}' is a flow operator on its element, so wrapping it in a new group would orphan its existing portal.",
                    objectId,
                    "Duplicate one of its child drawables with wrapInGroup, or move it into another element without wrapping."
                )
            );
        }

        return source;
    }

    // The portal and group exist only when the source sat directly on its element; a source already
    // inside a group only gains the clone.
    private static List<AppliedEntityId> CreateWrapCreatedIds(
        DuplicateObjectLocation location,
        PortalObject? portal,
        DrawableGroup group,
        Drawable clone
    )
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

    // The editor's copy of an element's object, written as the document writes the element's objects.
    private static JsonObject CopyObject(CoreObject root, string elementId, string objectId)
    {
        Element element = ((Scene)root).Children.First(item => item.Id.Value == Guid.Parse(elementId));
        EngineObject source = element.Objects.First(item => item.Id.Value == Guid.Parse(objectId));
        ObjectRegenerator.Regenerate(source, source.GetType(), out ICoreSerializable copy);
        // Written as flick counts, so the copy keeps exact times, as the editor's duplicates do.
        return CoreSerializer.SerializeToJsonObject(
            copy,
            DocumentAdapter.CreateOptions(root) with
            {
                BaseUri = DeclarativeDocumentApplier.ResolveBaseUri(element),
            }
        );
    }

    private static AppliedEntityId CreateAppliedEntityId(CoreObject obj, string path)
    {
        return new AppliedEntityId(
            obj.Id.Value.ToString(),
            path,
            IdentityHelper.WriteDiscriminator(obj.GetType()),
            string.IsNullOrWhiteSpace(obj.Name.Value) ? null : obj.Name.Value
        );
    }

    private static string DirectObjectPath(Element element, CoreObject obj) =>
        $"$/Elements[Id={element.Id.Value}]/Objects[Id={obj.Id.Value}]";

    private static DuplicateObjectLocation FindObjectLocation(
        Scene scene,
        Guid objectId,
        Guid? elementId,
        string objectIdText
    )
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

                if (
                    obj is DrawableGroup group
                    && TryFindObjectInDrawableGroup(
                        element,
                        group,
                        DirectObjectPath(element, group),
                        objectId,
                        out DuplicateObjectLocation? location
                    )
                )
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
        [NotNullWhen(true)] out DuplicateObjectLocation? location
    )
    {
        foreach (Drawable child in group.Children)
        {
            if (child.Id.Value == objectId)
            {
                location = new DuplicateObjectLocation(element, child, group, groupPath);
                return true;
            }

            if (
                child is DrawableGroup childGroup
                && TryFindObjectInDrawableGroup(
                    element,
                    childGroup,
                    $"{groupPath}/Children[Id={childGroup.Id.Value}]",
                    objectId,
                    out location
                )
            )
            {
                return true;
            }
        }

        location = null;
        return false;
    }

    private static (JsonObject Element, JsonArray Objects, JsonObject Source) FindObjectInElements(
        JsonObject document,
        string objectId,
        string? elementId
    )
    {
        foreach (JsonNode? elementNode in RequireElementsArray(document))
        {
            if (!TryGetScopedObjects(elementNode, elementId, out JsonObject? element, out JsonArray? objects))
            {
                continue;
            }

            foreach (JsonNode? objectNode in objects)
            {
                if (objectNode is JsonObject source && ReadId(source) == objectId)
                {
                    return (element, objects, source);
                }
            }
        }

        throw StaleObject(objectId);
    }

    private static JsonArray RequireElementsArray(JsonObject document)
    {
        if (document["Elements"] is not JsonArray elements)
        {
            throw new InvalidOperationException("The current scene document does not contain an Elements array.");
        }

        return elements;
    }

    private static bool TryGetScopedObjects(
        JsonNode? elementNode,
        string? elementId,
        [NotNullWhen(true)] out JsonObject? element,
        [NotNullWhen(true)] out JsonArray? objects
    )
    {
        if (
            elementNode is not JsonObject elementObject
            || (elementId is not null && ReadId(elementObject) != elementId)
            || elementObject["Objects"] is not JsonArray elementObjects
        )
        {
            element = null;
            objects = null;
            return false;
        }

        element = elementObject;
        objects = elementObjects;
        return true;
    }

    private static ReconcileException StaleObject(string objectId)
    {
        return new ReconcileException(
            new ToolError(
                ErrorCode.StaleHandle,
                $"No object with Id '{objectId}' exists in a timeline element.",
                objectId
            )
        );
    }

    private static string? ReadId(JsonObject obj)
    {
        return obj.TryGetPropertyValue(nameof(CoreObject.Id), out JsonNode? node) ? node?.GetValue<string>() : null;
    }
}
