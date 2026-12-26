using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Beutl.IO;

namespace Beutl.Agents;

// What a project tells every agent that works in it: the AGENTS.md of the folder where their sessions start. Codex and
// OpenCode read that file. Claude Code does too, unless that folder or one above it has a CLAUDE.md, which then has to
// import it.
public sealed partial class AgentProjectInstructions
{
    public const string FileName = "AGENTS.md";
    public const string ClaudeFileName = "CLAUDE.md";
    private const string LocalClaudeFileName = "CLAUDE.local.md";

    private static readonly UTF8Encoding s_encoding = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true
    );
    private readonly string _folder;

    // As it was last read or written. Null without a file.
    private byte[]? _content;

    private AgentProjectInstructions(string folder, byte[]? content, string text, bool isHiddenFromClaudeCode)
    {
        _folder = folder;
        _content = content;
        Text = text;
        IsHiddenFromClaudeCode = isHiddenFromClaudeCode;
    }

    // The lines end in \n, however they do in the file.
    public string Text { get; }

    // Whether Claude Code reads a CLAUDE.md instead.
    public bool IsHiddenFromClaudeCode { get; }

    private string FilePath => Path.Combine(_folder, FileName);

    public static Task<AgentProjectInstructions> LoadAsync(
        string projectPath,
        CancellationToken cancellationToken = default
    ) =>
        Task.Run(
            () =>
            {
                string folder = AgentRuntimeManager.GetWorkingDirectory(projectPath);
                string path = Path.Combine(folder, FileName);
                byte[]? content = Read(path);
                string text = s_encoding.GetString(
                    content.AsSpan(HasPreamble(content) ? Encoding.UTF8.Preamble.Length : 0)
                );
                return new AgentProjectInstructions(
                    folder,
                    content,
                    text.ReplaceLineEndings("\n"),
                    IsHidden(folder, path)
                );
            },
            cancellationToken
        );

    // Whether something else has written the file since it was loaded or saved.
    public Task<bool> IsChangedElsewhereAsync() => Task.Run(() => !Read(FilePath).AsSpan().SequenceEqual(_content));

    public Task SaveAsync(string text, bool importIntoClaudeFile) =>
        Task.Run(() =>
        {
            // First, so that nothing has changed when it fails.
            if (importIntoClaudeFile)
                ImportIntoClaudeFile();
            string newLine = _content.AsSpan().IndexOf("\r\n"u8) >= 0 ? "\r\n" : "\n";
            text = text.TrimEnd();
            if (text.Length > 0)
                text = text.ReplaceLineEndings(newLine) + newLine;
            byte[] content = [.. HasPreamble(_content) ? Encoding.UTF8.Preamble : [], .. s_encoding.GetBytes(text)];
            using var staged = new StagedOutputFile(FilePath);
            File.WriteAllBytes(staged.TemporaryPath, content);
            staged.Commit(CancellationToken.None);
            _content = content;
        });

    // Differs once someone, be it the user or an agent, has changed what agents read in the folder as a session starts.
    internal static string GetVersion(string folder) =>
        Convert.ToHexString(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(
                    $"{ReadIfAny(Path.Combine(folder, FileName))}\0{ReadIfAny(Path.Combine(folder, ClaudeFileName))}"
                )
            )
        );

    private void ImportIntoClaudeFile()
    {
        string path = Path.Combine(_folder, ClaudeFileName);
        string text = string.Empty;
        Encoding encoding = s_encoding;
        if (File.Exists(path))
        {
            using var reader = new StreamReader(path, encoding, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
            encoding = reader.CurrentEncoding;
        }
        string newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string gap =
            text.Length == 0 ? string.Empty
            : text.EndsWith('\n') ? newLine
            : newLine + newLine;
        File.AppendAllText(path, $"{gap}@{FileName}{newLine}", encoding);
    }

    private static byte[]? Read(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;

    private static bool HasPreamble(byte[]? content) => content.AsSpan().StartsWith(Encoding.UTF8.Preamble);

    private static bool IsHidden(string folder, string instructions)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        bool isHidden = false;
        for (string? current = folder; current is not null; current = Path.GetDirectoryName(current))
        {
            // Sessions of the Agent tab leave the local file out, so what it imports does not count. The user's own
            // ~/.claude/CLAUDE.md is read beside either.
            isHidden |= ReadIfAny(Path.Combine(current, LocalClaudeFileName)) is not null;
            string[] names = AgentRuntimeManager.IsSamePath(current, home)
                ? [ClaudeFileName]
                : [ClaudeFileName, Path.Combine(".claude", ClaudeFileName)];
            foreach (string path in names.Select(name => Path.Combine(current, name)))
            {
                if (ReadIfAny(path) is not { } text)
                    continue;
                if (
                    IsLinkTo(path, instructions)
                    || IsLinkTo(instructions, path)
                    || Imports(path, text, instructions, home)
                )
                    return false;
                isHidden = true;
            }
        }
        return isHidden;
    }

    // Null as well when it cannot be read, as Claude Code cannot do so either.
    private static string? ReadIfAny(string path)
    {
        try
        {
            return File.Exists(path) && File.ReadAllText(path) is { Length: > 0 } text ? text : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsLinkTo(string path, string target) =>
        File.Exists(path)
        && File.ResolveLinkTarget(path, returnFinalTarget: true) is { } link
        && AgentRuntimeManager.IsSamePath(link.FullName, target);

    private static bool Imports(string path, string text, string instructions, string home) =>
        ImportPattern()
            .Matches(text)
            .Any(match =>
            {
                string import = match.Groups[1].Value;
                if (import.StartsWith("~/", StringComparison.Ordinal))
                    import = Path.Combine(home, import[2..]);
                return AgentRuntimeManager.IsSamePath(
                    Path.GetFullPath(import, Path.GetDirectoryName(path)!),
                    instructions
                );
            });

    [GeneratedRegex(@"(?<!\S)@(\S*AGENTS\.md)\b")]
    private static partial Regex ImportPattern();
}
