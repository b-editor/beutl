using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia.Controls;
using Beutl.Api;
using Beutl.Api.Services;
using Beutl.Services;
using NuGet.Versioning;

namespace Beutl.HeadlessUITests;

// A Beutl Store in memory with the owner API of b-editor/beutl-web#394 and the release upload of PUT /api/v3/packages.
// It records every request it gets, and Intercept answers one in its place, as a failing Store would.
internal sealed partial class FakeDeveloperStore : HttpMessageHandler
{
    public const string User = "test-user";

    private readonly List<Request> _requests = [];
    private int _nextId;

    public sealed record Request(HttpMethod Method, string Path, string? ContentType, byte[] Body)
    {
        public JsonObject Json => JsonNode.Parse(Encoding.UTF8.GetString(Body))!.AsObject();

        // A request that changes the Store, which reads are not. Refreshing the sign-in is not the Store's business.
        public bool IsChange => Method != HttpMethod.Get && Path.StartsWith("/api/v3/", StringComparison.Ordinal);

        public override string ToString() => $"{Method} {Path}";
    }

    public sealed class Project
    {
        public required string Name { get; init; }
        public string Owner { get; set; } = User;
        public string Audience { get; set; } = "USER";
        public bool Published { get; set; }
        public string DisplayName { get; set; } = "";
        public string ShortDescription { get; set; } = "";
        public string Description { get; set; } = "";
        public string PackageType { get; set; } = "extension";
        public List<string> Tags { get; } = [];
        public string? IconUrl { get; set; }
        public List<string> Screenshots { get; } = [];

        // Language to its texts by field name; a removed text is not kept.
        public Dictionary<string, Dictionary<string, string>> Translations { get; } = [];
        public List<Release> Releases { get; } = [];
    }

    public sealed class Release
    {
        public required string Version { get; init; }
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public string TargetVersion { get; set; } = "";
        public bool Published { get; set; }
        public bool HasFile { get; set; } = true;
        public long Downloads { get; set; }
        public Dictionary<string, string> Translations { get; } = [];
    }

    public List<Project> Projects { get; } = [];

    // IDs that were published once and stay taken.
    public HashSet<string> Reserved { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Func<Request, HttpResponseMessage?>? Intercept { get; set; }

    // Runs when Beutl reads the owner's view of a project.
    public Action? ProjectRead { get; set; }

    public IReadOnlyList<Request> Requests
    {
        get
        {
            lock (_requests)
                return [.. _requests];
        }
    }

    public IReadOnlyList<Request> Changes => [.. Requests.Where(request => request.IsChange)];

    public Project Add(string name, Action<Project>? configure = null)
    {
        var project = new Project { Name = name };
        configure?.Invoke(project);
        Projects.Add(project);
        return project;
    }

    public Project? Find(string name) =>
        Projects.Find(project => StringComparer.OrdinalIgnoreCase.Equals(project.Name, name));

    // An application whose requests reach this Store, signed in as User.
    public BeutlApiApplication CreateApplication(Window? window, out EditorService editor)
    {
        var provider = new ExtensionProvider(TestShell.Configuration.ExtensionConfig);
        var app = new BeutlApiApplication(
            new HttpClient(this, disposeHandler: false),
            provider,
            TestShell.Configuration.ViewConfig,
            TestShell.Configuration.UpdateConfig,
            () => new HttpClient(this, disposeHandler: false)
        );
        AccountTestSupport.SetAuthenticatedUser(app, User);
        editor = new EditorService(provider, TestShell.MainViewModel.AppServices, TestShell.Sessions)
        {
            ApiApplication = app,
            Window = window,
        };
        return app;
    }

    public static HttpResponseMessage Error(
        HttpStatusCode status,
        string code,
        string? field = null,
        string? message = null
    )
    {
        var body = new JsonObject
        {
            ["error_code"] = code,
            ["message"] = message ?? code,
            ["documentation_url"] = null,
        };
        if (field is not null)
            body["field"] = field;
        return new HttpResponseMessage(status) { Content = JsonContent.Create(body) };
    }

    public static string ScreenshotUrl(string id) => $"https://store.test/screenshots/{id}.png";

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var recorded = new Request(
            request.Method,
            Uri.UnescapeDataString(request.RequestUri!.AbsolutePath),
            request.Content?.Headers.ContentType?.MediaType,
            body
        );
        lock (_requests)
            _requests.Add(recorded);

        HttpResponseMessage response = Intercept?.Invoke(recorded) ?? Respond(recorded);
        // Refit reads the request of a failed response when it makes its exception.
        response.RequestMessage = request;
        return response;
    }

    private HttpResponseMessage Respond(Request request)
    {
        string[] path = request.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return (request.Method.Method, path) switch
        {
            ("POST", ["api", "v1", "account", "refresh"]) => Error(HttpStatusCode.BadRequest, "invalidRefreshToken"),
            ("PUT", ["api", "v3", "packages"]) => Publish(request),
            ("GET", ["api", "v3", "developer", "packages"]) => Ok(
                new JsonArray([.. Projects.Where(project => project.Owner == User).Select(Summary)])
            ),
            ("POST", ["api", "v3", "developer", "packages"]) => Create(request.Json),
            (_, ["api", "v3", "developer", "packages", var name, .. var rest]) => WithProject(name, request, rest),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    private HttpResponseMessage WithProject(string name, Request request, string[] rest)
    {
        if (Find(name) is not { } project)
            return Error(HttpStatusCode.NotFound, "packageNotFound");
        if (project.Owner != User)
            return Error(HttpStatusCode.Forbidden, "doNotHavePermissions");

        switch (request.Method.Method, rest)
        {
            case ("GET", []):
                ProjectRead?.Invoke();
                return Ok(ToJson(project));
            case ("PATCH", []):
                return Update(project, request.Json);
            case ("DELETE", []):
                Projects.Remove(project);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            case ("PUT", ["icon"]):
                project.IconUrl = $"https://store.test/icons/{project.Name}/{++_nextId}.png";
                return Ok(new JsonObject { ["iconUrl"] = project.IconUrl });
            case ("POST", ["screenshots"]):
            {
                string id = $"shot-{++_nextId}";
                project.Screenshots.Add(id);
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = JsonContent.Create(new JsonObject { ["id"] = id, ["url"] = ScreenshotUrl(id) }),
                };
            }
            case ("PUT", ["screenshots", "order"]):
            {
                string[] ids = [.. request.Json["ids"]!.AsArray().Select(id => id!.GetValue<string>())];
                if (!ids.Order().SequenceEqual(project.Screenshots.Order()))
                    return Error(HttpStatusCode.BadRequest, "invalidRequestBody", "ids");
                project.Screenshots.Clear();
                project.Screenshots.AddRange(ids);
                return Ok(new JsonObject { ["screenshots"] = Screenshots(project) });
            }
            case ("DELETE", ["screenshots", var id]):
                return project.Screenshots.Remove(id)
                    ? new HttpResponseMessage(HttpStatusCode.NoContent)
                    : Error(HttpStatusCode.NotFound, "packageResourceNotFound");
            case ("PATCH", ["releases", var version]):
                return FindRelease(project, version) is { } release
                    ? UpdateRelease(release, request.Json)
                    : Error(HttpStatusCode.NotFound, "releaseNotFound");
            case ("DELETE", ["releases", var version]):
                return FindRelease(project, version) is { } deleted && project.Releases.Remove(deleted)
                    ? new HttpResponseMessage(HttpStatusCode.NoContent)
                    : Error(HttpStatusCode.NotFound, "releaseNotFound");
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private HttpResponseMessage Create(JsonObject body)
    {
        string name = body["name"]!.GetValue<string>();
        if (name.Length is < 3 or > 50 || !PackageName().IsMatch(name))
            return Error(HttpStatusCode.BadRequest, "invalidPackageName");
        if (Find(name) is not null || Reserved.Contains(name))
            return Error(HttpStatusCode.Conflict, "packageNameUnavailable");

        Project project = Add(name, project => project.Audience = body["audience"]?.GetValue<string>() ?? "USER");
        return new HttpResponseMessage(HttpStatusCode.Created) { Content = JsonContent.Create(ToJson(project)) };
    }

    private static HttpResponseMessage Update(Project project, JsonObject body)
    {
        if (body.Count == 0)
            return Error(HttpStatusCode.BadRequest, "invalidRequestBody");
        foreach (
            (string field, int limit) in new[] { ("displayName", 50), ("shortDescription", 200), ("description", 1000) }
        )
        {
            if (body[field]?.GetValue<string>() is { } text && text.Length > limit)
                return Error(
                    HttpStatusCode.BadRequest,
                    "invalidRequestBody",
                    field,
                    $"{field} must be at most {limit} characters"
                );
        }

        if (body["displayName"] is { } displayName)
            project.DisplayName = displayName.GetValue<string>();
        if (body["shortDescription"] is { } shortDescription)
            project.ShortDescription = shortDescription.GetValue<string>();
        if (body["description"] is { } description)
            project.Description = description.GetValue<string>();
        if (body["tags"] is JsonArray tags)
        {
            project.Tags.Clear();
            project.Tags.AddRange(tags.Select(tag => tag!.GetValue<string>()));
        }

        if (body["packageType"] is { } packageType)
            project.PackageType = packageType.GetValue<string>();
        if (body["published"] is { } published)
            project.Published = published.GetValue<bool>();
        if (body["translations"] is JsonArray translations)
        {
            foreach (JsonObject translation in translations.Select(node => node!.AsObject()))
            {
                string lang = translation["lang"]!.GetValue<string>();
                if (!project.Translations.TryGetValue(lang, out Dictionary<string, string>? texts))
                    project.Translations[lang] = texts = [];
                foreach ((string field, JsonNode? value) in translation.Where(pair => pair.Key != "lang"))
                {
                    if (value?.GetValue<string>() is { Length: > 0 } text)
                        texts[field] = text;
                    else
                        texts.Remove(field);
                }
            }
        }

        return Ok(ToJson(project));
    }

    private static HttpResponseMessage UpdateRelease(Release release, JsonObject body)
    {
        if (body["published"]?.GetValue<bool>() == true && !release.HasFile)
            return Error(HttpStatusCode.BadRequest, "cannotPublishAReleaseThatDoesNotHaveAnAsset");
        if (body["title"] is { } title)
            release.Title = title.GetValue<string>();
        if (body["description"] is { } description)
            release.Description = description.GetValue<string>();
        if (body["targetVersion"] is { } targetVersion)
            release.TargetVersion = targetVersion.GetValue<string>();
        if (body["published"] is { } published)
            release.Published = published.GetValue<bool>();
        if (body["translations"] is JsonArray translations)
        {
            foreach (JsonObject translation in translations.Select(node => node!.AsObject()))
            {
                string lang = translation["lang"]!.GetValue<string>();
                if (translation["description"]?.GetValue<string>() is { Length: > 0 } text)
                    release.Translations[lang] = text;
                else if (translation.ContainsKey("description"))
                    release.Translations.Remove(lang);
            }
        }

        return Ok(ToJson(release));
    }

    // Adds the release a .nupkg makes, as the Store does: only to a project of the user, once per version.
    private HttpResponseMessage Publish(Request request)
    {
        using var zip = new ZipArchive(new MemoryStream(request.Body), ZipArchiveMode.Read);
        ZipArchiveEntry manifest = zip.Entries.First(entry =>
            entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)
        );
        XElement metadata;
        using (Stream stream = manifest.Open())
            metadata = XDocument.Load(stream).Root!.Elements().First(element => element.Name.LocalName == "metadata");
        string Read(string name) =>
            metadata.Elements().FirstOrDefault(element => element.Name.LocalName == name)?.Value ?? "";

        if (Find(Read("id")) is not { } project)
            return Error(HttpStatusCode.NotFound, "packageNotFound");
        if (project.Owner != User)
            return Error(HttpStatusCode.Forbidden, "doNotHavePermissions");
        if (FindRelease(project, Read("version")) is not null)
            return Error(HttpStatusCode.Conflict, "releaseVersionAlreadyExists");

        project.Releases.Add(
            new Release
            {
                Version = Read("version"),
                Title = Read("title"),
                Description = Read("releaseNotes"),
                Published = true,
            }
        );
        return new HttpResponseMessage(HttpStatusCode.Created);
    }

    private static Release? FindRelease(Project project, string version)
    {
        NuGetVersion wanted = NuGetVersion.Parse(version);
        return project.Releases.Find(release => NuGetVersion.Parse(release.Version) == wanted);
    }

    private static HttpResponseMessage Ok(JsonNode body) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    private static JsonObject Summary(Project project) =>
        new()
        {
            ["name"] = project.Name,
            ["audience"] = project.Audience,
            ["displayName"] = project.DisplayName,
            ["published"] = project.Published,
            ["iconUrl"] = project.IconUrl,
            ["latestVersion"] = project
                .Releases.Select(release => NuGetVersion.Parse(release.Version))
                .Max()
                ?.ToNormalizedString(),
            ["downloads"] = project.Releases.Sum(release => release.Downloads),
        };

    private static JsonObject ToJson(Project project) =>
        new()
        {
            ["name"] = project.Name,
            ["audience"] = project.Audience,
            ["published"] = project.Published,
            ["displayName"] = project.DisplayName,
            ["shortDescription"] = project.ShortDescription,
            ["description"] = project.Description,
            ["packageType"] = project.PackageType,
            ["tags"] = new JsonArray([.. project.Tags.Select(tag => JsonValue.Create(tag))]),
            ["iconUrl"] = project.IconUrl,
            ["screenshots"] = Screenshots(project),
            ["translations"] = new JsonArray([
                .. project.Translations.Select(pair => new JsonObject
                {
                    ["lang"] = pair.Key,
                    ["displayName"] = pair.Value.GetValueOrDefault("displayName"),
                    ["shortDescription"] = pair.Value.GetValueOrDefault("shortDescription"),
                    ["description"] = pair.Value.GetValueOrDefault("description"),
                }),
            ]),
            ["releases"] = new JsonArray([
                .. project.Releases.OrderByDescending(release => NuGetVersion.Parse(release.Version)).Select(ToJson),
            ]),
        };

    private static JsonObject ToJson(Release release) =>
        new()
        {
            ["version"] = release.Version,
            ["title"] = release.Title,
            ["description"] = release.Description,
            ["targetVersion"] = release.TargetVersion,
            ["published"] = release.Published,
            ["hasFile"] = release.HasFile,
            ["downloads"] = release.Downloads,
            ["translations"] = new JsonArray([
                .. release.Translations.Select(pair => new JsonObject
                {
                    ["lang"] = pair.Key,
                    ["description"] = pair.Value,
                }),
            ]),
        };

    private static JsonArray Screenshots(Project project) =>
        new([.. project.Screenshots.Select(id => new JsonObject { ["id"] = id, ["url"] = ScreenshotUrl(id) })]);

    // The dashboard's rule for a package ID.
    [GeneratedRegex(@"^\w+(?:[._-]\w+)*$")]
    private static partial Regex PackageName();
}
