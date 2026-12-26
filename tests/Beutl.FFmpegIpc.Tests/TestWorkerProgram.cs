namespace Beutl.FFmpegIpc.Tests;

// The entry point of the test assembly when a test runs it as a second process (dotnet exec <assembly> <argument> ...), for
// what only a process of its own can show. VSTest never calls it: it loads the assembly and runs the tests.
internal static class TestWorkerProgram
{
    public const string SharedMemoryOwnerArgument = "--shared-memory-owner";

    private static int Main(string[] args)
    {
        switch (args)
        {
            case [SharedMemoryOwnerArgument, var name, var capacity, var readyPath]:
                SharedMemoryBackingTests.RunOwnerWorker(name, long.Parse(capacity), readyPath);
                return 0;
            default:
                Console.Error.WriteLine(
                    "Run tests with dotnet test. Direct execution requires a supported worker argument."
                );
                return 2;
        }
    }
}
