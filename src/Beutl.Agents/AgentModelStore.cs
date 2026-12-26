using System.Security.Cryptography;
using System.Text.Json;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.Agents;

// The models each provider reported last, kept so that Beutl shows them while the provider's CLI starts to list them again.
internal sealed class AgentModelStore(string beutlHome)
{
    private static readonly ILogger s_logger = Log.CreateLogger<AgentModelStore>();

    // A list that another build wrote in another form counts as missing instead of reading with empty names.
    private static readonly JsonSerializerOptions s_readOptions = new(AgentJson.StoredOptions)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private readonly string _directory = Path.Combine(beutlHome, "agent-models");

    public async Task<IReadOnlyList<AgentModelDescriptor>?> LoadAsync(
        AgentProviderDescriptor provider,
        CancellationToken cancellationToken = default
    )
    {
        string path = GetPath(provider);
        if (!File.Exists(path))
            return null;
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer
                .DeserializeAsync<AgentModelDescriptor[]>(stream, s_readOptions, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            s_logger.LogWarning(ex, "Could not read the stored models of agent provider {ProviderId}.", provider.Id);
            return null;
        }
    }

    public async Task SaveAsync(AgentProviderDescriptor provider, IReadOnlyList<AgentModelDescriptor> models)
    {
        try
        {
            await AgentThreadStore
                .WriteJsonAtomicAsync(GetPath(provider), models, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            s_logger.LogWarning(ex, "Could not store the models of agent provider {ProviderId}.", provider.Id);
        }
    }

    // Named after the provider's setup: another command, argument or variable can reach another CLI or account.
    // Only those fields are hashed, in the shape the descriptor had before it carried a brand, so the files saved by
    // earlier builds keep their names.
    private string GetPath(AgentProviderDescriptor provider)
    {
        byte[] setup = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                provider.Id,
                provider.Kind,
                DisplayName = "",
                provider.Command,
                provider.Arguments,
                provider.Environment,
            },
            AgentJson.StoredOptions
        );
        return Path.Combine(_directory, Convert.ToHexStringLower(SHA256.HashData(setup)) + ".json");
    }
}
