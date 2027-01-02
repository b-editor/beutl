using System.Diagnostics.CodeAnalysis;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Beutl.FFmpegIpc.SharedMemory;

/// <summary>
/// クロスプラットフォーム対応の共有メモリバッファ。
/// Windows: ページファイル共有メモリ
/// Linux: /dev/shm を使用（RAMディスク）
/// macOS: POSIX shm_open + mmap（サンドボックス等で失敗時は一時ファイルへフォールバック）
/// </summary>
public sealed class SharedMemoryBuffer : IDisposable
{
    private readonly MemoryMappedFile? _mmf;
    private readonly MemoryMappedViewAccessor? _accessor;
    private readonly nint _posixPtr;
    private readonly string? _posixName;
    private readonly string? _filePath;
    private readonly bool _ownsBacking;
    // Bit 31 = disposed flag; bits 0..30 = live reference count (1 owner + active leases/POSIX pointers).
    private const int DisposedBit = unchecked((int)0x80000000);
    private const int RefCountMask = 0x7FFFFFFF;
    private int _refState = 1;
    private int _backingUnlinked;

    private SharedMemoryBuffer(
        MemoryMappedFile mmf, MemoryMappedViewAccessor accessor,
        string name, long capacity, string? filePath, bool ownsBacking)
    {
        _mmf = mmf;
        _accessor = accessor;
        Name = name;
        Capacity = capacity;
        _filePath = filePath;
        _ownsBacking = ownsBacking;
    }

    private SharedMemoryBuffer(
        nint posixPtr, string posixName,
        string name, long capacity, bool ownsBacking)
    {
        _posixPtr = posixPtr;
        _posixName = posixName;
        Name = name;
        Capacity = capacity;
        _ownsBacking = ownsBacking;
    }

    public string Name { get; }

    public long Capacity { get; }

    /// <summary>
    /// 新しい共有メモリバッファを作成する。名前からファイルパスまたはPOSIX共有メモリを決定する。
    /// </summary>
    public static SharedMemoryBuffer Create(string name, long capacity)
    {
        ValidateName(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        if (OperatingSystem.IsWindows())
        {
            MemoryMappedFile mmf = MemoryMappedFile.CreateNew(
                name, capacity, MemoryMappedFileAccess.ReadWrite, MemoryMappedFileOptions.None, HandleInheritability.None);
            MemoryMappedViewAccessor? accessor = null;
            try
            {
                accessor = mmf.CreateViewAccessor(0, capacity);
                return new SharedMemoryBuffer(mmf, accessor, name, capacity, null, ownsBacking: true);
            }
            catch
            {
                accessor?.Dispose();
                mmf.Dispose();
                throw;
            }
        }

        if (OperatingSystem.IsMacOS() && TryCreateMacOsPosixShm(name, capacity, out SharedMemoryBuffer? posixBuffer))
        {
            return posixBuffer;
        }

        return CreateFileBacked(name, capacity);
    }

    internal static SharedMemoryBuffer CreateFileBacked(string name, long capacity)
    {
        ValidateName(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        string filePath = GetSharedMemoryPath(name);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.ReadWrite,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        FileStream? stream = new FileStream(filePath, options);
        MemoryMappedFile? fileMmf = null;
        MemoryMappedViewAccessor? fileAccessor = null;
        try
        {
            stream.SetLength(capacity);
            fileMmf = MemoryMappedFile.CreateFromFile(stream, null, capacity, MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None, leaveOpen: false);
            stream = null;
            fileAccessor = fileMmf.CreateViewAccessor(0, capacity);
            return new SharedMemoryBuffer(fileMmf, fileAccessor, name, capacity, filePath, ownsBacking: true);
        }
        catch
        {
            fileAccessor?.Dispose();
            if (fileMmf is not null)
                fileMmf.Dispose();
            else
                stream?.Dispose();

            try { File.Delete(filePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Warning: Failed to delete shared memory file '{filePath}': {ex.Message}");
            }

            throw;
        }
    }

    /// <summary>
    /// 既存の共有メモリバッファを開く。
    /// </summary>
    public static SharedMemoryBuffer Open(string name, long capacity)
    {
        ValidateName(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        if (OperatingSystem.IsWindows())
        {
            MemoryMappedFile mmf = MemoryMappedFile.OpenExisting(
                name, MemoryMappedFileRights.ReadWrite, HandleInheritability.None);
            MemoryMappedViewAccessor? accessor = null;
            try
            {
                accessor = mmf.CreateViewAccessor(0, capacity);
                return new SharedMemoryBuffer(mmf, accessor, name, capacity, null, ownsBacking: false);
            }
            catch
            {
                accessor?.Dispose();
                mmf.Dispose();
                throw;
            }
        }

        if (OperatingSystem.IsMacOS() && TryOpenMacOsPosixShm(name, capacity, out SharedMemoryBuffer? posixBuffer))
        {
            return posixBuffer;
        }

        return OpenFileBacked(name, capacity);
    }

    internal static SharedMemoryBuffer OpenFileBacked(string name, long capacity)
    {
        ValidateName(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        string filePath = GetSharedMemoryPath(name);
        FileStream? stream = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        MemoryMappedFile? fileMmf = null;
        MemoryMappedViewAccessor? fileAccessor = null;
        try
        {
            fileMmf = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None, leaveOpen: false);
            stream = null;
            fileAccessor = fileMmf.CreateViewAccessor(0, capacity);
            return new SharedMemoryBuffer(fileMmf, fileAccessor, name, capacity, filePath, ownsBacking: false);
        }
        catch
        {
            fileAccessor?.Dispose();
            if (fileMmf is not null)
                fileMmf.Dispose();
            else
                stream?.Dispose();

            throw;
        }
    }

    public unsafe byte* AcquirePointer()
    {
        if (!TryAcquireLease(out byte* ptr))
            throw new ObjectDisposedException(nameof(SharedMemoryBuffer));

        return ptr;
    }

    public void ReleasePointer() => ReleaseLease();

    /// <summary>
    /// Removes the buffer's name once both endpoints have mapped it: the POSIX shared memory name on macOS, and the
    /// backing file on Linux and in the macOS fallback. A Windows section has no name to remove, as it vanishes with its
    /// last handle. Mappings that are open stay valid until they are unmapped or their process exits, so nothing is left
    /// behind if either process is killed. Nothing can open the buffer by name afterwards, so call this only where no
    /// endpoint reopens it.
    /// </summary>
    internal void UnlinkBacking()
    {
        if (Interlocked.Exchange(ref _backingUnlinked, 1) != 0)
            return;

        if (_posixName is not null)
            _ = MacOsShm.ShmUnlink(_posixName);

        if (_filePath is not null)
        {
            try { File.Delete(_filePath); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Warning: Failed to delete shared memory file '{_filePath}': {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Removes what a buffer created under <paramref name="name"/> leaves behind when its creator dies before disposing
    /// it: the POSIX shared memory name on macOS, and the backing file on Linux and in the macOS fallback. A Windows
    /// section vanishes with its last handle, so nothing is left there. Mappings that are still open stay valid.
    /// </summary>
    internal static void TryRemoveBacking(string? name)
    {
        if (!IsValidName(name) || OperatingSystem.IsWindows())
            return;

        if (OperatingSystem.IsMacOS())
            _ = MacOsShm.ShmUnlink(ToMacOsPosixShmName(name));

        string filePath = GetSharedMemoryPath(name);
        try { File.Delete(filePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Warning: Failed to delete shared memory file '{filePath}': {ex.Message}");
        }
    }

    private bool TryAddRef()
    {
        int current = Volatile.Read(ref _refState);
        while ((current & DisposedBit) == 0 && (current & RefCountMask) > 0)
        {
            int observed = Interlocked.CompareExchange(ref _refState, current + 1, current);
            if (observed == current)
                return true;

            current = observed;
        }

        return false;
    }

    /// <summary>
    /// Pins the shared memory pointer and retains a reference so the backing mapping remains alive until
    /// <see cref="ReleaseLease"/> is called, even if <see cref="Dispose"/> runs first.
    /// </summary>
    internal unsafe bool TryAcquireLease(out byte* pointer)
    {
        if (!TryAddRef())
        {
            pointer = null;
            return false;
        }

        try
        {
            if (_accessor is not null)
            {
                byte* ptr = null;
                _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
                pointer = ptr;
                return true;
            }

            pointer = (byte*)_posixPtr;
            return true;
        }
        catch
        {
            ReleaseRef();
            throw;
        }
    }

    internal void ReleaseLease()
    {
        try
        {
            _accessor?.SafeMemoryMappedViewHandle.ReleasePointer();
        }
        finally
        {
            ReleaseRef();
        }
    }

    internal unsafe bool TryWrite(ReadOnlySpan<byte> data)
    {
        if (data.Length > Capacity)
            throw new ArgumentOutOfRangeException(nameof(data), "Write exceeds buffer capacity.");

        if (!TryAcquireLease(out byte* ptr))
            return false;

        try
        {
            data.CopyTo(new Span<byte>(ptr, data.Length));
            return true;
        }
        finally
        {
            ReleaseLease();
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (!TryWrite(data))
            throw new ObjectDisposedException(nameof(SharedMemoryBuffer));
    }

    public unsafe void Read(Span<byte> destination)
    {
        if (destination.Length > Capacity)
            throw new ArgumentOutOfRangeException(nameof(destination), "Read exceeds buffer capacity.");

        byte* ptr = AcquirePointer();
        try
        {
            new ReadOnlySpan<byte>(ptr, destination.Length).CopyTo(destination);
        }
        finally
        {
            ReleasePointer();
        }
    }

    public void Dispose()
    {
        int current = Volatile.Read(ref _refState);
        while ((current & DisposedBit) == 0)
        {
            int next = (current | DisposedBit) - 1;
            int observed = Interlocked.CompareExchange(ref _refState, next, current);
            if (observed == current)
            {
                if ((next & RefCountMask) == 0)
                    ReleaseNativeResources();
                return;
            }

            current = observed;
        }
    }

    private void ReleaseRef()
    {
        int next = Interlocked.Decrement(ref _refState);
        if ((next & RefCountMask) == 0)
        {
            ReleaseNativeResources();
        }
    }

    private void ReleaseNativeResources()
    {

        _accessor?.Dispose();
        _mmf?.Dispose();

        if (_posixPtr != 0)
            _ = MacOsShm.Munmap(_posixPtr, (nuint)Capacity);

        // Does nothing when this buffer unlinked its name already, and where another process did, there is no name left to remove.
        if (_ownsBacking)
            UnlinkBacking();
    }

    internal static string GetSharedMemoryPath(string name)
    {
        ValidateName(name);

        // Linux: /dev/shm はRAMディスクで高速
        if (OperatingSystem.IsLinux() && Directory.Exists("/dev/shm"))
        {
            return Path.Combine("/dev/shm", name);
        }

        // macOS (fallback) / Windows: 一時ディレクトリ
        return Path.Combine(Path.GetTempPath(), name);
    }

    private static bool IsValidName([NotNullWhen(true)] string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        if (name is "." or ".."
            || name.Contains("..", StringComparison.Ordinal)
            || name.Contains('/')
            || name.Contains('\\')
            || name.Contains('\0'))
        {
            return false;
        }

        return Path.GetFileName(name) == name;
    }

    private static void ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!IsValidName(name))
            throw new ArgumentException($"Invalid shared memory name '{name}'.", nameof(name));
    }

    private static string ToMacOsPosixShmName(string name)
    {
        // macOS PSHMNAMLEN is 31 bytes including leading '/'. Hash to a fixed 29-byte ASCII name.
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(name), hash);
        return "/btl_" + Convert.ToHexString(hash[..12]);
    }

    private static bool TryCreateMacOsPosixShm(string name, long capacity, [NotNullWhen(true)] out SharedMemoryBuffer? buffer)
    {
        buffer = null;
        if (capacity <= 0)
            return false;

        string posixName = ToMacOsPosixShmName(name);
        int fd = MacOsShm.ShmOpenCreate(posixName);
        if (fd < 0)
        {
            if (Marshal.GetLastPInvokeError() == MacOsShm.EExist)
                throw new IOException($"Shared memory '{name}' already exists.");

            return false;
        }

        try
        {
            if (MacOsShm.Ftruncate(fd, capacity) != 0)
            {
                _ = MacOsShm.ShmUnlink(posixName);
                return false;
            }

            nint ptr = MacOsShm.Mmap(0, (nuint)capacity, MacOsShm.ProtReadWrite, MacOsShm.MapShared, fd, 0);
            if (ptr == MacOsShm.MapFailed || ptr == 0)
            {
                _ = MacOsShm.ShmUnlink(posixName);
                return false;
            }

            buffer = new SharedMemoryBuffer(ptr, posixName, name, capacity, ownsBacking: true);
            return true;
        }
        finally
        {
            _ = MacOsShm.Close(fd);
        }
    }

    private static bool TryOpenMacOsPosixShm(string name, long capacity, [NotNullWhen(true)] out SharedMemoryBuffer? buffer)
    {
        buffer = null;
        if (capacity <= 0)
            return false;

        string posixName = ToMacOsPosixShmName(name);
        int fd = MacOsShm.ShmOpenExisting(posixName);
        if (fd < 0)
            return false;

        try
        {
            nint ptr = MacOsShm.Mmap(0, (nuint)capacity, MacOsShm.ProtReadWrite, MacOsShm.MapShared, fd, 0);
            if (ptr == MacOsShm.MapFailed || ptr == 0)
                return false;

            buffer = new SharedMemoryBuffer(ptr, posixName, name, capacity, ownsBacking: false);
            return true;
        }
        finally
        {
            _ = MacOsShm.Close(fd);
        }
    }

    private static class MacOsShm
    {
        private const string LibSystem = "/usr/lib/libSystem.B.dylib";
        private const int ORdwr = 0x0002;
        private const int OCreat = 0x0200;
        private const int OExcl = 0x0800;
        private const int Mode0600 = 0x180;
        public const int EExist = 17;
        public const int ProtReadWrite = 0x01 | 0x02;
        public const int MapShared = 0x0001;
        public static readonly nint MapFailed = -1;

        public static int ShmOpenCreate(string name)
            => RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? ShmOpenArm64(name, ORdwr | OCreat | OExcl, 0, 0, 0, 0, 0, 0, Mode0600)
                : ShmOpenX64(name, ORdwr | OCreat | OExcl, Mode0600);

        public static int ShmOpenExisting(string name)
            => RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? ShmOpenArm64(name, ORdwr, 0, 0, 0, 0, 0, 0, 0)
                : ShmOpenX64(name, ORdwr, 0);

        // macOS arm64 passes variadic args on the stack (after x0..x7); pad x2..x7 so mode lands at stack offset 0.
        [DllImport(LibSystem, EntryPoint = "shm_open", SetLastError = true)]
        private static extern int ShmOpenArm64(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
            int oflag,
            nint r2, nint r3, nint r4, nint r5, nint r6, nint r7,
            int mode);

        [DllImport(LibSystem, EntryPoint = "shm_open", SetLastError = true)]
        private static extern int ShmOpenX64(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
            int oflag,
            int mode);

        [DllImport(LibSystem, EntryPoint = "shm_unlink", SetLastError = true)]
        public static extern int ShmUnlink([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

        [DllImport(LibSystem, EntryPoint = "ftruncate", SetLastError = true)]
        public static extern int Ftruncate(int fd, long length);

        [DllImport(LibSystem, EntryPoint = "mmap", SetLastError = true)]
        public static extern nint Mmap(nint addr, nuint length, int prot, int flags, int fd, long offset);

        [DllImport(LibSystem, EntryPoint = "munmap", SetLastError = true)]
        public static extern int Munmap(nint addr, nuint length);

        [DllImport(LibSystem, EntryPoint = "close", SetLastError = true)]
        public static extern int Close(int fd);
    }
}
