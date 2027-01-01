using Beutl.Language;

namespace Beutl.Controls;

public sealed class RenameFlyout : TextInputFlyout
{
    public RenameFlyout() : this(selectsName: false)
    {
    }

    // selectsName is for what is typed to replace the name at once, as after a key or for a name that was only made up.
    internal RenameFlyout(bool selectsName) : base(Strings.Rename, null, selectsName)
    {
    }
}
