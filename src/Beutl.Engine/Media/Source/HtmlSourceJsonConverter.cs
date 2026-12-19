using Beutl.IO;

namespace Beutl.Media.Source;

public sealed class HtmlSourceJsonConverter : FileSourceJsonConverter
{
    public override bool CanConvert(Type typeToConvert)
    {
        return typeToConvert.IsAssignableTo(typeof(HtmlSource));
    }

    public override IFileSource? CreateInstance(Type typeToConvert)
    {
        return new HtmlSource();
    }
}
