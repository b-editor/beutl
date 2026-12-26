using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Beutl.Extensibility;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Extensions;

// Mirrors McpToolExtension contributions as MCP tools, under the prefix of their extension. The editor serves each
// stateless request from the snapshot current at that time, so installed or removed packages need no restart there; the
// installed server adds the tools once, as the extensions it loaded at start.
internal sealed class ExtensionToolCatalog : IDisposable, IExtensionCapabilitySource
{
    private readonly IExtensionProvider _extensions;
    private readonly IExtensionToolRunner _runner;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private Snapshot _snapshot = Snapshot.Empty;
    private bool _disposed;

    public ExtensionToolCatalog(IExtensionProvider extensions, IExtensionToolRunner runner, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(extensions);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(logger);
        _extensions = extensions;
        _runner = runner;
        _logger = logger;
        extensions.ExtensionsChanged += OnExtensionsChanged;
        Rebuild();
    }

    public IReadOnlyList<ExtensionTool> Tools => Volatile.Read(ref _snapshot).Tools;

    // Raised after the set of tool names changed, on the thread that changed the extensions and
    // outside the catalog's lock.
    public event EventHandler? ToolsChanged;

    // The extensions that offer tools now, for get_started.
    public IReadOnlyList<ExtensionCapability> GetCapabilities() => Volatile.Read(ref _snapshot).Capabilities;

    // Built-in tools are already in the collection, so they win a name collision.
    public void AddTo(McpServerOptions options)
    {
        Snapshot snapshot = Volatile.Read(ref _snapshot);
        if (snapshot.Tools.Length == 0)
            return;

        McpServerPrimitiveCollection<McpServerTool> tools = options.ToolCollection ??= [];
        foreach (ExtensionTool tool in snapshot.Tools)
        {
            if (!tools.TryAdd(tool) && snapshot.ReportedConflicts.TryAdd(tool.ProtocolTool.Name, 0))
            {
                _logger.LogWarning(
                    "Ignoring MCP tool {ToolName} from {ExtensionType}: a built-in tool has the same name.",
                    tool.ProtocolTool.Name,
                    tool.ExtensionType
                );
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _extensions.ExtensionsChanged -= OnExtensionsChanged;
            Volatile.Write(ref _snapshot, Snapshot.Empty);
        }
    }

    private void OnExtensionsChanged(object? sender, EventArgs e) => Rebuild();

    private void Rebuild()
    {
        bool changed;
        // Serialized so a rebuild that started before a change cannot publish after the rebuild for it.
        lock (_gate)
        {
            if (_disposed)
                return;

            var tools = new List<ExtensionTool>();
            var capabilities = new List<ExtensionCapability>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (ExtensionDescriptor descriptor in _extensions.GetDescriptors<McpToolExtension>())
            {
                if (!_extensions.TryAcquire(descriptor.Id, out IExtensionLease<McpToolExtension>? lease))
                    continue;

                using (lease)
                {
                    McpToolDefinition?[] definitions;
                    try
                    {
                        definitions = lease.Extension.Tools?.ToArray() ?? [];
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Ignoring the MCP tools of {ExtensionType}.", descriptor.TypeName);
                        continue;
                    }

                    // The extension's own name is the prefix only when it is not from a package.
                    string prefix = ExtensionToolNames.CreatePrefix(
                        descriptor.PackageId,
                        string.IsNullOrWhiteSpace(descriptor.PackageId) ? ReadName(lease.Extension, descriptor) : null,
                        lease.Extension.GetType()
                    );
                    var listed = new List<string>();
                    foreach (McpToolDefinition? definition in definitions)
                    {
                        if (CreateTool(descriptor, prefix, definition, names) is { } tool)
                        {
                            tools.Add(tool);
                            listed.Add(tool.ProtocolTool.Name);
                        }
                    }

                    if (listed.Count > 0)
                        capabilities.Add(
                            new ExtensionCapability(prefix, ReadCapabilities(lease.Extension, descriptor), listed)
                        );
                }
            }

            Snapshot previous = _snapshot;
            Volatile.Write(
                ref _snapshot,
                new Snapshot(
                    [.. tools],
                    [.. capabilities],
                    previous
                        .RemovedNames.Concat(previous.Tools.Select(tool => tool.ProtocolTool.Name))
                        .Where(name => !names.Contains(name))
                        .ToFrozenSet(StringComparer.Ordinal)
                )
            );
            changed = !Fingerprints(tools).SetEquals(Fingerprints(previous.Tools));
        }

        if (changed)
            ToolsChanged?.Invoke(this, EventArgs.Empty);
    }

    // Extension code that a host reads while it lists tools may throw; the extension is then named by its type.
    private string? ReadName(McpToolExtension extension, ExtensionDescriptor descriptor)
    {
        try
        {
            return extension.Name;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the name of {ExtensionType}.", descriptor.TypeName);
            return null;
        }
    }

    private string? ReadCapabilities(McpToolExtension extension, ExtensionDescriptor descriptor)
    {
        try
        {
            return ExtensionToolNames.NormalizeCapabilities(extension.Capabilities);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the capabilities of {ExtensionType}.", descriptor.TypeName);
            return null;
        }
    }

    // Provider plus advertised definition: when another package takes over a name, the schema and
    // handler behind it change even though the name does not.
    private static HashSet<string> Fingerprints(IEnumerable<ExtensionTool> tools) =>
        tools
            .Select(tool =>
                tool.ExtensionType + "\n" + JsonSerializer.Serialize(tool.ProtocolTool, McpJsonUtilities.DefaultOptions)
            )
            .ToHashSet(StringComparer.Ordinal);

    // A client may call a tool it listed before the package was removed. That request no longer
    // contains the tool, so answer it here instead of with the SDK's unknown-tool protocol error.
    public bool TryCreateRemovedToolResult(
        RequestContext<CallToolRequestParams> context,
        [NotNullWhen(true)] out CallToolResult? result
    )
    {
        string? name = context.Params?.Name;
        if (
            name is null
            || !Volatile.Read(ref _snapshot).RemovedNames.Contains(name)
            || context.Server.ServerOptions.ToolCollection?.TryGetPrimitive(name, out _) == true
        )
        {
            result = null;
            return false;
        }

        result = ExtensionTool.CreateUnavailableResult(name);
        return true;
    }

    private ExtensionTool? CreateTool(
        ExtensionDescriptor descriptor,
        string prefix,
        McpToolDefinition? definition,
        HashSet<string> names
    )
    {
        if (definition is null)
        {
            _logger.LogWarning("Ignoring a null MCP tool definition from {ExtensionType}.", descriptor.TypeName);
            return null;
        }

        if (
            definition.InputSchema.TryGetProperty("properties", out JsonElement properties)
            && properties.ValueKind == JsonValueKind.Object
            && properties.TryGetProperty("instanceId", out _)
        )
        {
            // The instance router adds and consumes instanceId on every tool.
            _logger.LogWarning(
                "Ignoring MCP tool {ToolName} from {ExtensionType}: the instanceId argument is reserved.",
                definition.Name,
                descriptor.TypeName
            );
            return null;
        }

        if (ExtensionToolNames.Compose(prefix, definition.Name) is not { } listedName)
        {
            _logger.LogWarning(
                "Ignoring MCP tool {ToolName} from {ExtensionType}: with the prefix {Prefix} its name is longer than {MaxLength} characters.",
                definition.Name,
                descriptor.TypeName,
                prefix,
                ExtensionToolNames.MaxLength
            );
            return null;
        }

        if (!names.Add(listedName))
        {
            _logger.LogWarning(
                "Ignoring MCP tool {ToolName} from {ExtensionType}: another extension already provides it.",
                listedName,
                descriptor.TypeName
            );
            return null;
        }

        var protocolTool = new Tool
        {
            Name = listedName,
            Title = definition.Title,
            Description = definition.Description,
            InputSchema = definition.InputSchema.Clone(),
            Annotations = definition
                is { ReadOnlyHint: null, DestructiveHint: null, IdempotentHint: null, OpenWorldHint: null }
                ? null
                : new ToolAnnotations
                {
                    ReadOnlyHint = definition.ReadOnlyHint,
                    DestructiveHint = definition.DestructiveHint,
                    IdempotentHint = definition.IdempotentHint,
                    OpenWorldHint = definition.OpenWorldHint,
                },
        };
        return new ExtensionTool(
            descriptor.Id,
            descriptor.TypeName,
            definition.Name,
            protocolTool,
            _extensions,
            _runner,
            _logger
        );
    }

    private sealed class Snapshot(
        ExtensionTool[] tools,
        ExtensionCapability[] capabilities,
        FrozenSet<string> removedNames
    )
    {
        public static Snapshot Empty { get; } = new([], [], FrozenSet<string>.Empty);

        public ExtensionTool[] Tools { get; } = tools;

        public ExtensionCapability[] Capabilities { get; } = capabilities;

        // Names an extension provided earlier in this session that no loaded extension provides now.
        public FrozenSet<string> RemovedNames { get; } = removedNames;

        // Each request rebuilds the tool collection; report a collision once per snapshot, not per request.
        public ConcurrentDictionary<string, byte> ReportedConflicts { get; } = new(StringComparer.Ordinal);
    }
}
