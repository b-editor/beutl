using Beutl.FFmpegIpc.SharedMemory;

namespace Beutl.FFmpegIpc.Tests;

[TestFixture]
public class SharedMemorySecurityTests
{
    private const int Capacity = 4096;

    [TestCase("")]
    [TestCase("   ")]
    [TestCase(".")]
    [TestCase("..")]
    [TestCase("../escape")]
    [TestCase("..\\escape")]
    [TestCase("dir/file")]
    [TestCase("dir\\file")]
    [TestCase("/abs")]
    [TestCase("foo..bar")]
    [TestCase("bad\0name")]
    public void InvalidOrTraversalName_IsRejectedByCreateOpenAndPath(string invalidName)
    {
        Assert.Multiple(() =>
        {
            Assert.That(() => SharedMemoryBuffer.Create(invalidName, Capacity), Throws.InstanceOf<ArgumentException>());
            Assert.That(() => SharedMemoryBuffer.Open(invalidName, Capacity), Throws.InstanceOf<ArgumentException>());
            Assert.That(() => SharedMemoryBuffer.GetSharedMemoryPath(invalidName), Throws.InstanceOf<ArgumentException>());
        });
    }

    [TestCase(0)]
    [TestCase(-1)]
    public void NonPositiveCapacity_IsRejectedByCreateAndOpen(long capacity)
    {
        string name = NewName();
        Assert.Multiple(() =>
        {
            Assert.That(() => SharedMemoryBuffer.Create(name, capacity), Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => SharedMemoryBuffer.Open(name, capacity), Throws.InstanceOf<ArgumentOutOfRangeException>());
        });
    }

    [Test]
    public void Create_RejectsCollisionWithExistingLiveBuffer()
    {
        string name = NewName();
        byte[] sentinel = [0x11, 0x22, 0x33, 0x44, 0x55];
        using var first = SharedMemoryBuffer.Create(name, Capacity);
        first.Write(sentinel);

        Assert.That(() => SharedMemoryBuffer.Create(name, Capacity), Throws.InstanceOf<IOException>());

        byte[] readBack = new byte[sentinel.Length];
        first.Read(readBack);
        Assert.That(readBack, Is.EqualTo(sentinel));
    }

    [Test]
    [Platform(Exclude = "Win", Reason = "Unix file permissions apply only to non-Windows file-backed shared memory.")]
    public void CreateFileBacked_SetsUnixMode0600_AndRoundTripsData()
    {
        string name = NewName();
        string path = SharedMemoryBuffer.GetSharedMemoryPath(name);
        using var owner = SharedMemoryBuffer.CreateFileBacked(name, Capacity);

        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode mode = File.GetUnixFileMode(path);
            Assert.That(mode, Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
        }

        byte[] payload = [10, 20, 30, 40, 50];
        owner.Write(payload);

        using var opener = SharedMemoryBuffer.OpenFileBacked(name, Capacity);
        byte[] readBack = new byte[payload.Length];
        opener.Read(readBack);
        Assert.That(readBack, Is.EqualTo(payload));
    }

    [Test]
    [Platform(Exclude = "Win", Reason = "File-backed CreateNew collision test targets the Unix file-backed path.")]
    public void CreateFileBacked_RejectsExistingFileWithoutDeletingOrOverwritingIt()
    {
        string name = NewName();
        string path = SharedMemoryBuffer.GetSharedMemoryPath(name);
        byte[] sentinel = [0xDE, 0xAD, 0xBE, 0xEF];
        File.WriteAllBytes(path, sentinel);
        try
        {
            Assert.That(() => SharedMemoryBuffer.CreateFileBacked(name, Capacity), Throws.InstanceOf<IOException>());
            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(path), Is.True, "failed CreateNew must not remove a pre-existing file");
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(sentinel), "failed CreateNew must not overwrite a pre-existing file");
            });
        }
        finally
        {
            TestFolders.DeleteFile(path);
        }
    }

    [Test]
    [Platform(Exclude = "Win", Reason = "File-backed creation cleanup test targets the Unix file-backed path.")]
    public void CreateFileBacked_CleansUpBackingFile_WhenAllocationFailsAfterStreamCreation()
    {
        string name = NewName();
        string path = SharedMemoryBuffer.GetSharedMemoryPath(name);

        try
        {
            Assert.That(() => SharedMemoryBuffer.CreateFileBacked(name, long.MaxValue), Throws.InstanceOf<Exception>());
            Assert.That(File.Exists(path), Is.False, "a newly created backing file must be deleted when setup throws");
        }
        finally
        {
            TestFolders.DeleteFile(path);
        }
    }

    [Test]
    [Platform(Exclude = "Win", Reason = "File-backed open cleanup test targets the Unix file-backed path.")]
    public void OpenFileBacked_LeavesBackingFileIntact_WhenViewCreationFails()
    {
        string name = NewName();
        string path = SharedMemoryBuffer.GetSharedMemoryPath(name);
        byte[] sentinel = [1, 3, 5, 7, 9];
        using var owner = SharedMemoryBuffer.CreateFileBacked(name, Capacity);
        owner.Write(sentinel);

        Assert.That(() => SharedMemoryBuffer.OpenFileBacked(name, Capacity * 4L), Throws.InstanceOf<Exception>());

        byte[] readBack = new byte[sentinel.Length];
        owner.Read(readBack);
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(path), Is.True, "a failed Open must not delete the owner's backing file");
            Assert.That(readBack, Is.EqualTo(sentinel));
        });
    }

    private static string NewName() => $"beutl-shm-sec-{Guid.NewGuid():N}";
}
