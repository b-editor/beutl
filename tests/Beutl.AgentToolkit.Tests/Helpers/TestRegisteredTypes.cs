using Beutl.AgentToolkit.Schema;
using Beutl.Services;

namespace Beutl.AgentToolkit.Tests.Helpers;

internal static class TestRegisteredTypes
{
    // The built-in library types and TypeRegistration's schema-only ones.
    public static Type[] All()
    {
        using var library = TypeRegistration.CreateLibraryService();
        return
        [
            .. TypeRegistration
                .Types.Select(entry => entry.Type)
                .Concat(
                    typeof(KnownLibraryItemFormats)
                        .GetFields()
                        .SelectMany(field => library.GetTypesFromFormat((string)field.GetValue(null)!))
                )
                .Where(type => type.Assembly != typeof(TestRegisteredTypes).Assembly)
                .Distinct(),
        ];
    }
}
