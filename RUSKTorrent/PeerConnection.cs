using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RuSkraping.RUSKTorrent.Messages;

namespace RuSkraping.RUSKTorrent;

/// <summary>
/// Manages a TCP connection to a single peer.
/// Handles handshake, message sending/receiving, and state management.
/// All background tasks are fully self-contained — exceptions never escape unobserved.
/// </summary>
public class PeerConnection : IDisposable
{
    public string PeerIp { get; }
    public int PeerPort { get; }
    public bool IsConnected { get; private set; }
    public bool AmChoking { get; set; } = true;
    public bool AmInterested { get; set; } = false;
    public bool PeerChoking { get; set; } = true;
    public bool PeerInterested { get; set; } = false;
    public BitField? PeerBitfield { get; private set; }
    public long BytesDownloaded;
    public long BytesUploaded;
    public byte RemotePexId { get; private set; }
    public bool Transferred => BytesDownloaded > 0 || BytesUploaded > 0;

    /// <summary>Shared µTP socket. Set by the engine when it starts.</summary>
    public static UtpService? Transports { get; set; }

    public event Action<List<PeerInfo>>? PexPeers;

    private TcpClient? _client;
    private Stream? _stream;
    private readonly byte[] _infoHash;
    private readonly string _peerId;
    private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
    private CancellationTokenSource? _cts;
    private readonly object _disconnectLock = new object();
    private int _disconnected; // 0 = not disconnected, 1 = disconnected (for thread-safe Disconnect)

    public event EventHandler<PeerMessage>? MessageReceived;
    public event EventHandler? Disconnected;

    public PeerConnection(string peerIp, int peerPort, byte[] infoHash, string peerId)
    {
        PeerIp = peerIp;
        PeerPort = peerPort;
        _infoHash = infoHash;
        _peerId = peerId;
    }

    /// <summary>
    /// Creates a PeerConnection from an already-connected TcpClient (incoming connection).
    /// The incoming handshake has already been read by PeerListener; we just need to send ours back.
    /// </summary>
    public static async Task<PeerConnection?> CreateFromIncomingAsync(
        TcpClient client, byte[] infoHash, string ourPeerId)
    {
        var remoteEp = client.Client.RemoteEndPoint;
        string peerIp = "unknown";
        int peerPort = 0;
        
        if (remoteEp is IPEndPoint ipEndPoint)
        {
            peerIp = ipEndPoint.Address.ToString();
            peerPort = ipEndPoint.Port;
        }

        var peer = new PeerConnection(peerIp, peerPort, infoHash, ourPeerId);
        
        try
        {
            peer._client = client;
            peer._stream = client.GetStream();
            peer._cts = new CancellationTokenSource();
            peer.IsConnected = true;

            // Send our handshake response
            var handshake = new Messages.HandshakeMessage
            {
                InfoHash = infoHash,
                PeerId = ourPeerId
            };
            byte[] handshakeData = handshake.Encode();
            await peer._stream.WriteAsync(handshakeData, 0, handshakeData.Length);
            await peer._stream.FlushAsync();

            ErrorLogger.LogMessage($"[PeerConnection] Incoming peer connected: {peerIp}:{peerPort}", "INFO");

            // Start receiving messages — fully observed, exceptions never escape
            _ = peer.ReceiveMessagesLoopAsync();

            return peer;
        }
        catch (Exception ex)
        {
            ErrorLogger.LogMessage($"[PeerConnection] Failed to set up incoming peer {peerIp}:{peerPort}: {ex.Message}", "WARN");
            peer.Disconnect();
            return null;
        }
    }

    /// <summary>
    /// Adopts an already-handshaked incoming stream (plain TCP or MSE) and sends our handshake.
    /// </summary>
    public static async Task<PeerConnection?> AdoptIncomingAsync(
        Stream stream, TcpClient? client, string ip, int port, byte[] infoHash, string ourPeerId)
    {
        var peer = new PeerConnection(ip, port, infoHash, ourPeerId);
        try
        {
            peer._stream = stream;
            peer._client = client;
            peer._cts = new CancellationTokenSource();
            peer.IsConnected = true;
            await peer.WriteHandshakeAsync(stream, peer._cts.Token);
            _ = peer.ReceiveMessagesLoopAsync();
            return peer;
        }
        catch (Exception ex)
        {
            ErrorLogger.LogMessage($"[PeerConnection] Failed to adopt incoming {ip}:{port}: {ex.Message}", "WARN");
            peer.Disconnect();
            return null;
        }
    }

    /// <summary>
    /// Connects with plain TCP first, the same handshake that used to start downloads.
    /// Encrypted TCP and µTP are tried only when that plain connection fails.
    /// </summary>
    public async Task<bool> ConnectAsync(int timeoutMs = 8000)
    {
        try
        {
            _cts = new CancellationTokenSource();

            Stream? stream;
            using (var plainLimit = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
            {
                plainLimit.CancelAfter(timeoutMs);
                stream = await OpenTcpAsync(encrypted: false, plainLimit.Token);
            }

            if (stream == null && !_cts.IsCancellationRequested)
            {
                using var fallbackLimit = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                fallbackLimit.CancelAfter(timeoutMs);
                stream = await OpenEncryptedTransportsAsync(fallbackLimit.Token);
            }

            if (stream == null)
            {
                Disconnect();
                return false;
            }

            _stream = stream;
            IsConnected = true;
            _ = ReceiveMessagesLoopAsync();
            return true;
        }
        catch (Exception)
        {
            Disconnect();
            return false;
        }
    }

    private async Task<Stream?> OpenEncryptedTransportsAsync(CancellationToken ct)
    {
        using var tcpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var utpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tcp = OpenTcpAsync(encrypted: true, tcpCts.Token);
        var utp = OpenUtpAsync(encrypted: true, utpCts.Token);
        var first = await Task.WhenAny(tcp, utp);
        var winner = await first;
        var other = first == tcp ? utp : tcp;
        if (winner != null)
        {
            (first == tcp ? utpCts : tcpCts).Cancel();
            _ = other.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion && t.Result != null)
                {
                    try { t.Result.Dispose(); } catch { }
                }
                else
                {
                    _ = t.Exception;
                }
            }, TaskScheduler.Default);
            return winner;
        }

        return await other;
    }

    private async Task<Stream?> OpenTcpAsync(bool encrypted, CancellationToken ct)
    {
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(PeerIp, PeerPort, ct);
            var raw = client.GetStream();
            Stream stream = raw;
            if (encrypted)
            {
                stream = await MseHandshake.WrapOutgoingAsync(raw, _infoHash, BuildHandshake(), ct);
                if (!await ReadPeerHandshakeAsync(stream, ct))
                    throw new InvalidDataException("Encrypted handshake rejected");
                ErrorLogger.LogMessage($"[PeerConnection] MSE connected {PeerIp}:{PeerPort}", "INFO");
            }
            else if (!await WriteAndReadHandshakeAsync(stream, ct))
            {
                throw new InvalidDataException("Plain handshake rejected");
            }

            _client = client;
            return stream;
        }
        catch
        {
            try { client.Close(); } catch { }
            return null;
        }
    }

    private async Task<Stream?> OpenUtpAsync(bool encrypted, CancellationToken ct)
    {
        var service = Transports;
        if (service == null)
            return null;
        if (!IPAddress.TryParse(PeerIp, out var address))
            return null;

        var conn = await service.ConnectAsync(address, PeerPort, ct);
        if (conn == null)
            return null;
        try
        {
            Stream stream = conn;
            if (encrypted)
            {
                stream = await MseHandshake.WrapOutgoingAsync(conn, _infoHash, BuildHandshake(), ct);
                if (!await ReadPeerHandshakeAsync(stream, ct))
                    throw new InvalidDataException("uTP MSE handshake rejected");
            }
            else if (!await WriteAndReadHandshakeAsync(stream, ct))
            {
                throw new InvalidDataException("uTP handshake rejected");
            }

            ErrorLogger.LogMessage($"[PeerConnection] µTP connected {PeerIp}:{PeerPort}", "INFO");
            return stream;
        }
        catch
        {
            try { conn.Dispose(); } catch { }
            return null;
        }
    }

    private byte[] BuildHandshake()
    {
        return new HandshakeMessage { InfoHash = _infoHash, PeerId = _peerId }.Encode();
    }

    private async Task WriteHandshakeAsync(Stream stream, CancellationToken ct)
    {
        byte[] handshakeData = BuildHandshake();
        await stream.WriteAsync(handshakeData, ct);
        await stream.FlushAsync(ct);
    }

    private async Task<bool> WriteAndReadHandshakeAsync(Stream stream, CancellationToken ct)
    {
        await WriteHandshakeAsync(stream, ct);
        return await ReadPeerHandshakeAsync(stream, ct);
    }

    private async Task<bool> ReadPeerHandshakeAsync(Stream stream, CancellationToken ct)
    {
        byte[] responseData = new byte[68];
        int bytesRead = 0;
        using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        handshakeCts.CancelAfter(TimeSpan.FromSeconds(8));
        while (bytesRead < 68)
        {
            int read = await stream.ReadAsync(responseData.AsMemory(bytesRead, 68 - bytesRead), handshakeCts.Token);
            if (read == 0)
                return false;
            bytesRead += read;
        }

        var response = HandshakeMessage.Decode(responseData);
        return response != null && response.InfoHash.AsSpan().SequenceEqual(_infoHash);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int readTotal = 0;
        while (readTotal < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(readTotal, buffer.Length - readTotal), ct);
            if (n == 0)
                return false;
            readTotal += n;
        }
        return true;
    }

    private void HandleExtended(byte[] messageData)
    {
        if (messageData.Length < 2)
            return;
        byte extensionId = messageData[1];
        var payload = new byte[messageData.Length - 2];
        Buffer.BlockCopy(messageData, 2, payload, 0, payload.Length);

        try
        {
            if (BencodeParser.Parse(payload) is not Dictionary<string, object?> dict)
                return;

            if (extensionId == 0)
            {
                if (dict.TryGetValue("m", out var mObj) && mObj is Dictionary<string, object?> methods
                    && methods.TryGetValue("ut_pex", out var idObj) && idObj is long id && id > 0 && id < 256)
                {
                    RemotePexId = (byte)id;
                }
                return;
            }

            if (RemotePexId == 0 || extensionId != RemotePexId)
                return;
            if (!dict.TryGetValue("added", out var addedObj) || addedObj is not byte[] added)
                return;

            var peers = new List<PeerInfo>();
            for (int i = 0; i + 6 <= added.Length; i += 6)
            {
                var ip = new IPAddress(added.AsSpan(i, 4));
                int port = (added[i + 4] << 8) | added[i + 5];
                if (port > 0)
                    peers.Add(new PeerInfo { IP = ip.ToString(), Port = port });
            }
            if (peers.Count > 0)
                PexPeers?.Invoke(peers);
        }
        catch
        {
            // Ignore a malformed extension payload.
        }
    }

    private async Task SendExtendedAsync(byte extensionId, byte[] payload)
    {
        var message = new byte[2 + payload.Length];
        message[0] = 20;
        message[1] = extensionId;
        Buffer.BlockCopy(payload, 0, message, 2, payload.Length);
        await SendPayloadAsync(message);
    }

    private async Task SendPayloadAsync(byte[] payload)
    {
        if (!IsConnected || _stream == null)
            return;
        await _sendLock.WaitAsync();
        try
        {
            if (!IsConnected || _stream == null)
                return;
            byte[] length = new byte[4];
            length[0] = (byte)(payload.Length >> 24);
            length[1] = (byte)(payload.Length >> 16);
            length[2] = (byte)(payload.Length >> 8);
            length[3] = (byte)payload.Length;
            await _stream.WriteAsync(length);
            await _stream.WriteAsync(payload);
            await _stream.FlushAsync();
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
            Disconnect();
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Wrapper that ensures ReceiveMessagesAsync never throws an unobserved exception.
    /// This is the method launched as a fire-and-forget task.
    /// </summary>
    private async Task ReceiveMessagesLoopAsync()
    {
        try
        {
            await ReceiveMessagesAsync(_cts?.Token ?? CancellationToken.None);
        }
        catch (Exception)
        {
            // All exceptions are swallowed here — this is intentional.
            // Network errors (SocketException, IOException, ObjectDisposedException,
            // OperationCanceledException) are expected when a peer disconnects or
            // when the CTS is cancelled. We MUST catch them all to prevent
            // UnobservedTaskException / AggregateException in the finalizer.
        }
        finally
        {
            Disconnect();
        }
    }

    private async Task ReceiveMessagesAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && IsConnected)
        {
            byte[] lengthBytes = new byte[4];
            if (!await ReadExactAsync(_stream!, lengthBytes, ct))
                return;

            int messageLength = (lengthBytes[0] << 24) | (lengthBytes[1] << 16) | (lengthBytes[2] << 8) | lengthBytes[3];

            // Keep-alive message
            if (messageLength == 0)
                continue;

            // Sanity check — don't allocate absurd buffers
            if (messageLength > 2 * 1024 * 1024) // 2 MB max (block = 16KB + overhead)
                return;

            byte[] messageData = new byte[messageLength];
            if (!await ReadExactAsync(_stream, messageData, ct))
                return;

            if (messageData[0] == 20)
            {
                HandleExtended(messageData);
                continue;
            }

            var message = PeerMessage.Decode(messageData);
            if (message is PieceMessage piece)
                Interlocked.Add(ref BytesDownloaded, piece.Block.Length);
            if (message != null)
                HandleMessage(message);
        }
    }

    private void HandleMessage(PeerMessage message)
    {
        switch (message.Type)
        {
            case MessageType.Choke:
                PeerChoking = true;
                break;
                
            case MessageType.Unchoke:
                PeerChoking = false;
                break;
                
            case MessageType.Interested:
                PeerInterested = true;
                break;
                
            case MessageType.NotInterested:
                PeerInterested = false;
                break;
                
            case MessageType.Have:
                var haveMsg = (HaveMessage)message;
                PeerBitfield?.SetPiece(haveMsg.PieceIndex);
                break;
                
            case MessageType.Bitfield:
                var bitfieldMsg = (BitfieldMessage)message;
                PeerBitfield = new BitField(bitfieldMsg.Bitfield, bitfieldMsg.Bitfield.Length * 8);
                break;
        }

        // Notify listeners
        MessageReceived?.Invoke(this, message);
    }

    /// <summary>
    /// Sends a message to the peer.
    /// </summary>
    public async Task SendMessageAsync(PeerMessage message)
    {
        if (!IsConnected || _stream == null)
            throw new InvalidOperationException("Not connected");

        await _sendLock.WaitAsync();
        try
        {
            // Re-check after acquiring lock — peer may have disconnected while waiting
            if (!IsConnected || _stream == null)
                throw new InvalidOperationException("Not connected");

            byte[] messageData = message.Encode();
            
            // Write message length (4 bytes, big-endian)
            byte[] lengthBytes = new byte[4];
            lengthBytes[0] = (byte)(messageData.Length >> 24);
            lengthBytes[1] = (byte)(messageData.Length >> 16);
            lengthBytes[2] = (byte)(messageData.Length >> 8);
            lengthBytes[3] = (byte)messageData.Length;

            await _stream.WriteAsync(lengthBytes, 0, 4);
            
            // Write message payload
            if (messageData.Length > 0)
            {
                await _stream.WriteAsync(messageData, 0, messageData.Length);
            }

            await _stream.FlushAsync();
        }
        catch (ObjectDisposedException)
        {
            // Stream was disposed during write — treat as disconnect
            Disconnect();
            throw new InvalidOperationException("Not connected");
        }
        catch (IOException)
        {
            Disconnect();
            throw;
        }
        catch (SocketException)
        {
            Disconnect();
            throw;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task SendBitfieldAsync(BitField bitfield)
    {
        await SendMessageAsync(new BitfieldMessage { Bitfield = bitfield.ToBytes() });
    }

    public async Task SendHaveAsync(int pieceIndex)
    {
        await SendMessageAsync(new HaveMessage { PieceIndex = pieceIndex });
    }

    public async Task SendPieceAsync(int index, int begin, byte[] block)
    {
        await SendMessageAsync(new PieceMessage { Index = index, Begin = begin, Block = block });
        Interlocked.Add(ref BytesUploaded, block.Length);
    }

    public async Task SendChokeAsync()
    {
        await SendMessageAsync(new ChokeMessage());
        AmChoking = true;
    }

    public async Task SendUnchokeAsync()
    {
        await SendMessageAsync(new UnchokeMessage());
        AmChoking = false;
    }

    public async Task SendNotInterestedAsync()
    {
        await SendMessageAsync(new NotInterestedMessage());
        AmInterested = false;
    }

    public async Task SendExtendedHandshakeAsync(int listenPort, bool allowPex)
    {
        var message = new Dictionary<string, object?>();
        if (allowPex)
            message["m"] = new Dictionary<string, object?> { ["ut_pex"] = 1 };
        message["p"] = listenPort;
        message["v"] = "RUSKTorrent 1.0";
        await SendExtendedAsync(0, BencodeParser.Encode(message));
    }

    public async Task SendPexAsync(IReadOnlyList<PeerInfo> added)
    {
        if (RemotePexId == 0 || added.Count == 0)
            return;

        var compact = new byte[added.Count * 6];
        var flags = new byte[added.Count];
        for (int i = 0; i < added.Count; i++)
        {
            var ip = IPAddress.Parse(added[i].IP).GetAddressBytes();
            if (ip.Length != 4)
                continue;
            Buffer.BlockCopy(ip, 0, compact, i * 6, 4);
            compact[i * 6 + 4] = (byte)(added[i].Port >> 8);
            compact[i * 6 + 5] = (byte)added[i].Port;
            flags[i] = 0x01; // encryption preferred
        }

        var payload = BencodeParser.Encode(new Dictionary<string, object?>
        {
            ["added"] = compact,
            ["added.f"] = flags
        });
        await SendExtendedAsync(RemotePexId, payload);
    }

    /// <summary>
    /// Sends an interested message to the peer.
    /// </summary>
    public async Task SendInterestedAsync()
    {
        await SendMessageAsync(new InterestedMessage());
        AmInterested = true;
    }

    /// <summary>
    /// Requests a block from the peer.
    /// </summary>
    public async Task RequestBlockAsync(int pieceIndex, int blockOffset, int blockLength)
    {
        var request = new RequestMessage
        {
            Index = pieceIndex,
            Begin = blockOffset,
            Length = blockLength
        };
        await SendMessageAsync(request);
    }

    /// <summary>
    /// Sends multiple block requests in a single TCP write for maximum pipelining efficiency.
    /// Each request is 17 bytes on the wire: 4 (length prefix=13) + 1 (type=6) + 4 (index) + 4 (begin) + 4 (length).
    /// </summary>
    public async Task SendRequestBatchAsync(List<(int PieceIndex, int BlockOffset, int BlockLength)> requests)
    {
        if (requests.Count == 0) return;

        if (!IsConnected || _stream == null)
            throw new InvalidOperationException("Not connected");

        await _sendLock.WaitAsync();
        try
        {
            if (!IsConnected || _stream == null)
                throw new InvalidOperationException("Not connected");

            // Build all request messages into a single buffer
            // Wire format per request: [4-byte length prefix (=13)] [1-byte type (=6)] [4-byte index] [4-byte begin] [4-byte length]
            const int bytesPerRequest = 17;
            var buffer = new byte[requests.Count * bytesPerRequest];

            for (int i = 0; i < requests.Count; i++)
            {
                int off = i * bytesPerRequest;
                var (pieceIndex, blockOffset, blockLength) = requests[i];

                // Length prefix: 13 (big-endian)
                buffer[off + 0] = 0;
                buffer[off + 1] = 0;
                buffer[off + 2] = 0;
                buffer[off + 3] = 13;

                // Message type: Request (6)
                buffer[off + 4] = 6;

                // Piece index (big-endian)
                buffer[off + 5] = (byte)(pieceIndex >> 24);
                buffer[off + 6] = (byte)(pieceIndex >> 16);
                buffer[off + 7] = (byte)(pieceIndex >> 8);
                buffer[off + 8] = (byte)pieceIndex;

                // Block offset (big-endian)
                buffer[off + 9] = (byte)(blockOffset >> 24);
                buffer[off + 10] = (byte)(blockOffset >> 16);
                buffer[off + 11] = (byte)(blockOffset >> 8);
                buffer[off + 12] = (byte)blockOffset;

                // Block length (big-endian)
                buffer[off + 13] = (byte)(blockLength >> 24);
                buffer[off + 14] = (byte)(blockLength >> 16);
                buffer[off + 15] = (byte)(blockLength >> 8);
                buffer[off + 16] = (byte)blockLength;
            }

            await _stream.WriteAsync(buffer, 0, buffer.Length);
            await _stream.FlushAsync();
        }
        catch (ObjectDisposedException)
        {
            Disconnect();
            throw new InvalidOperationException("Not connected");
        }
        catch (IOException)
        {
            Disconnect();
            throw;
        }
        catch (SocketException)
        {
            Disconnect();
            throw;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Sends a batch of Cancel messages to the peer in a single TCP write.
    /// Used by endgame mode to cancel duplicate requests when a block arrives from another peer.
    /// </summary>
    public async Task SendCancelBatchAsync(List<(int PieceIndex, int BlockOffset, int BlockLength)> cancels)
    {
        if (cancels.Count == 0) return;

        if (!IsConnected || _stream == null)
            return; // Silently skip — cancel is best-effort

        await _sendLock.WaitAsync();
        try
        {
            if (!IsConnected || _stream == null) return;

            // Wire format per cancel: [4-byte length prefix (=13)] [1-byte type (=8)] [4-byte index] [4-byte begin] [4-byte length]
            const int bytesPerCancel = 17;
            var buffer = new byte[cancels.Count * bytesPerCancel];

            for (int i = 0; i < cancels.Count; i++)
            {
                int off = i * bytesPerCancel;
                var (pieceIndex, blockOffset, blockLength) = cancels[i];

                buffer[off + 0] = 0; buffer[off + 1] = 0; buffer[off + 2] = 0; buffer[off + 3] = 13;
                buffer[off + 4] = 8; // Cancel message type

                buffer[off + 5]  = (byte)(pieceIndex >> 24);
                buffer[off + 6]  = (byte)(pieceIndex >> 16);
                buffer[off + 7]  = (byte)(pieceIndex >> 8);
                buffer[off + 8]  = (byte)pieceIndex;

                buffer[off + 9]  = (byte)(blockOffset >> 24);
                buffer[off + 10] = (byte)(blockOffset >> 16);
                buffer[off + 11] = (byte)(blockOffset >> 8);
                buffer[off + 12] = (byte)blockOffset;

                buffer[off + 13] = (byte)(blockLength >> 24);
                buffer[off + 14] = (byte)(blockLength >> 16);
                buffer[off + 15] = (byte)(blockLength >> 8);
                buffer[off + 16] = (byte)blockLength;
            }

            await _stream.WriteAsync(buffer, 0, buffer.Length);
            await _stream.FlushAsync();
        }
        catch { /* Cancel is best-effort — ignore failures */ }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Thread-safe disconnect. Only the first caller does the actual cleanup.
    /// </summary>
    public void Disconnect()
    {
        // Atomic compare-and-swap: only the first caller proceeds
        if (Interlocked.CompareExchange(ref _disconnected, 1, 0) != 0)
            return;

        IsConnected = false;

        try { _cts?.Cancel(); } catch { }
        try { _stream?.Close(); } catch { }
        try { _client?.Close(); } catch { }

        try { Disconnected?.Invoke(this, EventArgs.Empty); } catch { }
    }

    public void Dispose()
    {
        Disconnect();
        try { _sendLock?.Dispose(); } catch { }
        try { _cts?.Dispose(); } catch { }
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Observes a task's exception without awaiting it, preventing UnobservedTaskException.
    /// Used for abandoned tasks (e.g. timed-out connect attempts).
    /// </summary>
    private static void ObserveAndForget(Task task)
    {
        if (task.IsCompleted)
        {
            // Already done — just touch the Exception property to observe it
            _ = task.Exception;
            return;
        }

        task.ContinueWith(
            static t => { _ = t.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
