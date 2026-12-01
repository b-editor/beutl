namespace Beutl.Api.Services.SettingsSync;

// How settings sync treats a key of settings.json (#5084).
internal enum SettingSyncScope
{
    // One value for every environment, which a user can split per environment.
    Shared,

    // Each environment keeps its own value from the start, because the value depends on the machine.
    PerEnvironment,

    // Never leaves the machine.
    NotSynced,
}
