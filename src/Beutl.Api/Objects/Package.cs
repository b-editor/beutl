using System.Diagnostics;
using System.Reactive.Linq;
using Beutl.Api.Clients;
using Beutl.Api.Services;
using NuGet.Versioning;
using Reactive.Bindings;

namespace Beutl.Api.Objects;

public class Package
{
    private readonly BeutlApiApplication _clients;
    private readonly ReactivePropertySlim<PackageResponse> _response;

    public Package(Profile profile, PackageResponse response, BeutlApiApplication clients)
    {
        _clients = clients;
        _response = new ReactivePropertySlim<PackageResponse>(response);
        Owner = profile;

        Id = response.Id;
        Name = response.Name;
        DisplayName = _response.Select(x => x.DisplayName).ToReadOnlyReactivePropertySlim();
        Description = _response.Select(x => x.Description).ToReadOnlyReactivePropertySlim();
        ShortDescription = _response.Select(x => x.ShortDescription).ToReadOnlyReactivePropertySlim();
        WebSite = _response.Select(x => x.WebSite).ToReadOnlyReactivePropertySlim();
        Tags = _response.Select(x => x.Tags).ToReadOnlyReactivePropertySlim([]);
        LogoId = _response.Select(x => x.LogoId).ToReadOnlyReactivePropertySlim();
        LogoUrl = _response.Select(x => x.LogoUrl).ToReadOnlyReactivePropertySlim();
        Screenshots = _response.Select(x => x.Screenshots).ToReadOnlyReactivePropertySlim([]);
        Currency = _response.Select(x => x.Currency).ToReadOnlyReactivePropertySlim();
        Price = _response.Select(x => x.Price).ToReadOnlyReactivePropertySlim();
        Paid = _response.Select(x => x.Paid).ToReadOnlyReactivePropertySlim();
        Owned = _response.Select(x => x.Owned).ToReadOnlyReactivePropertySlim();
        FormattedPrice = _response
            .Select(x => FormatPrice(x.Price, x.Currency))
            .ToReadOnlyReactivePropertySlim<string?>();

        // Every answer of the store about a package arrives here, also the one a refresh brings.
        _response.Subscribe(x => PackageDisplayNames.Default.Remember(x.Name, x.DisplayName));
    }

    // A list entry has no description, website or screenshots until RefreshAsync loads the package.
    internal Package(Profile profile, SimplePackageResponse response, BeutlApiApplication clients)
        : this(
            profile,
            new PackageResponse
            {
                Id = response.Id,
                Owner = response.Owner,
                Name = response.Name,
                DisplayName = response.DisplayName,
                Description = "",
                ShortDescription = response.ShortDescription,
                WebSite = "",
                Tags = response.Tags,
                LogoId = response.LogoId,
                LogoUrl = response.LogoUrl,
                Screenshots = [],
                Currency = response.Currency,
                Price = response.Price,
                Paid = response.Paid,
                Owned = response.Owned,
            },
            clients
        ) { }

    public IReadOnlyReactiveProperty<PackageResponse> Response => _response;

    public Profile Owner { get; }

    public string Id { get; }

    public string Name { get; }

    public IReadOnlyReactiveProperty<string?> DisplayName { get; }

    public IReadOnlyReactiveProperty<string?> Description { get; }

    public IReadOnlyReactiveProperty<string?> ShortDescription { get; }

    public IReadOnlyReactiveProperty<string?> WebSite { get; }

    public IReadOnlyReactiveProperty<string[]> Tags { get; }

    public IReadOnlyReactiveProperty<string?> LogoId { get; }

    public IReadOnlyReactiveProperty<string?> LogoUrl { get; }

    public IReadOnlyReactiveProperty<string[]> Screenshots { get; }

    public IReadOnlyReactiveProperty<string?> Currency { get; }

    public IReadOnlyReactiveProperty<int?> Price { get; }

    public IReadOnlyReactiveProperty<bool> Paid { get; }

    public IReadOnlyReactiveProperty<bool> Owned { get; }

    public IReadOnlyReactiveProperty<string?> FormattedPrice { get; }

    internal static string? FormatPrice(int? price, string? currency)
    {
        if (price is null or 0)
            return null;

        return currency?.ToUpperInvariant() switch
        {
            "JPY" => $"\u00a5{price:N0}",
            "USD" => $"${price / 100.0:F2}",
            _ => $"{price} {currency}",
        };
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        using CancellationTokenSource lifetimeCts = _clients.CreateLifetimeLinkedTokenSource(cancellationToken);
        CancellationToken token = lifetimeCts.Token;
        token.ThrowIfCancellationRequested();
        using Activity? activity = _clients.ActivitySource.StartActivity("Package.Refresh", ActivityKind.Client);

        PackageResponse response = await _clients.Packages.GetPackage(Name, token);
        token.ThrowIfCancellationRequested();
        _response.Value = response;
    }

    public async Task<Release> GetReleaseAsync(string version, CancellationToken cancellationToken)
    {
        using CancellationTokenSource lifetimeCts = _clients.CreateLifetimeLinkedTokenSource(cancellationToken);
        CancellationToken token = lifetimeCts.Token;
        token.ThrowIfCancellationRequested();
        using Activity? activity = _clients.ActivitySource.StartActivity("Package.GetRelease", ActivityKind.Client);
        ReleaseResponse response = await _clients.Releases.GetRelease(Name, version, token);
        token.ThrowIfCancellationRequested();
        return new Release(this, response, _clients);
    }

    public async Task<Release[]> GetReleasesAsync(CancellationToken cancellationToken, int start = 0, int count = 30)
    {
        using CancellationTokenSource lifetimeCts = _clients.CreateLifetimeLinkedTokenSource(cancellationToken);
        CancellationToken token = lifetimeCts.Token;
        token.ThrowIfCancellationRequested();
        using Activity? activity = _clients.ActivitySource.StartActivity("Package.GetReleases", ActivityKind.Client);
        activity?.SetTag("start", start);
        activity?.SetTag("count", count);

        ReleaseResponse[] responses = await _clients.Releases.GetReleases(Name, token, start, count);
        token.ThrowIfCancellationRequested();
        return responses.Select(x => new Release(this, x, _clients)).ToArray();
    }

    internal async Task<Release?> GetLatestCompatibleReleaseAsync(
        CancellationToken cancellationToken,
        NuGetVersion? newerThan = null,
        NuGetVersion? automaticUpdateHost = null
    )
    {
        var pages = GetReleasePagesAsync((start, count) => GetReleasesAsync(cancellationToken, start, count));
        await foreach (Release[] page in pages.ConfigureAwait(false))
        {
            Release? candidate = page.FirstOrDefault(release =>
                release.CanInstall(newerThan, automaticUpdateHost)
                && (automaticUpdateHost == null || release.AssetId.Value != null)
            );
            if (candidate != null)
                return candidate;

            // The store orders releases by descending NuGet version.
            if (
                newerThan != null
                && NuGetVersion.TryParse(page[^1].Version.Value, out NuGetVersion? oldest)
                && oldest <= newerThan
            )
                break;
        }
        return null;
    }

    internal static async IAsyncEnumerable<Release[]> GetReleasePagesAsync(Func<int, int, Task<Release[]>> getPage)
    {
        const int pageSize = 30;
        string? lastId = null;
        for (int start = 0; ; start += pageSize)
        {
            Release[] page = await getPage(start, pageSize).ConfigureAwait(false);
            // Some stores return their entire list regardless of the offset.
            if (page.Length == 0 || page[^1].Id == lastId)
                yield break;

            yield return page;
            if (page.Length != pageSize)
                yield break;
            lastId = page[^1].Id;
        }
    }
}
