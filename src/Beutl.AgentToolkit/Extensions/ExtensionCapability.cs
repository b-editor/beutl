using System.Text.Json.Serialization;

namespace Beutl.AgentToolkit.Extensions;

/// <summary>What get_started tells about one installed extension that offers tools.</summary>
/// <param name="Extension">
/// The ID of the extension's package, which is the prefix of its tool names. An extension that is not from a package
/// is named by its own name.
/// </param>
/// <param name="Capabilities">The line the extension wrote about what it can make, when it wrote one.</param>
/// <param name="Tools">The names of its tools as they are listed, which are the names to call.</param>
public sealed record ExtensionCapability(
    string Extension,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Capabilities,
    IReadOnlyList<string> Tools);

/// <summary>The extensions that offer tools in the host that answers get_started.</summary>
public interface IExtensionCapabilitySource
{
    IReadOnlyList<ExtensionCapability> GetCapabilities();
}
