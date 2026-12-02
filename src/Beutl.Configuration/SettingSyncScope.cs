namespace Beutl.Configuration;

/// <summary>
/// How settings sync treats a setting when a user syncs their settings between their Beutl environments. One Beutl
/// home, usually one computer, is one environment.
/// </summary>
/// <seealso cref="SyncScopeAttribute"/>
public enum SettingSyncScope
{
    /// <summary>
    /// One value for every environment: a change made in one environment reaches the others. Use it for a preference
    /// that does not depend on the computer. Where Beutl offers it, a user can still give one environment its own
    /// value.
    /// </summary>
    Shared,

    /// <summary>
    /// Each environment keeps its own value from the start, and a change made in one environment stays there. Use it
    /// for a value that depends on the computer, such as a thread count, a hardware choice or a buffer size.
    /// </summary>
    PerEnvironment,

    /// <summary>
    /// The setting never leaves the computer. This is also what a setting of an extension without a
    /// <see cref="SyncScopeAttribute"/> gets.
    /// </summary>
    NotSynced,
}
