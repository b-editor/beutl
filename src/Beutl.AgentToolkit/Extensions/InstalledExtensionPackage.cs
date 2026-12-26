namespace Beutl.AgentToolkit.Extensions;

/// <summary>
/// An extension package the profile has installed, as this host loaded it, so that what a project says about an object whose
/// type is not known here can name the package that holds it.
/// </summary>
/// <param name="Name">The package id.</param>
/// <param name="Version">The installed version.</param>
/// <param name="Assemblies">
/// The names of the assemblies the package brings, which the types it adds are written with in a project, when they could be
/// found.
/// </param>
/// <param name="LoadFailure">Null when the package loaded; otherwise one line that says why it could not.</param>
public sealed record InstalledExtensionPackage(
    string Name,
    string Version,
    IReadOnlyList<string> Assemblies,
    string? LoadFailure
);

/// <summary>
/// The extension packages the profile has installed, as this host loaded them. A project that holds objects of a type this
/// host cannot load is told which package holds it, instead of being told that the extension is not installed.
/// </summary>
public interface IInstalledExtensionPackages
{
    IReadOnlyList<InstalledExtensionPackage> Packages { get; }
}
