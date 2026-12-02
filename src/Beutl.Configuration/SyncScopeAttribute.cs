namespace Beutl.Configuration;

// The settings sync scope of a setting. On a section, it is the scope of every setting the section declares, and a
// setting's own attribute wins over it. A section whose settings differ has none of its own, so each new setting there
// needs a decision, which SettingsSyncScopesTests checks.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Property, Inherited = false)]
internal sealed class SyncScopeAttribute(SettingSyncScope scope) : Attribute
{
    public SettingSyncScope Scope { get; } = scope;

    // Whether only the setting's own environment can set it (#5192): its choices are that machine's, or it decides what
    // that machine allows. Another environment can show the value, and never writes it.
    public bool OwnEnvironmentOnly { get; init; }
}
