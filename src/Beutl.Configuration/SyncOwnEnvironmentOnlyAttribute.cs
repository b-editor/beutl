namespace Beutl.Configuration;

// Marks a setting that only its own environment can set (#5192): its choices are that machine's, or it decides what
// that machine allows. Another environment can show the value, and never writes it. Kept apart from SyncScopeAttribute,
// which is public API: extensions do not get this yet.
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
internal sealed class SyncOwnEnvironmentOnlyAttribute : Attribute;
