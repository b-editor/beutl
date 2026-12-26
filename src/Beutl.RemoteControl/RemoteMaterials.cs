using System.ComponentModel;

namespace Beutl.RemoteControl;

// Material import (#48): importing a file received by files/uploadFinish into a project's resources as a material.
// Extends "projects" with its own capability so a phone can tell an older desktop apart.
public static class RemoteMaterialMethods
{
    public const string Capability = "projects.materials";

    // Request: RemoteImportMaterialParams; result: RemoteMaterial.
    public const string Import = "materials/import";
}

[Description("The parameters of materials/import: copy a received file into a project's resources/materials folder.")]
public sealed record RemoteImportMaterialParams(
    [property: Description("The project's ID from projects/list.")] string ProjectId,
    [property: Description("The received file's ID from files/uploadFinish.")] string FileId,
    [property: Description("The material's file name; the received file's name when absent.")] string? Name = null
);

[Description("A file imported into a project's resources as a material.")]
public sealed record RemoteMaterial(
    [property: Description("The material's ID (its file name in the project's materials folder).")] string Id,
    [property: Description("The material's display name.")] string Name,
    [property: Description("The material's media type, such as \"image/jpeg\".")] string MediaType,
    [property: Description("The material file's full path on the host.")] string Path,
    [property: Description("True for an image, false for a video or other material.")] bool IsImage
);
