#:package Microsoft.CodeAnalysis.CSharp.Workspaces
// The restore would otherwise fetch the native AOT compiler and the Windows targeting pack.
#:property PublishAot=false
#:property EnableWindowsTargeting=false
// The run ends before collected profiles pay off.
#:property TieredPGO=false

// Formats the C# files that Git does not ignore, as .editorconfig says: whitespace, the order of the usings,
// the byte order mark and the final newline. `dotnet format` uses the same formatter, but it loads every project
// and runs the analyzers first, which takes minutes. The build reports what the analyzers find.
//
// Usage: dotnet run build/format.cs -- [--check] [<file or folder>...]
//   --check  List the files that need formatting, change nothing, and exit with 1 if there are any.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Unicode;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Text;

bool check = args.Contains("--check");
string[] paths = [.. args.Where(arg => arg != "--check")];
if (paths.FirstOrDefault(path => path.StartsWith('-')) is { } unknown)
{
    Console.Error.WriteLine($"Unknown option: {unknown}");
    return 2;
}

string root = Path.GetFullPath(Git("rev-parse", "--show-toplevel").TrimEnd());
string[] files = [.. ListFiles(paths is [] ? [":(top)"] : paths).Where(file => file.EndsWith(".cs", StringComparison.Ordinal))];
if (files is [])
{
    Console.Error.WriteLine("No C# files found.");
    return 2;
}

// Code under a symbol that is not defined stays as it is. These are the symbols of a default debug build.
var parseOptions = new CSharpParseOptions(
    LanguageVersion.Preview,
    preprocessorSymbols:
    [
        "DEBUG", "TRACE", "NET", "NET11_0", "NET11_0_OR_GREATER",
        "AVF_BUILD_IN", "FFMPEG_BUILD_IN", "MF_BUILD_IN",
    ]);

using var workspace = new AdhocWorkspace();
var projectId = ProjectId.CreateNewId();
Project project = workspace.AddProject(
    ProjectInfo.Create(projectId, VersionStamp.Default, "Beutl", "Beutl", LanguageNames.CSharp, parseOptions: parseOptions)
        .WithAnalyzerConfigDocuments(ListFiles([":(top)*.editorconfig"]).Select(file => DocumentInfo.Create(
            DocumentId.CreateNewId(projectId), file, loader: new FileTextLoader(file, Encoding.UTF8), filePath: file))));

var changed = new ConcurrentBag<string>();
await Parallel.ForEachAsync(files, async (file, cancellationToken) =>
{
    if (await FormatAsync(file, cancellationToken))
        changed.Add(Path.GetRelativePath(root, file));
});

foreach (string file in changed.Order(StringComparer.Ordinal))
    Console.WriteLine(file);

Console.WriteLine(check
    ? $"{changed.Count} of {files.Length} files need formatting."
    : $"Formatted {changed.Count} of {files.Length} files.");
return check && !changed.IsEmpty ? 1 : 0;

async Task<bool> FormatAsync(string file, CancellationToken cancellationToken)
{
    byte[] bytes = await File.ReadAllBytesAsync(file, cancellationToken);
    // Written back, bytes that are not UTF-8 would be lost.
    if (!Utf8.IsValid(bytes))
        throw new InvalidDataException($"{file} is not UTF-8.");

    SourceText original = SourceText.From(new MemoryStream(bytes));

    // Not added to the workspace, which would keep the syntax trees of all files in memory.
    Document document = project.AddDocument(file, original, filePath: file);
    SyntaxTree tree = (await document.GetSyntaxTreeAsync(cancellationToken))!;
    if (IsGenerated(file, await tree.GetRootAsync(cancellationToken)))
        return false;

    AnalyzerConfigOptions options = document.Project.AnalyzerOptions.AnalyzerConfigOptionsProvider.GetOptions(tree);
    document = await Formatter.FormatAsync(document, cancellationToken: cancellationToken);
    if (options.TryGetValue("dotnet_sort_system_directives_first", out _))
        document = await Formatter.OrganizeImportsAsync(document, cancellationToken);

    SourceText text = await document.GetTextAsync(cancellationToken);
    if (options.TryGetValue("insert_final_newline", out string? finalNewline) && finalNewline == "true"
        && !text.Lines[^1].Span.IsEmpty)
    {
        text = text.WithChanges(new TextChange(new TextSpan(text.Length, 0), Environment.NewLine));
    }

    bool hadBom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
    bool needsBom = options.TryGetValue("charset", out string? charset) ? charset == "utf-8-bom" : hadBom;
    if (hadBom == needsBom && text.ContentEquals(original))
        return false;

    if (!check)
        await File.WriteAllTextAsync(file, text.ToString(), new UTF8Encoding(needsBom), cancellationToken);

    return true;
}

static bool IsGenerated(string file, SyntaxNode syntaxRoot)
{
    string name = Path.GetFileNameWithoutExtension(file);
    return name.EndsWith(".g", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".designer", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".generated", StringComparison.OrdinalIgnoreCase)
        || syntaxRoot.GetLeadingTrivia().Any(trivia => trivia.ToString().Contains("<auto-generated", StringComparison.Ordinal));
}

// The files that match the paths, tracked or new, but not those that are ignored or deleted.
IEnumerable<string> ListFiles(string[] pathspecs)
{
    return Git(["ls-files", "-z", "--full-name", "--cached", "--others", "--exclude-standard", "--", .. pathspecs])
        .Split('\0', StringSplitOptions.RemoveEmptyEntries)
        .Distinct()
        .Select(file => Path.GetFullPath(file, root))
        .Where(File.Exists);
}

static string Git(params string[] arguments)
{
    using Process process = Process.Start(new ProcessStartInfo("git", arguments)
    {
        RedirectStandardOutput = true,
        StandardOutputEncoding = Encoding.UTF8,
    })!;
    string output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return process.ExitCode == 0 ? output : throw new InvalidOperationException($"git {arguments[0]} failed.");
}
