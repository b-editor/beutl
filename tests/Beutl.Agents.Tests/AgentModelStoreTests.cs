using System.Security.Cryptography;
using System.Text.Json;
using Beutl.Agents;

namespace Beutl.Agents.Tests;

public sealed class AgentModelStoreTests
{
    private static readonly AgentModelDescriptor[] s_models =
    [
        new(
            "gpt-6-luna",
            "GPT-6 Luna",
            "6 Luna",
            "codex",
            ["low", "high"],
            "low",
            IsProviderDefault: true,
            ContextWindowTokens: 400_000
        ),
        new(
            "gpt-5.6-luna",
            "GPT-5.6 Luna",
            "5.6 Luna",
            "codex",
            [],
            IsSecondary: true,
            ResolvedModelId: "gpt-5.6-luna-2026-11-02"
        ),
    ];
    private DirectoryInfo _home = null!;

    [SetUp]
    public void CreateHome() => _home = Directory.CreateTempSubdirectory("beutl-agent-models-");

    [TearDown]
    public void DeleteHome() => _home.Delete(recursive: true);

    [Test]
    public async Task AnotherSessionReadsTheModelsOfTheSameSetupOnly()
    {
        var codex = AgentProviderDescriptor.Codex;
        await new AgentModelStore(_home.FullName).SaveAsync(codex, s_models);

        var store = new AgentModelStore(_home.FullName);
        Assert.That(Json(await store.LoadAsync(codex with { DisplayName = "Renamed" })), Is.EqualTo(Json(s_models)));
        // The brand only chooses a glyph; another build that learns it must find the same stored models.
        Assert.That(
            Json(await store.LoadAsync(codex with { Brand = AgentProviderBrand.Acp })),
            Is.EqualTo(Json(s_models))
        );
        AgentProviderDescriptor[] others =
        [
            AgentProviderDescriptor.ClaudeCode,
            codex with
            {
                Command = "/opt/nightly/codex",
            },
            codex with
            {
                Arguments = ["--profile", "work"],
            },
            codex with
            {
                Environment = new Dictionary<string, string> { ["CODEX_HOME"] = "/work/codex" },
            },
        ];
        foreach (var other in others)
            Assert.That(await store.LoadAsync(other), Is.Null, other.ToString());
    }

    // A build that knows provider brands must still find the models an earlier build saved, so the file keeps the
    // name the descriptor gave it before it had a brand.
    [Test]
    public async Task TheModelsFileKeepsTheNameEarlierBuildsGaveIt()
    {
        AgentProviderDescriptor gemini = new(
            "gemini-cli",
            AgentProviderKind.Acp,
            "Gemini CLI",
            "gemini",
            ["--acp"],
            new Dictionary<string, string> { ["GEMINI_HOME"] = "/work/gemini" },
            Brand: AgentProviderBrand.Gemini
        );
        await new AgentModelStore(_home.FullName).SaveAsync(gemini, s_models);

        byte[] earlierSetup = JsonSerializer.SerializeToUtf8Bytes(
            new PreBrandDescriptor(gemini.Id, gemini.Kind, "", gemini.Command, gemini.Arguments, gemini.Environment),
            AgentJson.StoredOptions
        );
        string file = Directory.GetFiles(_home.FullName, "*.json", SearchOption.AllDirectories).Single();
        Assert.That(
            Path.GetFileNameWithoutExtension(file),
            Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(earlierSetup)))
        );
    }

    // The first file was cut off. The second has the names that another build might use.
    [TestCase("""[{"id":"gpt-6-luna","displayName":"GPT-6""")]
    [TestCase(
        """[{"id":"gpt-6-luna","name":"GPT-6 Luna","label":"6 Luna","providerId":"codex","reasoningEfforts":[]}]"""
    )]
    public async Task AFileItCannotReadCountsAsMissingUntilTheNextSave(string json)
    {
        var store = new AgentModelStore(_home.FullName);
        await store.SaveAsync(AgentProviderDescriptor.Codex, s_models);
        await File.WriteAllTextAsync(
            Directory.GetFiles(_home.FullName, "*.json", SearchOption.AllDirectories).Single(),
            json
        );

        Assert.That(await store.LoadAsync(AgentProviderDescriptor.Codex), Is.Null);
        await store.SaveAsync(AgentProviderDescriptor.Codex, s_models);
        Assert.That(Json(await store.LoadAsync(AgentProviderDescriptor.Codex)), Is.EqualTo(Json(s_models)));
    }

    private static string Json(IReadOnlyList<AgentModelDescriptor>? models) => JsonSerializer.Serialize(models);

    // AgentProviderDescriptor as it was before it carried a brand.
    private sealed record PreBrandDescriptor(
        string Id,
        AgentProviderKind Kind,
        string DisplayName,
        string Command,
        IReadOnlyList<string>? Arguments = null,
        IReadOnlyDictionary<string, string>? Environment = null,
        IReadOnlyDictionary<AgentPermissionMode, string>? PermissionModes = null
    );
}
