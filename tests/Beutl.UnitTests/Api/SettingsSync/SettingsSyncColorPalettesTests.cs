using System.Collections.Immutable;
using Beutl.Api.Services.SettingsSync;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.SettingsSync;
using Color = Avalonia.Media.Color;

namespace Beutl.UnitTests.Api.SettingsSync;

// The "color-palettes" document (#5087) end to end against the in-memory server: the user's palettes as one value.
[TestFixture]
public sealed class SettingsSyncColorPalettesTests
{
    private const string Account = SettingsSyncColorPalettesTestWorld.Account;
    private const string ColorPalettes = SettingsSyncColorPalettesTestWorld.ColorPalettes;

    private static readonly ColorPalette s_brand = new(
        "Brand",
        [new PaletteColor(0xFF112233, "Ink"), new PaletteColor(0xFF445566)]
    );
    private static readonly ColorPalette s_skin = new("Skin tones", [new PaletteColor(0xFFE0AC69)]);
    private static readonly ColorPalette s_neon = new("Neon", [new PaletteColor(0xFF39FF14, "Green")]);

    private SettingsSyncColorPalettesTestWorld _world = null!;

    [SetUp]
    public void SetUp() => _world = new SettingsSyncColorPalettesTestWorld();

    [TearDown]
    public void TearDown() => _world.Dispose();

    // The list has no ids to merge by, so the list of the environment that syncs later replaces the other's.
    [Test]
    public async Task When_two_environments_change_the_palettes_the_later_syncs_list_wins()
    {
        SettingsSyncColorPalettesTestProcess first = _world.Launch(_world.NewHome(), "PC-1");
        first.Palettes.AddPalette(PaletteScope.User, s_brand);
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncColorPalettesTestProcess second = _world.Launch(_world.NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        first.Palettes.AddPalette(PaletteScope.User, s_skin);
        second.Palettes.EditPalette(PaletteScope.User, 0, palette => palette.WithName("Renamed"));
        second.Palettes.AddPalette(PaletteScope.User, s_neon);
        await first.SyncAsync();
        Assert.That(_world.CloudPalettes(), Is.EqualTo(new[] { s_brand, s_skin }));
        await second.SyncAsync();
        await first.SyncAsync();

        ColorPalette[] later = [s_brand.WithName("Renamed"), s_neon];
        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudPalettes(), Is.EqualTo(later));
            Assert.That(first.UserPalettes, Is.EqualTo(later));
            Assert.That(second.UserPalettes, Is.EqualTo(later));
            Assert.That(first.Outbox, Is.Empty);
            Assert.That(second.Outbox, Is.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Turning_sync_on_appends_the_palettes_the_cloud_lacks_whatever_the_choice(bool replaceCloud)
    {
        SettingsSyncEnableChoice choice = replaceCloud
            ? SettingsSyncEnableChoice.ReplaceCloud
            : SettingsSyncEnableChoice.UseCloud;
        SettingsSyncColorPalettesTestProcess first = _world.Launch(_world.NewHome(), "PC-1");
        first.Palettes.SetPalettes(PaletteScope.User, [s_brand, s_skin]);
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);

        SettingsSyncColorPalettesTestProcess second = _world.Launch(_world.NewHome(), "PC-2");
        // The same name with other colors is another palette; the same name and colors is the cloud's.
        ColorPalette recolored = new("Brand", [new PaletteColor(0xFF000000)]);
        second.Palettes.SetPalettes(PaletteScope.User, [s_skin, recolored, s_neon]);
        await second.Service.EnableAsync(choice);
        await first.SyncAsync();

        ColorPalette[] union = [s_brand, s_skin, recolored, s_neon];
        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudPalettes(), Is.EqualTo(union));
            Assert.That(first.UserPalettes, Is.EqualTo(union));
            Assert.That(second.UserPalettes, Is.EqualTo(union));
            Assert.That(second.Outbox, Is.Empty);
        });
    }

    [Test]
    public async Task The_recent_colors_never_leave_the_machine()
    {
        Color red = Color.FromUInt32(0xFFFF0000);
        Color green = Color.FromUInt32(0xFF00FF00);
        Color blue = Color.FromUInt32(0xFF0000FF);
        SettingsSyncColorPalettesTestProcess first = _world.Launch(_world.NewHome(), "PC-1");
        first.Palettes.AddPalette(PaletteScope.User, s_brand);
        first.Palettes.AddRecentColor(red);
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncColorPalettesTestProcess second = _world.Launch(_world.NewHome(), "PC-2");
        second.Palettes.AddRecentColor(blue);
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);

        first.Palettes.AddRecentColor(green);
        Assert.That(first.Outbox, Is.Empty);
        first.Palettes.RemoveRecentColor(red);
        first.Palettes.ClearRecentColors();
        first.Palettes.AddRecentColor(green);
        Assert.That(first.Outbox, Is.Empty);
        await first.SyncAsync();
        await second.SyncAsync();

        string cloud = _world.Server.Read(Account, ColorPalettes)!.ToJsonString();
        Assert.Multiple(() =>
        {
            Assert.That(
                _world.Server.Read(Account, ColorPalettes)!.Select(pair => pair.Key),
                Is.EquivalentTo(new[] { "schema", SettingsSyncColorPalettesDocument.PalettesKey })
            );
            Assert.That(cloud, Does.Not.Contain("#FFFF0000").And.Not.Contain("#FF00FF00").And.Not.Contain("#FF0000FF"));
            Assert.That(first.Palettes.RecentColors, Is.EqualTo(new[] { green }));
            Assert.That(second.Palettes.RecentColors, Is.EqualTo(new[] { blue }));
            Assert.That(second.UserPalettes, Is.EqualTo(new[] { s_brand }));
        });
    }

    // Changed is what an open color picker rebuilds its palette tab on.
    [Test]
    public async Task An_apply_raises_Changed_saves_the_palettes_and_is_not_recorded()
    {
        SettingsSyncColorPalettesTestProcess first = _world.Launch(_world.NewHome(), "PC-1");
        first.Palettes.AddPalette(PaletteScope.User, s_brand);
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncColorPalettesTestProcess second = _world.Launch(_world.NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        int changes = 0;
        second.Palettes.Changed += (_, _) => changes++;

        first.Palettes.AddPalette(PaletteScope.User, s_skin);
        await first.SyncAsync();
        int puts = _world.Puts(ColorPalettes);
        await second.SyncAsync();
        // Read before the next cycle, which would send a recorded apply and leave the outbox empty again.
        IReadOnlyList<SettingsSyncOutboxEntry> recorded = second.Outbox;
        // The same list again changes nothing.
        await second.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(second.UserPalettes, Is.EqualTo(new[] { s_brand, s_skin }));
            Assert.That(changes, Is.EqualTo(1));
            // Saved: a process starting now reads them from the preferences.
            Assert.That(
                new ColorPaletteService(second.Preferences).GetPalettes(PaletteScope.User),
                Is.EqualTo(new[] { s_brand, s_skin })
            );
            Assert.That(recorded, Is.Empty);
            Assert.That(second.Outbox, Is.Empty);
            Assert.That(_world.Puts(ColorPalettes), Is.EqualTo(puts));
        });
    }

    // The cycle applies the list it pushed. A list changed during the push is in the outbox, so it stays as it is
    // here, and the next cycle sends it.
    [Test]
    public async Task A_list_changed_while_a_push_is_in_flight_survives_the_apply()
    {
        SettingsSyncColorPalettesTestProcess process = _world.Launch(_world.NewHome(), "PC-1");
        await process.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        bool edited = false;
        _world.Server.BeforePut = (_, name) =>
        {
            if (name == ColorPalettes && !edited)
            {
                edited = true;
                process.Palettes.AddPalette(PaletteScope.User, s_skin);
            }

            return Task.CompletedTask;
        };

        process.Palettes.AddPalette(PaletteScope.User, s_brand);
        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudPalettes(), Is.EqualTo(new[] { s_brand }));
            Assert.That(process.UserPalettes, Is.EqualTo(new[] { s_brand, s_skin }));
            Assert.That(
                process.Outbox.Select(entry => entry.Key),
                Is.EqualTo(new[] { SettingsSyncColorPalettesDocument.PalettesKey })
            );
        });

        await process.SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_world.CloudPalettes(), Is.EqualTo(new[] { s_brand, s_skin }));
            Assert.That(process.UserPalettes, Is.EqualTo(new[] { s_brand, s_skin }));
            Assert.That(process.Outbox, Is.Empty);
        });
    }

    [Test]
    public async Task Every_edit_of_the_users_palettes_is_recorded_and_a_projects_palettes_are_not_synced()
    {
        SettingsSyncColorPalettesTestProcess first = _world.Launch(_world.NewHome(), "PC-1");
        first.Palettes.SetPalettes(PaletteScope.User, [s_brand, s_skin]);
        await first.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        SettingsSyncColorPalettesTestProcess second = _world.Launch(_world.NewHome(), "PC-2");
        await second.Service.EnableAsync(SettingsSyncEnableChoice.UseCloud);
        var project = new ProjectHost([s_neon]);
        using IDisposable attachment = first.Palettes.AttachProjectHost(project);

        // The project's palettes are in the project's file.
        first.Palettes.AddPalette(PaletteScope.Project, new ColorPalette("Scene", []));
        first.Palettes.EditPalette(PaletteScope.Project, 0, palette => palette.AddColor(new PaletteColor(0xFF010203)));
        Assert.That(first.Outbox, Is.Empty);

        // Each edit of the user's is one more write of the one key.
        first.Palettes.MovePalette(PaletteScope.User, 0, 1);
        first.Palettes.MoveColor(PaletteScope.User, 1, 0, PaletteScope.User, 0);
        first.Palettes.RemovePalette(PaletteScope.User, 1);
        // Out of the project's palettes into the user's: the user's list goes up with it.
        first.Palettes.MovePaletteToScope(PaletteScope.Project, 0, PaletteScope.User);
        Assert.That(
            first.Outbox.Select(entry => entry.Key),
            Is.EqualTo(new[] { SettingsSyncColorPalettesDocument.PalettesKey })
        );
        await first.SyncAsync();
        await second.SyncAsync();

        ColorPalette[] expected =
        [
            new("Skin tones", [new PaletteColor(0xFFE0AC69), new PaletteColor(0xFF112233, "Ink")]),
            new("Neon", [new PaletteColor(0xFF39FF14, "Green"), new PaletteColor(0xFF010203)]),
        ];
        Assert.Multiple(() =>
        {
            Assert.That(first.UserPalettes, Is.EqualTo(expected));
            Assert.That(_world.CloudPalettes(), Is.EqualTo(expected));
            Assert.That(second.UserPalettes, Is.EqualTo(expected));
            Assert.That(project.Palettes, Is.EqualTo(new[] { new ColorPalette("Scene", []) }));
        });
    }

    private sealed class ProjectHost(ImmutableArray<ColorPalette> palettes) : IProjectColorPaletteHost
    {
        private ImmutableArray<ColorPalette> _palettes = palettes;

        public ImmutableArray<ColorPalette>? Palettes => _palettes;

        public event EventHandler? PalettesChanged;

        public bool TrySetPalettes(ImmutableArray<ColorPalette> palettes)
        {
            _palettes = palettes;
            PalettesChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
    }
}
