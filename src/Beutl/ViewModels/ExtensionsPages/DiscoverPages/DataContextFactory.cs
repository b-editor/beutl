using Beutl.Api;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.ViewModels.ExtensionsPages.DiscoverPages;

internal sealed record PackageDetailsNavigation(Package Package, string? Version);

public class DataContextFactory(
    DiscoverService discoverService,
    BeutlApiApplication application,
    EditorService editorService,
    ProjectService projectService
)
{
    public SearchPageViewModel SearchPage(string keyword)
    {
        return new SearchPageViewModel(
            editorService.AppServices.GetRequiredService<INotificationService>(),
            discoverService,
            keyword
        );
    }

    public PackageDetailsPageViewModel PackageDetailPage(Package package, string? version = null)
    {
        return new PackageDetailsPageViewModel(package, application, editorService, projectService, version);
    }
}
