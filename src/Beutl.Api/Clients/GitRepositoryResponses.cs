using System.Text.Json.Serialization;

namespace Beutl.Api.Clients;

/// <summary>
/// The kinds of repository Beutl Hosted Git keeps.
/// </summary>
internal static class GitRepositoryKinds
{
    /// <summary>
    /// A repository that holds a Beutl project.
    /// </summary>
    public const string Project = "project";

    /// <summary>
    /// A repository that holds the media of a shared media folder.
    /// </summary>
    public const string Media = "media";
}

internal sealed record GitRepositorySummary(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("createdAt")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("updatedAt")] DateTimeOffset UpdatedAt,
    [property: JsonPropertyName("thumbnailUpdatedAt")] DateTimeOffset? ThumbnailUpdatedAt = null
)
{
    /// <summary>
    /// Gets the kind of repository. Servers that do not record a kind send none, which means a project.
    /// </summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; init; }
}

internal sealed record GitRepositoryListResponse(
    [property: JsonPropertyName("repositories")] GitRepositorySummary[] Repositories
);

internal sealed record CreateGitRepositoryRequest(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("creationId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? CreationId = null,
    [property: JsonPropertyName("ownerId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? OwnerId = null
)
{
    /// <summary>
    /// Gets the kind of repository to create. Null sends no kind, which an older server treats as a project.
    /// </summary>
    [JsonPropertyName("kind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; init; }
}

internal sealed record SetGitRepositoryKindRequest([property: JsonPropertyName("kind")] string Kind);

internal sealed record CreateGitAccessTokenRequest(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("scope")] string Scope
);

internal sealed class CreatedGitAccessToken
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("token")]
    public required string Token { get; init; }
}
