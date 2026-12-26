using System.Text.Json.Serialization;

namespace Beutl.Api.Clients;

// The bodies of the owner API, as b-editor/beutl-web#394 defines them.

internal sealed record DeveloperPackageSummaryResponse
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("audience")]
    public required string Audience { get; init; }

    [JsonPropertyName("displayName")]
    public string DisplayName { get; init; } = "";

    [JsonPropertyName("published")]
    public required bool Published { get; init; }

    [JsonPropertyName("iconUrl")]
    public string? IconUrl { get; init; }

    [JsonPropertyName("latestVersion")]
    public string? LatestVersion { get; init; }

    [JsonPropertyName("downloads")]
    public long Downloads { get; init; }
}

internal sealed record DeveloperPackageResponse
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("audience")]
    public required string Audience { get; init; }

    [JsonPropertyName("published")]
    public required bool Published { get; init; }

    [JsonPropertyName("displayName")]
    public string DisplayName { get; init; } = "";

    [JsonPropertyName("shortDescription")]
    public string ShortDescription { get; init; } = "";

    [JsonPropertyName("description")]
    public string Description { get; init; } = "";

    [JsonPropertyName("packageType")]
    public string PackageType { get; init; } = "";

    [JsonPropertyName("tags")]
    public string[] Tags { get; init; } = [];

    [JsonPropertyName("iconUrl")]
    public string? IconUrl { get; init; }

    [JsonPropertyName("screenshots")]
    public DeveloperScreenshotResponse[] Screenshots { get; init; } = [];

    [JsonPropertyName("translations")]
    public DeveloperPackageTranslationResponse[] Translations { get; init; } = [];

    [JsonPropertyName("releases")]
    public DeveloperReleaseResponse[] Releases { get; init; } = [];
}

internal sealed record DeveloperScreenshotResponse
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("url")]
    public required string Url { get; init; }
}

internal sealed record DeveloperPackageTranslationResponse
{
    [JsonPropertyName("lang")]
    public required string Lang { get; init; }

    [JsonPropertyName("displayName")]
    public string? DisplayName { get; init; }

    [JsonPropertyName("shortDescription")]
    public string? ShortDescription { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }
}

internal sealed record DeveloperReleaseResponse
{
    [JsonPropertyName("version")]
    public required string Version { get; init; }

    [JsonPropertyName("title")]
    public string Title { get; init; } = "";

    [JsonPropertyName("description")]
    public string Description { get; init; } = "";

    [JsonPropertyName("targetVersion")]
    public string TargetVersion { get; init; } = "";

    [JsonPropertyName("published")]
    public required bool Published { get; init; }

    [JsonPropertyName("hasFile")]
    public bool HasFile { get; init; }

    [JsonPropertyName("downloads")]
    public long Downloads { get; init; }

    [JsonPropertyName("translations")]
    public DeveloperReleaseTranslationResponse[] Translations { get; init; } = [];
}

internal sealed record DeveloperReleaseTranslationResponse
{
    [JsonPropertyName("lang")]
    public required string Lang { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }
}

internal sealed record DeveloperPackageIconResponse
{
    [JsonPropertyName("iconUrl")]
    public required string IconUrl { get; init; }
}

internal sealed record DeveloperScreenshotsResponse
{
    [JsonPropertyName("screenshots")]
    public DeveloperScreenshotResponse[] Screenshots { get; init; } = [];
}

internal sealed record CreateDeveloperPackageRequest
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("audience"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Audience { get; init; }
}

// The Store leaves an omitted member as it is, so a member stays out of the JSON while it is null.
internal sealed record UpdateDeveloperPackageRequest
{
    [JsonPropertyName("displayName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; init; }

    [JsonPropertyName("shortDescription"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ShortDescription { get; init; }

    [JsonPropertyName("description"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    [JsonPropertyName("tags"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Tags { get; init; }

    [JsonPropertyName("packageType"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PackageType { get; init; }

    [JsonPropertyName("published"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Published { get; init; }

    [JsonPropertyName("translations"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeveloperPackageTranslationRequest[]? Translations { get; init; }
}

// "" removes a language's text, as null would, so null only ever means "unchanged" and is left out.
internal sealed record DeveloperPackageTranslationRequest
{
    [JsonPropertyName("lang")]
    public required string Lang { get; init; }

    [JsonPropertyName("displayName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayName { get; init; }

    [JsonPropertyName("shortDescription"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ShortDescription { get; init; }

    [JsonPropertyName("description"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }
}

internal sealed record ReorderDeveloperScreenshotsRequest
{
    [JsonPropertyName("ids")]
    public required string[] Ids { get; init; }
}

// As UpdateDeveloperPackageRequest: a member stays out of the JSON while it is null.
internal sealed record UpdateDeveloperReleaseRequest
{
    [JsonPropertyName("title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }

    [JsonPropertyName("description"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    [JsonPropertyName("targetVersion"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetVersion { get; init; }

    [JsonPropertyName("published"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Published { get; init; }

    [JsonPropertyName("translations"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeveloperReleaseTranslationRequest[]? Translations { get; init; }
}

internal sealed record DeveloperReleaseTranslationRequest
{
    [JsonPropertyName("lang")]
    public required string Lang { get; init; }

    [JsonPropertyName("description"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }
}
