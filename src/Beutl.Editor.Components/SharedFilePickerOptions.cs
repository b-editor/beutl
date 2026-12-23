using Avalonia.Platform.Storage;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components;

public static class SharedFilePickerOptions
{
    public static FilePickerOpenOptions OpenImage()
    {
        return new()
        {
            FileTypeFilter =
            [
                new FilePickerFileType("All Images")
                {
                    Patterns = MediaFileMatcher.ImagePatterns,
                    AppleUniformTypeIdentifiers = ["public.image"],
                    MimeTypes = ["image/*"]
                }
            ]
        };
    }

    public static FilePickerSaveOptions SaveImage()
    {
        return new()
        {
            DefaultExtension = "png",
            FileTypeChoices =
            [
                new FilePickerFileType("PNG, JPEG, WebP")
                {
                    Patterns =
                    [
                        "*.png",
                        "*.jpg",
                        "*.jpeg",
                        "*.webp"
                    ],
                    AppleUniformTypeIdentifiers = ["public.png", "public.jpeg", "org.webmproject.webp"],
                    MimeTypes = ["image/png", "image/jpeg", "image/webp"]
                }
            ]
        };
    }

    public static FilePickerSaveOptions SavePngImage()
    {
        return new()
        {
            DefaultExtension = "png",
            FileTypeChoices =
            [
                new FilePickerFileType("PNG Image")
                {
                    Patterns = ["*.png"],
                    AppleUniformTypeIdentifiers = ["public.png"],
                    MimeTypes = ["image/png"]
                }
            ]
        };
    }

    public static FilePickerSaveOptions SaveVideo()
    {
        return new()
        {
            FileTypeChoices =
            [
                new FilePickerFileType("All Videos")
                {
                    Patterns =
                    [
                        "*.mp4",
                        "*.mov",
                        "*.webm",
                        "*.mkv"
                    ],
                    AppleUniformTypeIdentifiers = ["public.movie"],
                    MimeTypes = ["video/*"]
                }
            ]
        };
    }

    internal static IDisposable OwnStorageFiles(IReadOnlyList<IStorageFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        return new StorageFileOwnership(files.ToArray());
    }

    private sealed class StorageFileOwnership(IReadOnlyList<IStorageFile> files) : IDisposable
    {
        private IReadOnlyList<IStorageFile>? _files = files;

        public void Dispose()
        {
            IReadOnlyList<IStorageFile>? owned = Interlocked.Exchange(ref _files, null);
            if (owned is null)
                return;

            foreach (IStorageFile file in owned)
            {
                try
                {
                    file.Dispose();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceWarning(
                        "Failed to release a storage-picker file: {0}",
                        ex.Message);
                }
            }
        }
    }
}
