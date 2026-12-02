namespace Beutl.Configuration;

/// <summary>
/// Declares how settings sync treats a setting when a user syncs their settings between their Beutl environments
/// through the Beutl account.
/// </summary>
/// <remarks>
/// <para>
/// Put the attribute on a settings class, such as one derived from <c>ExtensionSettings</c>, to give every setting the
/// class declares the same scope, or on a single setting. A setting's own attribute wins over its class's.
/// </para>
/// <para>
/// A setting of an extension that has no attribute, neither its own nor its class's, is not synced: the settings of
/// an extension that declares nothing stay on the computer they were made on.
/// </para>
/// <para>
/// A setting is synced under the full name of the extension's type followed by its own name, and only while the
/// extension is loaded. Its value is sent as the settings file saves it, so do not sync a secret such as a token, or
/// a value that only means something on one computer, such as a file path. A change is noticed when the settings
/// object reports it with <c>OnChanged</c>, which is also what saves it. Settings sync sets a synced setting whenever
/// another environment changed it, also while Beutl runs, so an extension follows the changes of its settings instead
/// of reading them once.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed partial class MySettings : ExtensionSettings
/// {
///     public MySettings()
///     {
///         ScanProperties&lt;MySettings&gt;();
///         ShowHints.ValueChanged += (_, _) =&gt; OnChanged();
///         ThreadCount.ValueChanged += (_, _) =&gt; OnChanged();
///         ExecutablePath.ValueChanged += (_, _) =&gt; OnChanged();
///     }
///
///     [SyncScope(SettingSyncScope.Shared)]
///     public IProperty&lt;bool&gt; ShowHints { get; } = Property.CreateValue(true);
///
///     [SyncScope(SettingSyncScope.PerEnvironment)]
///     public IProperty&lt;int&gt; ThreadCount { get; } = Property.CreateValue(4);
///
///     // No attribute: not synced.
///     public IProperty&lt;string&gt; ExecutablePath { get; } = Property.CreateValue("");
/// }
/// </code>
/// </example>
/// <param name="scope">How settings sync treats the setting, or every setting the class declares.</param>
// Beutl's own settings must each have a scope: on a section it is the scope of every setting the section declares, and
// a section whose settings differ has none of its own, so each new setting there needs a decision, which
// SettingsSyncScopesTests checks.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Property, Inherited = false)]
public sealed class SyncScopeAttribute(SettingSyncScope scope) : Attribute
{
    /// <summary>
    /// Gets how settings sync treats the setting, or every setting the class declares.
    /// </summary>
    public SettingSyncScope Scope { get; } = scope;
}
