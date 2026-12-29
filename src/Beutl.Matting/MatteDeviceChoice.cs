namespace Beutl.Matting;

// Whether the models run on the graphics card, as the first picture on this computer has shown. Losing the file has it tried again.
internal sealed class MatteDeviceChoice(string filePath)
{
    private const string Gpu = "gpu";
    private const string Processor = "cpu";

    public bool? UsesGpu
    {
        get
        {
            try
            {
                return File.Exists(filePath)
                    ? File.ReadAllText(filePath).Trim() switch { Gpu => true, Processor => false, _ => null }
                    : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        set
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
                File.WriteAllText(filePath, value == true ? Gpu : Processor);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // It is tried again after the next start.
            }
        }
    }
}
