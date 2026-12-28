using System.Text.Json;
using System.Text.Json.Serialization;

namespace Beutl.RemoteControl;

// A phone this desktop's user approved, or a computer that this one is linked with.
public sealed record RemoteTrustedDevice(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("platform")] string Platform,
    [property: JsonPropertyName("approvedAt")] DateTimeOffset ApprovedAt);

// What remote control keeps on this desktop, in one folder of the Beutl home: the desktop's key pair (identity.key,
// PKCS#8) and state.json (whether control from a phone is allowed, the approved phones and the linked computers).
// Nothing here is synced between machines: each desktop has its own key and approves its own phones and computers.
public sealed class RemoteDeviceStore
{
    private const string IdentityFile = "identity.key";
    private const string StateFile = "state.json";
    private static readonly JsonSerializerOptions s_options = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string _directory;
    private State _state;

    public RemoteDeviceStore(string directory)
    {
        _directory = directory;
        _state = Read();
    }

    public event EventHandler? Changed;

    public bool AllowControl { get { lock (_gate) return _state.AllowControl; } }

    // The approved phones.
    public IReadOnlyList<RemoteTrustedDevice> Devices { get { lock (_gate) return _state.Devices; } }

    // The linked computers.
    public IReadOnlyList<RemoteTrustedDevice> Computers { get { lock (_gate) return _state.Computers; } }

    // The keys of computers that may count on a link which is not here: they are still to be told.
    public IReadOnlyList<string> UnlinkedComputers { get { lock (_gate) return _state.Unlinked; } }

    // Whether the key is an approved phone's.
    public bool IsTrusted(RemotePublicKey key)
    {
        lock (_gate) return _state.Devices.Any(device => device.Key == key.Value);
    }

    public bool IsLinked(RemotePublicKey key)
    {
        lock (_gate) return _state.Computers.Any(computer => computer.Key == key.Value);
    }

    // Approved phones and linked computers belong to the signed-in account. Signing in to another account forgets
    // them, so a later account does not inherit the earlier account's; signing out keeps them for the same account.
    // A state file written before accounts were recorded keeps its phones for the first account that signs in.
    public void SetAccount(string? account)
    {
        account = string.IsNullOrWhiteSpace(account) ? null : account;
        if (account is null) return;
        bool devicesChanged = false;
        Exception? failure = null;
        lock (_gate)
        {
            // Checked before reloading too: after a failed write the in-memory account is already the new one, and a
            // Changed handler (the service updating on account changes) must not re-enter this and fail forever.
            if (string.Equals(_state.Account, account, StringComparison.Ordinal)) return;
            Reload();
            if (string.Equals(_state.Account, account, StringComparison.Ordinal)) return;
            State next = _state.Account is null
                ? _state with { Account = account }
                : new State { AllowControl = _state.AllowControl, Account = account };
            devicesChanged = next.Devices.Count != _state.Devices.Count || next.Computers.Count != _state.Computers.Count;
            _state = next;
            try
            {
                WriteFile(Path.Combine(_directory, StateFile), JsonSerializer.SerializeToUtf8Bytes(next, s_options), secret: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                failure = ex;
            }
        }
        if (devicesChanged) Changed?.Invoke(this, EventArgs.Empty);
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    // Creates the key pair on first use. Only this user may read the file.
    public RemoteIdentity LoadOrCreateIdentity()
    {
        lock (_gate)
        {
            string path = Path.Combine(_directory, IdentityFile);
            if (File.Exists(path))
            {
                try { return RemoteIdentity.ImportPkcs8(File.ReadAllBytes(path)); }
                catch (System.Security.Cryptography.CryptographicException)
                {
                    // A damaged key cannot be repaired. A new one makes every phone approve this desktop again,
                    // because the phones know it by its key.
                }
            }
            var identity = RemoteIdentity.Create();
            WriteFile(path, identity.ExportPkcs8(), secret: true);
            return identity;
        }
    }

    public void SetAllowControl(bool value)
    {
        lock (_gate)
        {
            Reload();
            if (_state.AllowControl == value) return;
            Save(_state with { AllowControl = value });
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Trust(RemoteTrustedDevice device)
    {
        lock (_gate)
        {
            Reload();
            Save(_state with { Devices = [.. _state.Devices.Where(d => d.Key != device.Key), device] });
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public bool Remove(string key)
    {
        lock (_gate)
        {
            Reload();
            if (_state.Devices.All(device => device.Key != key)) return false;
            Save(_state with { Devices = [.. _state.Devices.Where(device => device.Key != key)] });
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    // A key belongs to one device, so it is no approved phone any more. What an earlier end of the link left to tell
    // is taken back.
    public void Link(RemoteTrustedDevice computer)
    {
        lock (_gate)
        {
            Reload();
            Save(_state with
            {
                Devices = [.. _state.Devices.Where(device => device.Key != computer.Key)],
                Computers = [.. _state.Computers.Where(c => c.Key != computer.Key), computer],
                Unlinked = [.. _state.Unlinked.Where(key => key != computer.Key)],
            });
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // With tell, the computer stays in UnlinkedComputers until it has been told.
    public bool Unlink(string key, bool tell)
    {
        lock (_gate)
        {
            Reload();
            if (_state.Computers.All(computer => computer.Key != key)) return false;
            Save(_state with
            {
                Computers = [.. _state.Computers.Where(computer => computer.Key != key)],
                Unlinked = tell ? [.. _state.Unlinked.Where(k => k != key), key] : _state.Unlinked,
            });
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    // The computer may count on a link that has not been made here. Link takes this back.
    public void RememberUnlinked(string key)
    {
        lock (_gate)
        {
            Reload();
            if (!_state.Unlinked.Contains(key) && _state.Computers.All(computer => computer.Key != key))
                Save(_state with { Unlinked = [.. _state.Unlinked, key] });
        }
    }

    // The computer knows that there is no link.
    public void ForgetUnlinked(string key)
    {
        lock (_gate)
        {
            Reload();
            if (_state.Unlinked.Contains(key))
                Save(_state with { Unlinked = [.. _state.Unlinked.Where(k => k != key)] });
        }
    }

    // Another Beutl process with the same home may have changed the file since; build each change on what it holds.
    private void Reload() => _state = Read();

    private State Read()
    {
        try
        {
            string path = Path.Combine(_directory, StateFile);
            if (File.Exists(path))
                return JsonSerializer.Deserialize<State>(File.ReadAllBytes(path), s_options) ?? new State();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // An unreadable file approves nobody and keeps control off until the user turns it on again.
        }
        return new State();
    }

    private void Save(State state)
    {
        WriteFile(Path.Combine(_directory, StateFile), JsonSerializer.SerializeToUtf8Bytes(state, s_options), secret: false);
        _state = state;
    }

    // Writes beside the target, then replaces it, so a crash leaves the old file or the new one.
    private void WriteFile(string path, byte[] contents, bool secret)
    {
        Directory.CreateDirectory(_directory);
        // A name of its own, so two processes writing at once do not write into one file.
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (secret && !OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(contents);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            // A failed write is retried, as on a full disk; leave no temporary file behind for each attempt.
            File.Delete(temporary);
            throw;
        }
    }

    private sealed record State
    {
        [JsonPropertyName("allowControl")]
        public bool AllowControl { get; init; }

        [JsonPropertyName("account")]
        public string? Account { get; init; }

        [JsonPropertyName("devices")]
        public IReadOnlyList<RemoteTrustedDevice> Devices { get; init; } = [];

        [JsonPropertyName("computers")]
        public IReadOnlyList<RemoteTrustedDevice> Computers { get; init; } = [];

        [JsonPropertyName("unlinked")]
        public IReadOnlyList<string> Unlinked { get; init; } = [];
    }
}
