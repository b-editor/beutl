using System.Globalization;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Language;
using Beutl.Services;

namespace Beutl.AgentToolkit.Tests.Schema;

/// <summary>An agent learns the JSON of a channel map from get_schema, and people do not read it in the tooltip.</summary>
[TestFixture]
public sealed class AudioChannelMapSchemaTests
{
    [Test]
    public void The_form_of_a_channel_map_is_in_the_hint_for_agents_and_not_in_the_description()
    {
        using LibraryService library = TypeRegistration.CreateLibraryService();
        var query = new QueryTools(new AgentSessionManager(), new SchemaGenerator(library), TestFonts.Manager);
        CapabilitySchema schema = query.GetSchema(type: nameof(SourceSound)).Value!;
        PropertyDescriptor map = schema.Types.Single(type => type.Type == typeof(SourceSound).FullName)
            .Properties.Single(property => property.Name == nameof(SourceSound.ChannelMap));

        Assert.That(map.UsageHint, Does.Contain("\"Format\"").And.Contain("\"Sources\"").And.Contain("\"SourceLayout\"")
            .And.Contain("\"ChannelCount\"").And.Contain("\"Speakers\""));

        CultureInfo before = CultureInfo.CurrentUICulture;
        try
        {
            using (Assert.EnterMultipleScope())
            {
                foreach (string culture in new[] { "en", "ja", "de", "es", "fr", "it", "ko-KR", "pl", "pt-BR", "ru", "tr", "vi", "zh-CN" })
                {
                    CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
                    Assert.That(AudioStrings.SourceSound_ChannelMap_Description,
                        Is.Not.Empty.And.Not.Contain("JSON").And.Not.Contain("{"), culture);
                }
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = before;
        }
    }
}
