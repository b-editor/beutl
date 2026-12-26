using System.Reflection;
using Beutl.Configuration;
using Beutl.Extensibility;

namespace Beutl.PublicApiContractTests;

// An extension declares how settings sync treats its settings with [SyncScope] (#5194): on the settings class, for
// every setting the class declares, or on one setting.
[TestFixture]
public sealed class SyncScopeAuthoringContractTests
{
    [Test]
    public void SyncScope_DeclaresAScopeOnASettingsClassAndOnOneSetting()
    {
        SyncScopeAttribute? onClass = typeof(AuthoredSettings).GetCustomAttribute<SyncScopeAttribute>();
        SyncScopeAttribute? onSetting = typeof(AuthoredSettings)
            .GetProperty(nameof(AuthoredSettings.ShowHints))!
            .GetCustomAttribute<SyncScopeAttribute>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(onClass?.Scope, Is.EqualTo(SettingSyncScope.PerEnvironment));
            Assert.That(onSetting?.Scope, Is.EqualTo(SettingSyncScope.Shared));
            Assert.That(
                Enum.GetNames<SettingSyncScope>(),
                Is.EqualTo(
                    new[]
                    {
                        nameof(SettingSyncScope.Shared),
                        nameof(SettingSyncScope.PerEnvironment),
                        nameof(SettingSyncScope.NotSynced),
                    }
                )
            );
        }
    }

    // What Beutl decides for its own settings beyond a scope is not an extension's to declare.
    [Test]
    public void SyncScope_HasTheScopeAndNothingElse()
    {
        string[] declared =
        [
            .. typeof(SyncScopeAttribute)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(property => property.Name),
        ];
        string[] syncTypes =
        [
            .. typeof(SyncScopeAttribute)
                .Assembly.GetExportedTypes()
                .Where(type => type.Name.Contains("Sync", StringComparison.Ordinal))
                .Select(type => type.Name),
        ];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(declared, Is.EqualTo(new[] { nameof(SyncScopeAttribute.Scope) }));
            Assert.That(syncTypes, Is.EquivalentTo(new[] { nameof(SyncScopeAttribute), nameof(SettingSyncScope) }));
        }
    }

    [SyncScope(SettingSyncScope.PerEnvironment)]
    private sealed class AuthoredSettings : ExtensionSettings
    {
        public AuthoredSettings()
        {
            ScanProperties<AuthoredSettings>();
            ThreadCount.ValueChanged += (_, _) => OnChanged();
            ShowHints.ValueChanged += (_, _) => OnChanged();
        }

        public IProperty<int> ThreadCount { get; } = Property.CreateValue(4);

        [SyncScope(SettingSyncScope.Shared)]
        public IProperty<bool> ShowHints { get; } = Property.CreateValue(true);
    }
}
