using System.Reflection;
using System.Text.RegularExpressions;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;

namespace Beutl.HeadlessUITests;

// Beutl.Agents checks cards without seeing the editor or the app, so it keeps copies of what they define. The easing
// names are held to Beutl.Engine by AgentEasingCardTests.
public sealed class AgentContractCopiesTests
{
    private static string PresentUiDescription =>
        typeof(AgentHostUiTools)
            .GetMethod(nameof(AgentHostUiTools.PresentUi))!
            .GetCustomAttribute<DescriptionAttribute>()!
            .Description;

    [Test]
    public void EmbeddableToolIdsAreTheToolsTheAgentTabEmbeds()
    {
        Type[] tools =
        [
            .. typeof(AgentEmbeddableTool)
                .Assembly.GetTypes()
                .Where(type => !type.IsAbstract && type.IsAssignableTo(typeof(AgentEmbeddableTool))),
        ];
        AgentEmbeddableTool?[] registered = [.. AgentUiEmbeddableTools.Ids.Select(AgentEmbeddableToolRegistry.Find)];

        Assert.Multiple(() =>
        {
            Assert.That(registered, Has.None.Null);
            Assert.That(registered.Select(tool => tool?.GetType()), Is.EquivalentTo(tools));
            // Only a tool that finds the object it edits can show a target, and the validator lets only those take one.
            Assert.That(
                registered
                    .Where(tool =>
                        tool?.GetType().GetMethod(nameof(AgentEmbeddableTool.FindTarget))?.DeclaringType
                        != typeof(AgentEmbeddableTool)
                    )
                    .Select(tool => tool?.ToolId),
                Is.EquivalentTo(AgentUiEmbeddableTools.Ids.Where(AgentUiEmbeddableTools.IsTargetBound))
            );
        });
    }

    [Test]
    public void PresentUiStatesTheLimitsToolIdsAndEasingsTheValidatorTakes()
    {
        string description = PresentUiDescription;
        int defaultColors = new AgentUiPaletteField("id", "label").MaxColors;
        int defaultLength = new AgentUiTextField("id", "label").MaxLength;
        string[] statements =
        [
            $"at most {AgentUiSurfaceLimits.MaxPropertyEditorTargets} targets",
            $"{AgentUiSurfaceLimits.MinGalleryOptions} to {AgentUiSurfaceLimits.MaxGalleryOptions} options",
            $"{AgentUiSurfaceLimits.MinFormFields} to {AgentUiSurfaceLimits.MaxFormFields} fields",
            $"{AgentUiSurfaceLimits.MinFormChoiceOptions} to {AgentUiSurfaceLimits.MaxFormChoiceOptions} options",
            $"maxColors?: 1 to {AgentUiSurfaceLimits.MaxFormPaletteColors}, default {defaultColors}",
            $"{AgentUiSurfaceLimits.MinFormChoiceOptions} to {AgentUiSurfaceLimits.MaxFormChoiceOptions} families",
            $"maxLength?: 1 to {AgentUiSurfaceLimits.MaxFormTextLength}, default {defaultLength}",
            $"at most {AgentUiSurfaceLimits.MaxToolNodes} per card",
            .. AgentUiEmbeddableTools.Ids.Select(id => $"\"{id}\""),
        ];
        string[] easings =
        [
            .. Regex.Matches(description, @"\b\w+(Easing|EaseIn|EaseOut|EaseInOut)\b").Select(match => match.Value),
        ];

        Assert.Multiple(() =>
        {
            Assert.That(
                statements.Where(statement => !description.Contains(statement, StringComparison.Ordinal)),
                Is.Empty
            );
            Assert.That(easings, Is.Not.Empty);
            Assert.That(easings.Where(name => !AgentUiEasingPresets.IsKnown(name)), Is.Empty);
        });
    }

    [Test]
    public void BeutlLinksTheCardsBuildParseBackAndPassTheValidator()
    {
        Guid scene = Guid.NewGuid();
        Guid element = Guid.NewGuid();
        Guid target = Guid.NewGuid();
        (string Uri, AgentMarkdownLink Link)[] links =
        [
            (
                BuiltInToolSurfaceHelpers.BuildTimeUri(62.5),
                new(AgentMarkdownLinkKind.Time, Time: MediaTime.FromSeconds(62.5))
            ),
            (
                BuiltInToolSurfaceHelpers.BuildElementUri(element.ToString(), 1.25),
                new(AgentMarkdownLinkKind.Element, element, Time: MediaTime.FromSeconds(1.25))
            ),
            (
                AgentMarkdownLink.FormatObject(target, element, scene.ToString(), "Opacity"),
                new(AgentMarkdownLinkKind.Object, target, scene, element, PropertyName: "Opacity")
            ),
            (AgentMarkdownLink.FormatObject(target, null, null), new(AgentMarkdownLinkKind.Object, target)),
            ($"beutl://scene/{scene:D}", new(AgentMarkdownLinkKind.Scene, SceneId: scene)),
        ];
        string hosts = string.Join('|', links.Select(link => link.Link.Kind.ToString().ToLowerInvariant()).Distinct());

        Assert.Multiple(() =>
        {
            foreach (var (uri, link) in links)
            {
                Assert.That(AgentMarkdownLink.Parse(new Uri(uri)), Is.EqualTo(link), uri);
                Assert.That(AgentUiSurfaceValidator.IsSafeNavigationUri(uri), Is.True, uri);
            }
            Assert.That(PresentUiDescription, Does.Contain($"uri: beutl://{hosts}/..."));
        });
    }
}
