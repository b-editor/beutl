using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Media;

// The fonts of the Beutl.BundledFonts assembly the app's UI uses, as the text fallback of the rendering engine.
// The app and the standalone MCP server both apply them, so a font without CJK or emoji coverage renders the same
// in either. The engine does not reference the assembly, which the NuGet packages leave out; a process without it
// keeps the fallback it has.
internal static class BundledFonts
{
    internal const string AssemblyName = BundledFontCatalog.AssemblyName;
    internal const string EmojiFamilyName = "Noto Color Emoji";

    private static readonly FontWeight[] s_variableFontWeights =
    [
        FontWeight.Regular,
        FontWeight.Medium,
        FontWeight.SemiBold,
        FontWeight.Bold,
    ];
    private static readonly Lock s_gate = new();
    private static Assembly? s_assembly;
    private static bool s_loadAttempted;
    private static readonly ConditionalWeakTable<FontManager, object> s_registered = new();

    internal static string[] GetUiFamilyNames(CultureInfo culture) =>
        [.. BundledFontCatalog.GetOrderedUiFamilyNames(culture)];

    // Registers the bundled faces with the manager once, opening none until text needs it, and makes them the
    // fallback in the culture's order. Fonts the project or the system registers under the same family keep the
    // styles the bundle lacks; a selected font that has a character keeps it, since fallback only fills gaps.
    internal static void Apply(FontManager manager, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(culture);

        lock (s_gate)
        {
            Assembly? assembly = LoadAssembly();
            if (assembly is null)
                return;

            if (!s_registered.TryGetValue(manager, out _))
            {
                Register(manager, assembly);
                s_registered.Add(manager, new object());
            }
        }

        manager.SetFallbackFonts(
            GetUiFamilyNames(culture).Select(name => new FontFamily(name)),
            new FontFamily(EmojiFamilyName)
        );
    }

    private static void Register(FontManager manager, Assembly assembly)
    {
        string[] resources = assembly.GetManifestResourceNames();
        foreach (string familyName in BundledFontCatalog.UiFamilyNames.Append(EmojiFamilyName))
        {
            var family = new FontFamily(familyName);
            if (BundledFontCatalog.GetVariableFontResource(familyName) is { } variableFont)
            {
                manager.RegisterFont(
                    [.. s_variableFontWeights.Select(weight => new Typeface(family, FontStyle.Normal, weight))],
                    () => OpenResource(assembly, variableFont)
                );
                continue;
            }

            string prefix = BundledFontCatalog.GetResourcePrefix(familyName);
            foreach (
                string resource in resources
                    .Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal)
            )
            {
                if (Path.GetExtension(resource) is not (".ttf" or ".otf"))
                    continue;

                // The file names end in the weight, such as NotoSans-SemiBold.ttf; Noto Color Emoji has one face.
                string weightName = Path.GetFileNameWithoutExtension(resource).Split('-')[^1];
                FontWeight weight = Enum.TryParse(weightName, out FontWeight parsedWeight)
                    ? parsedWeight
                    : FontWeight.Regular;
                manager.RegisterFont(new Typeface(family, FontStyle.Normal, weight), () =>
                    OpenResource(assembly, resource)
                );
            }
        }
    }

    private static Stream OpenResource(Assembly assembly, string resource) =>
        assembly.GetManifestResourceStream(resource)
        ?? throw new FileNotFoundException($"The bundled font '{resource}' is missing.", resource);

    private static Assembly? LoadAssembly()
    {
        if (s_loadAttempted)
            return s_assembly;

        s_loadAttempted = true;
        try
        {
            s_assembly = Assembly.Load(AssemblyName);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            // Created here: the standalone server applies the fonts before its logging is set up.
            Log.CreateLogger(typeof(BundledFonts))
                .LogWarning(ex, "The bundled fonts are not available; text keeps the fallback fonts it has.");
        }

        return s_assembly;
    }
}
