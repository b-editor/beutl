using Beutl.Language;

namespace Beutl.Controls;

public sealed class RenameFlyout : TextInputFlyout
{
    public RenameFlyout() : this(selectsName: false)
    {
    }

    // selectsName is for a name that was only made up, which what is typed then replaces.
    internal RenameFlyout(bool selectsName) : base(Strings.Rename, null, selectsName)
    {
    }
}
