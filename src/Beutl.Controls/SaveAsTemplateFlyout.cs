using Beutl.Language;

namespace Beutl.Controls;

public sealed class SaveAsTemplateFlyout()
    : TextInputFlyout(Strings.SaveAsTemplate, Strings.EnterTemplateName, selectAllOnOpening: true);
