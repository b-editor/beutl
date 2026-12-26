using Beutl.Configuration;
using Beutl.Editor.Components.PreviewSettingsTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Moq;

namespace Beutl.UnitTests.Editor;

// The Preview Settings tool tab exposes PreviewSourceMode as an int so a ComboBox.SelectedIndex
// (an int) round-trips. Binding SelectedIndex to an enum-typed ReactiveProperty writes the index back
// untranslated, so toggling the combo from the tab never updates the setting.
[TestFixture, NonParallelizable]
public sealed class PreviewSettingsTabPreviewSourceModeTests
{
    [SetUp]
    public void InitializeConfiguration() => _testConfiguration = new();

    private GlobalConfiguration _testConfiguration = new();

    private PreviewSourceMode _saved;

    [SetUp]
    public void SetUp() => _saved = _testConfiguration.EditorConfig.PreviewSourceMode.Value;

    [TearDown]
    public void TearDown() => _testConfiguration.EditorConfig.PreviewSourceMode.Value = _saved;

    private PreviewSettingsTabViewModel CreateViewModel()
    {
        var factory = new Mock<IPropertyEditorFactory>();
        factory.Setup(f => f.CreateEditor(It.IsAny<IPropertyAdapter>())).Returns((IPropertyEditorContext?)null);
        var ctx = Beutl.UnitTests.TestInfrastructure.TestEditorContext.CreateMock();
        ctx.Setup(c => c.GetService(typeof(GlobalConfiguration))).Returns(_testConfiguration);
        ctx.Setup(x => x.GetService(typeof(Beutl.Media.FontManager))).Returns(TestFonts.Manager);
        ctx.Setup(x => x.GetService(typeof(Beutl.Media.Decoding.DecoderRegistry)))
            .Returns(new Beutl.Media.Decoding.DecoderRegistry(new()));
        ctx.Setup(x => x.GetService(typeof(Beutl.Services.INotificationService)))
            .Returns(new Beutl.Services.NotificationService());
        ctx.Setup(c => c.GetService(typeof(IPropertyEditorFactory))).Returns(factory.Object);
        return new PreviewSettingsTabViewModel(ctx.Object);
    }

    [Test]
    public void PreviewSourceMode_ReflectsConfigAsInt()
    {
        _testConfiguration.EditorConfig.PreviewSourceMode.Value = PreviewSourceMode.ForceOriginal;

        using PreviewSettingsTabViewModel vm = CreateViewModel();

        Assert.That(vm.PreviewSourceMode.Value, Is.EqualTo((int)PreviewSourceMode.ForceOriginal));
    }

    [Test]
    public void SettingIntValue_UpdatesConfigEnum()
    {
        _testConfiguration.EditorConfig.PreviewSourceMode.Value = PreviewSourceMode.PreferProxy;
        using PreviewSettingsTabViewModel vm = CreateViewModel();

        // The ComboBox writes back the selected index as an int; the enum setting must follow.
        vm.PreviewSourceMode.Value = (int)PreviewSourceMode.ForceOriginal;

        Assert.That(
            _testConfiguration.EditorConfig.PreviewSourceMode.Value,
            Is.EqualTo(PreviewSourceMode.ForceOriginal)
        );
    }

    // A ComboBox with no selection reports SelectedIndex -1; the write-back must not persist an undefined
    // enum (which never equals PreferProxy and would silently disable proxy preview).
    [Test]
    public void SettingOutOfRangeIndex_LeavesConfigUnchanged()
    {
        _testConfiguration.EditorConfig.PreviewSourceMode.Value = PreviewSourceMode.ForceOriginal;
        using PreviewSettingsTabViewModel vm = CreateViewModel();

        vm.PreviewSourceMode.Value = -1;

        Assert.That(
            _testConfiguration.EditorConfig.PreviewSourceMode.Value,
            Is.EqualTo(PreviewSourceMode.ForceOriginal),
            "an out-of-range index must not persist an undefined enum"
        );
    }
}
