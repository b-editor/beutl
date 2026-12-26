using System.Text;

namespace Beutl.Agents.Tests;

[TestFixture]
public sealed class AgentProjectInstructionsTests
{
    private DirectoryInfo _root = null!;

    private string Folder => Path.Combine(_root.FullName, "Videos", "Opener");
    private string Project => Path.Combine(Folder, "Opener.bep");

    [SetUp]
    public void SetUp()
    {
        _root = Directory.CreateTempSubdirectory("beutl-instructions-");
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Project, "{}");
    }

    [TearDown]
    public void TearDown() => _root.Delete(recursive: true);

    [Test]
    public async Task The_first_save_creates_the_file_beside_the_project()
    {
        AgentProjectInstructions instructions = await AgentProjectInstructions.LoadAsync(Project);
        Assert.That((instructions.Text, instructions.IsHiddenFromClaudeCode), Is.EqualTo((string.Empty, false)));

        await instructions.SaveAsync("- Titles are white\r\n- ロゴは動かさない\n\n", importIntoClaudeFile: false);

        Assert.That(
            File.ReadAllBytes(Path.Combine(Folder, "AGENTS.md")),
            Is.EqualTo("- Titles are white\n- ロゴは動かさない\n"u8.ToArray())
        );
        Assert.That(
            (await AgentProjectInstructions.LoadAsync(Project)).Text,
            Is.EqualTo("- Titles are white\n- ロゴは動かさない\n")
        );
    }

    [Test]
    public async Task A_file_keeps_its_line_endings_and_its_byte_order_mark()
    {
        Write("AGENTS.md", "\uFEFF# Rules\r\n- One\r\n");
        AgentProjectInstructions instructions = await AgentProjectInstructions.LoadAsync(Project);
        Assert.That(instructions.Text, Is.EqualTo("# Rules\n- One\n"));

        await instructions.SaveAsync("# Rules\n- One\n- Two", importIntoClaudeFile: false);

        Assert.That(
            File.ReadAllBytes(Path.Combine(Folder, "AGENTS.md")),
            Is.EqualTo("\uFEFF# Rules\r\n- One\r\n- Two\r\n"u8.ToArray())
        );
    }

    [Test]
    public async Task A_change_by_something_else_is_noticed()
    {
        AgentProjectInstructions instructions = await AgentProjectInstructions.LoadAsync(Project);
        Assert.That(await instructions.IsChangedElsewhereAsync(), Is.False);
        Write("AGENTS.md", "By the agent");
        Assert.That(await instructions.IsChangedElsewhereAsync(), Is.True);

        instructions = await AgentProjectInstructions.LoadAsync(Project);
        Assert.That(await instructions.IsChangedElsewhereAsync(), Is.False);
        await instructions.SaveAsync("By the user", importIntoClaudeFile: false);
        Assert.That(await instructions.IsChangedElsewhereAsync(), Is.False);
        File.Delete(Path.Combine(Folder, "AGENTS.md"));
        Assert.That(await instructions.IsChangedElsewhereAsync(), Is.True);
    }

    [Test]
    public void A_file_in_another_encoding_is_not_opened_as_saving_it_would_ruin_it()
    {
        File.WriteAllBytes(Path.Combine(Folder, "AGENTS.md"), [0x83, 0x89, 0x83, 0x78]);
        Assert.That(
            async () => await AgentProjectInstructions.LoadAsync(Project),
            Throws.InstanceOf<DecoderFallbackException>()
        );
    }

    // As Claude Code 2.1.355 has it: any CLAUDE.md with a text, in the folder or above, keeps it from reading AGENTS.md, unless
    // one of them imports it.
    [TestCase(false)]
    [TestCase(true, "CLAUDE.md", "Use Japanese")]
    [TestCase(false, "CLAUDE.md", "")]
    [TestCase(true, ".claude/CLAUDE.md", "Use Japanese")]
    [TestCase(true, "CLAUDE.local.md", "Use Japanese")]
    [TestCase(true, "../../CLAUDE.md", "Use Japanese")]
    [TestCase(true, "../.claude/CLAUDE.md", "Use Japanese")]
    [TestCase(false, "CLAUDE.md", "Use Japanese\n\n@AGENTS.md\n")]
    [TestCase(false, "CLAUDE.md", "The rules are in @./AGENTS.md, too.")]
    [TestCase(true, "CLAUDE.md", "The rules are in `@AGENTS.md`")]
    [TestCase(true, "CLAUDE.md", "Write to me@AGENTS.md")]
    [TestCase(true, "CLAUDE.md", "@../AGENTS.md")]
    [TestCase(false, ".claude/CLAUDE.md", "@../AGENTS.md")]
    [TestCase(false, "../../CLAUDE.md", "@Videos/Opener/AGENTS.md")]
    [TestCase(false, "../../CLAUDE.md", "Use Japanese", "CLAUDE.md", "@AGENTS.md")]
    [TestCase(true, "CLAUDE.local.md", "@AGENTS.md")]
    public async Task Claude_code_reads_its_own_files_instead_unless_one_imports_the_instructions(
        bool isHidden,
        params string[] files
    )
    {
        for (int i = 0; i < files.Length; i += 2)
            Write(files[i], files[i + 1]);
        Assert.That((await AgentProjectInstructions.LoadAsync(Project)).IsHiddenFromClaudeCode, Is.EqualTo(isHidden));
    }

    [Test]
    [Platform(Exclude = "Win", Reason = "Links need a privilege there.")]
    public async Task A_link_between_the_two_files_serves_both()
    {
        Write("AGENTS.md", "- One\n");
        File.CreateSymbolicLink(Path.Combine(Folder, "CLAUDE.md"), "AGENTS.md");
        Assert.That((await AgentProjectInstructions.LoadAsync(Project)).IsHiddenFromClaudeCode, Is.False);

        File.Move(Path.Combine(Folder, "AGENTS.md"), Path.Combine(Folder, "own"));
        File.Delete(Path.Combine(Folder, "CLAUDE.md"));
        File.Move(Path.Combine(Folder, "own"), Path.Combine(Folder, "CLAUDE.md"));
        File.CreateSymbolicLink(Path.Combine(Folder, "AGENTS.md"), "CLAUDE.md");
        AgentProjectInstructions instructions = await AgentProjectInstructions.LoadAsync(Project);
        Assert.That(instructions.IsHiddenFromClaudeCode, Is.False);
        await instructions.SaveAsync("- Two", importIntoClaudeFile: false);
        Assert.That(
            File.ReadAllText(Path.Combine(Folder, "CLAUDE.md")),
            Is.EqualTo("- Two\n"),
            "The link has been replaced by a file."
        );
    }

    [TestCase(null, "@AGENTS.md\n")]
    [TestCase("", "@AGENTS.md\n")]
    [TestCase("Use Japanese", "Use Japanese\n\n@AGENTS.md\n")]
    [TestCase("Use Japanese\n", "Use Japanese\n\n@AGENTS.md\n")]
    [TestCase("Use Japanese\r\n", "Use Japanese\r\n\r\n@AGENTS.md\r\n")]
    public async Task The_import_goes_to_the_end_of_the_projects_file(string? before, string after)
    {
        Write("../CLAUDE.md", "Use Japanese");
        if (before is not null)
            Write("CLAUDE.md", before);
        AgentProjectInstructions instructions = await AgentProjectInstructions.LoadAsync(Project);
        Assert.That(instructions.IsHiddenFromClaudeCode, Is.True);

        await instructions.SaveAsync("- One", importIntoClaudeFile: true);

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(Path.Combine(Folder, "CLAUDE.md")), Is.EqualTo(after));
            Assert.That(File.ReadAllText(Path.Combine(Folder, "..", "CLAUDE.md")), Is.EqualTo("Use Japanese"));
        });
        Assert.That((await AgentProjectInstructions.LoadAsync(Project)).IsHiddenFromClaudeCode, Is.False);
    }

    // As PowerShell 5 writes it with >.
    [Test]
    public async Task The_import_is_written_in_the_encoding_of_the_file()
    {
        string path = Path.Combine(Folder, "CLAUDE.md");
        File.WriteAllText(path, "Use Japanese\r\n", Encoding.Unicode);
        await (await AgentProjectInstructions.LoadAsync(Project)).SaveAsync("- One", importIntoClaudeFile: true);
        Assert.That(
            File.ReadAllBytes(path),
            Is.EqualTo(
                Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("Use Japanese\r\n\r\n@AGENTS.md\r\n"))
            )
        );
    }

    [Test]
    public async Task Nothing_changes_when_the_import_fails()
    {
        Write("AGENTS.md", "- One\n");
        // A folder in place of the file cannot be written to on any system, whoever tries.
        Directory.CreateDirectory(Path.Combine(Folder, "CLAUDE.md"));
        AgentProjectInstructions instructions = await AgentProjectInstructions.LoadAsync(Project);
        Assert.That(
            async () => await instructions.SaveAsync("- Two", importIntoClaudeFile: true),
            Throws.InstanceOf<UnauthorizedAccessException>().Or.InstanceOf<IOException>()
        );
        Assert.That(File.ReadAllText(Path.Combine(Folder, "AGENTS.md")), Is.EqualTo("- One\n"));
    }

    private void Write(string path, string text)
    {
        path = Path.GetFullPath(path, Folder);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
}
