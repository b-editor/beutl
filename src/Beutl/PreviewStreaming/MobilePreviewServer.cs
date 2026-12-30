using System.Security.Cryptography;
using Beutl.FFmpegIpc;
using Beutl.Services.ComputerExports;

namespace Beutl.PreviewStreaming;

// Publishes media from the editor to WebRTC peers. Pairing, signaling and the viewer
// page are hosted by Beutl Web; the desktop does not serve HTTP or embed a web UI.
internal sealed partial class MobilePreviewServer : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, string> _paired = [];
    private string _pairingCode = "";
    private DateTimeOffset _codeExpires;
    private Task? _disposeTask;
    private Task _encoderTask = Task.CompletedTask;
    private bool _hasHdrViewer;
    private bool _videoEncoderNeedsRestart;
    private bool _audioEncoderNeedsRestart;

    private MobilePreviewServer() { }

    internal Uri Endpoint { get; private set; } = null!;
    internal string PairingCode { get { lock (_gate) return _pairingCode; } }
    internal DateTimeOffset CodeExpires { get { lock (_gate) return _codeExpires; } }
    internal bool HasViewer { get { lock (_gate) return _peers.Count != 0; } }
    internal bool HasHdrViewer { get { lock (_gate) return _hasHdrViewer; } }
    internal event EventHandler? HdrDemandChanged;
    internal event EventHandler? ClientsChanged;

    // Publish only the final state of an offer: SetViewer registers it before the transport can reject it.
    private bool UpdateHdrDemand()
    {
        lock (_gate)
        {
            bool required = !_stop.IsCancellationRequested && !_hdrUnavailable && _peers.Values.Any(viewer => viewer.Hdr);
            if (_hasHdrViewer == required) return false;
            _hasHdrViewer = required;
            return true;
        }
    }

    internal void RenewPairingCode()
    {
        lock (_gate)
        {
            _pairingCode = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            _codeExpires = DateTimeOffset.UtcNow.AddMinutes(10);
            SendRelayControl(new { type = "pairing", code = _pairingCode, expires = _codeExpires.ToUnixTimeMilliseconds() });
        }
    }

    internal (string Id, string Address)[] GetClients()
    {
        lock (_gate) return _relayClients;
    }

    internal (string Id, string Address, bool Connected)[] GetDevices()
    {
        lock (_gate)
            return _paired.Select(pair => (pair.Key, pair.Value,
                _relayClients.Any(client => client.Id == pair.Key))).ToArray();
    }

    internal void Disconnect(string id)
    {
        lock (_gate)
        {
            SendRelayControl(new { type = "disconnect", id });
            _paired.Remove(id);
        }
        ClientsChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void DisconnectAll()
    {
        lock (_gate)
        {
            SendRelayControl(new { type = "disconnectAll" });
            _paired.Clear();
        }
        RenewPairingCode();
        ClientsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnEncodingFailed(Exception error)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested) return;
            // A stopped encoder cannot recover by renegotiating a peer. End this sharing
            // session through the same lifetime path as a lost publisher connection.
            _relay?.Socket.Abort();
            // A viewer that signals directly has no such connection; it is told, and closes the stream.
            if (_directSignals is not null)
                foreach (var client in _relayClients)
                {
                    SendToViewer(client.Id, new
                    {
                        type = "error",
                        message = "encoding-failed",
                        component = error is FFmpegLibrariesNotFoundException ? ComputerExportServices.FFmpegId : null,
                    });
                }
        }
    }

    public ValueTask DisposeAsync()
    {
        Task disposal;
        lock (_gate) disposal = _disposeTask ??= DisposeCoreAsync();
        if (UpdateHdrDemand()) HdrDemandChanged?.Invoke(this, EventArgs.Empty);
        return new ValueTask(disposal);
    }

    private async Task DisposeCoreAsync()
    {
        // Closing the publisher socket ends the room and revokes all pairings on the Web side.
        _stop.Cancel();
        _latest?.Dispose();
        _latest = null;
        EndAllControls();
        await Task.WhenAll(_encoderTask, _audioTask, _relayTask).ConfigureAwait(false);
        await _transportGate.WaitAsync().ConfigureAwait(false);
        try { if (_transport is not null) await _transport.DisposeAsync().ConfigureAwait(false); }
        finally { _transportGate.Release(); }
    }
}
