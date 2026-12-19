using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace RuSkraping.RUSKTorrent;

/// <summary>
/// Outgoing and incoming µTP (BEP 29) connections on one UDP socket.
/// Reliable, ordered bytes with a small send window. Enough to talk to peers that refuse TCP.
/// </summary>
public sealed class UtpService : IDisposable
{
    public const int MaxPayload = 1200;

    private readonly ConcurrentDictionary<ushort, UtpConnection> _byRecvId = new();
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private int _running;

    public event Action<UtpConnection>? Incoming;

    public int Port { get; private set; }

    public void Start(int preferredPort)
    {
        if (Interlocked.Exchange(ref _running, 1) == 1)
            return;

        _udp = new UdpClient(AddressFamily.InterNetwork);
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        try
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            _udp.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
        }
        catch { }

        try
        {
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, preferredPort));
        }
        catch
        {
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        }

        Port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        _cts = new CancellationTokenSource();
        ErrorLogger.LogMessage($"[uTP] Listening on UDP {Port}", "INFO");
        _ = ReceiveLoop(_cts.Token);
    }

    public async Task<UtpConnection?> ConnectAsync(IPAddress address, int port, CancellationToken ct)
    {
        if (_udp == null)
            return null;

        var conn = new UtpConnection(_udp, new IPEndPoint(address, port), isInitiator: true);
        if (!_byRecvId.TryAdd(conn.RecvId, conn))
            return null;
        conn.Start();

        try
        {
            if (!await conn.WaitConnectedAsync(ct))
            {
                _byRecvId.TryRemove(conn.RecvId, out _);
                conn.Dispose();
                return null;
            }
            return conn;
        }
        catch
        {
            _byRecvId.TryRemove(conn.RecvId, out _);
            conn.Dispose();
            return null;
        }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _udp?.Dispose(); } catch { }
        foreach (var conn in _byRecvId.Values)
            conn.Dispose();
        _byRecvId.Clear();
    }

    private async Task ReceiveLoop(CancellationToken ct)
    {
        var udp = _udp;
        if (udp == null)
            return;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct);
                Handle(result.Buffer, result.RemoteEndPoint);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { }
            catch (Exception ex)
            {
                ErrorLogger.LogMessage($"[uTP] Receive error: {ex.Message}", "WARN");
            }
        }
    }

    private void Handle(byte[] packet, IPEndPoint remote)
    {
        if (packet.Length < 20)
            return;
        var header = UtpPacket.Parse(packet);
        if (header.Version != 1)
            return;

        if (header.Type == UtpType.Syn)
        {
            ushort recvId = (ushort)(header.ConnectionId + 1);
            if (_byRecvId.ContainsKey(recvId))
                return;
            var conn = new UtpConnection(_udp!, remote, isInitiator: false);
            conn.AcceptSyn(header);
            if (_byRecvId.TryAdd(conn.RecvId, conn))
            {
                ErrorLogger.LogMessage($"[uTP] Incoming from {remote}", "INFO");
                Incoming?.Invoke(conn);
            }
            else
            {
                conn.Dispose();
            }
            return;
        }

        if (_byRecvId.TryGetValue(header.ConnectionId, out var existing))
            existing.OnPacket(header);
    }

    internal void Forget(ushort recvId) => _byRecvId.TryRemove(recvId, out _);
}

public enum UtpType : byte
{
    Data = 0,
    Fin = 1,
    State = 2,
    Reset = 3,
    Syn = 4
}

public sealed class UtpConnection : Stream
{
    private readonly UdpClient _udp;
    private readonly IPEndPoint _remote;
    private readonly bool _initiator;
    private readonly object _lock = new();
    private readonly SortedDictionary<ushort, byte[]> _incoming = new();
    private readonly SortedDictionary<ushort, (byte[] Packet, long SentAt)> _inflight = new();
    private readonly MemoryStream _readable = new();
    private readonly Queue<byte[]> _outbound = new();
    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cts = new();

    private ushort _seq;
    private ushort _ack;
    private int _window = 8;
    private bool _established;
    private bool _closed;
    private int _readableOffset;
    private uint _theirTimestamp;

    public ushort RecvId { get; private set; }
    public ushort SendId { get; private set; }
    public IPEndPoint Remote => _remote;

    public UtpConnection(UdpClient udp, IPEndPoint remote, bool isInitiator)
    {
        _udp = udp;
        _remote = remote;
        _initiator = isInitiator;
        if (isInitiator)
        {
            RecvId = (ushort)Random.Shared.Next(1, ushort.MaxValue);
            SendId = (ushort)(RecvId + 1);
            _seq = (ushort)Random.Shared.Next(1, ushort.MaxValue);
        }
        _ = RetransmitLoop(_cts.Token);
    }

    public void Start()
    {
        if (_initiator)
            Send(UtpType.Syn, ReadOnlySpan<byte>.Empty, advanceSeq: true);
    }

    public void AcceptSyn(UtpPacket syn)
    {
        // The SYN connection id is what the initiator receives on, so it is our send id.
        SendId = syn.ConnectionId;
        RecvId = (ushort)(syn.ConnectionId + 1);
        _ack = syn.SeqNr;
        _seq = (ushort)Random.Shared.Next(1, ushort.MaxValue);
        _theirTimestamp = syn.Timestamp;
        _established = true;
        Send(UtpType.State, ReadOnlySpan<byte>.Empty, advanceSeq: false);
        _connected.TrySetResult();
    }

    public async Task<bool> WaitConnectedAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            await _connected.Task.WaitAsync(timeout.Token);
            return _established;
        }
        catch
        {
            return false;
        }
    }

    public void OnPacket(UtpPacket packet)
    {
        lock (_lock)
        {
            if (_closed)
                return;
            _theirTimestamp = packet.Timestamp;
            AckUpTo(packet.AckNr);

            if (packet.Type == UtpType.Reset)
            {
                Fail(new IOException("uTP reset"));
                return;
            }

            if (packet.Type == UtpType.State && !_established)
            {
                if (packet.AckNr == (ushort)(_seq - 1))
                {
                    _established = true;
                    _ack = packet.SeqNr;
                    _connected.TrySetResult();
                }
                return;
            }

            if (packet.Type is UtpType.Data or UtpType.Fin)
            {
                ushort expected = (ushort)(_ack + 1);
                if (packet.SeqNr == expected)
                {
                    Deliver(packet.Payload);
                    _ack = packet.SeqNr;
                    DrainReorder();
                    Send(UtpType.State, ReadOnlySpan<byte>.Empty, advanceSeq: false);
                }
                else if (SeqAfter(packet.SeqNr, _ack) && !_incoming.ContainsKey(packet.SeqNr))
                {
                    _incoming[packet.SeqNr] = packet.Payload;
                    Send(UtpType.State, ReadOnlySpan<byte>.Empty, advanceSeq: false);
                }

                if (packet.Type == UtpType.Fin)
                    _closed = true;
            }
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        while (true)
        {
            lock (_lock)
            {
                int available = (int)_readable.Length - _readableOffset;
                if (available > 0)
                {
                    _readable.Position = _readableOffset;
                    int n = _readable.Read(buffer, offset, Math.Min(count, available));
                    _readableOffset += n;
                    if (_readableOffset > 64 * 1024)
                        CompactReadable();
                    return n;
                }
                if (_closed)
                    return 0;
            }
            await Task.Delay(15, cancellationToken);
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var tmp = new byte[buffer.Length];
        int n = await ReadAsync(tmp, 0, tmp.Length, cancellationToken);
        if (n > 0)
            tmp.AsSpan(0, n).CopyTo(buffer.Span);
        return n;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        int sent = 0;
        while (sent < count)
        {
            int n = Math.Min(UtpService.MaxPayload, count - sent);
            var chunk = new byte[n];
            Buffer.BlockCopy(buffer, offset + sent, chunk, 0, n);
            lock (_lock)
            {
                _outbound.Enqueue(chunk);
                Pump();
            }
            sent += n;
        }
        return Task.CompletedTask;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        return new ValueTask(WriteAsync(buffer.ToArray(), 0, buffer.Length, cancellationToken));
    }

    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (_closed)
            return;
        try { Send(UtpType.Fin, ReadOnlySpan<byte>.Empty, advanceSeq: true); } catch { }
        _closed = true;
        try { _cts.Cancel(); } catch { }
        _connected.TrySetResult();
        base.Dispose(disposing);
    }

    private async Task RetransmitLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(200, ct);
                lock (_lock)
                {
                    long now = Environment.TickCount64;
                    var stale = new List<ushort>();
                    foreach (var kv in _inflight)
                    {
                        if (now - kv.Value.SentAt > 1000)
                            stale.Add(kv.Key);
                    }
                    foreach (var key in stale)
                    {
                        if (!_inflight.TryGetValue(key, out var entry))
                            continue;
                        try { _udp.Send(entry.Packet, entry.Packet.Length, _remote); } catch { }
                        _inflight[key] = (entry.Packet, now);
                        _window = Math.Max(2, _window / 2);
                    }
                    Pump();
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Pump()
    {
        while (_outbound.Count > 0 && _inflight.Count < _window && _established)
        {
            var payload = _outbound.Dequeue();
            Send(UtpType.Data, payload, advanceSeq: true);
        }
    }

    private void Deliver(byte[] payload)
    {
        if (payload.Length == 0)
            return;
        long end = _readable.Length;
        _readable.Position = end;
        _readable.Write(payload, 0, payload.Length);
    }

    private void DrainReorder()
    {
        while (_incoming.TryGetValue((ushort)(_ack + 1), out var payload))
        {
            _incoming.Remove((ushort)(_ack + 1));
            Deliver(payload);
            _ack = (ushort)(_ack + 1);
        }
    }

    private void AckUpTo(ushort ackNr)
    {
        var done = new List<ushort>();
        foreach (var seq in _inflight.Keys)
        {
            if (!SeqAfter(seq, ackNr))
                done.Add(seq);
        }
        foreach (var seq in done)
            _inflight.Remove(seq);
        if (done.Count > 0 && _window < 32)
            _window++;
    }

    private void Send(UtpType type, ReadOnlySpan<byte> payload, bool advanceSeq)
    {
        ushort seq = _seq;
        uint now = NowMicros();
        uint diff = now - _theirTimestamp;
        ushort connId = type == UtpType.Syn ? RecvId : SendId;
        byte[] packet = UtpPacket.Build(type, connId, now, diff, 256 * 1024, seq, _ack, payload);
        try { _udp.Send(packet, packet.Length, _remote); } catch { }
        if (advanceSeq && type != UtpType.State)
        {
            _inflight[seq] = (packet, Environment.TickCount64);
            _seq = (ushort)(_seq + 1);
        }
    }

    private void Fail(Exception ex)
    {
        _closed = true;
        _connected.TrySetException(ex);
        try { _cts.Cancel(); } catch { }
    }

    private void CompactReadable()
    {
        var rest = _readable.ToArray();
        int keep = rest.Length - _readableOffset;
        _readable.SetLength(0);
        _readable.Write(rest, _readableOffset, keep);
        _readableOffset = 0;
    }

    private static bool SeqAfter(ushort a, ushort b) => (short)(a - b) > 0;

    private static uint NowMicros() =>
        (uint)(Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
}

public readonly struct UtpPacket
{
    public UtpType Type { get; init; }
    public byte Version { get; init; }
    public ushort ConnectionId { get; init; }
    public uint Timestamp { get; init; }
    public ushort SeqNr { get; init; }
    public ushort AckNr { get; init; }
    public byte[] Payload { get; init; }

    public static UtpPacket Parse(byte[] packet)
    {
        int header = 20;
        byte ext = packet[1];
        int offset = 20;
        while (ext != 0 && offset + 2 <= packet.Length)
        {
            ext = packet[offset];
            int len = packet[offset + 1];
            offset += 2 + len;
            if (offset > packet.Length)
                break;
        }
        header = Math.Min(offset, packet.Length);
        var payload = new byte[packet.Length - header];
        if (payload.Length > 0)
            Buffer.BlockCopy(packet, header, payload, 0, payload.Length);

        return new UtpPacket
        {
            Type = (UtpType)(packet[0] >> 4),
            Version = (byte)(packet[0] & 0x0F),
            ConnectionId = (ushort)((packet[2] << 8) | packet[3]),
            Timestamp = (uint)((packet[4] << 24) | (packet[5] << 16) | (packet[6] << 8) | packet[7]),
            SeqNr = (ushort)((packet[16] << 8) | packet[17]),
            AckNr = (ushort)((packet[18] << 8) | packet[19]),
            Payload = payload
        };
    }

    public static byte[] Build(UtpType type, ushort connectionId, uint timestamp, uint timestampDiff, uint window, ushort seq, ushort ack, ReadOnlySpan<byte> payload)
    {
        var packet = new byte[20 + payload.Length];
        packet[0] = (byte)(((byte)type << 4) | 1);
        packet[2] = (byte)(connectionId >> 8);
        packet[3] = (byte)connectionId;
        WriteU32(packet, 4, timestamp);
        WriteU32(packet, 8, timestampDiff);
        WriteU32(packet, 12, window);
        packet[16] = (byte)(seq >> 8);
        packet[17] = (byte)seq;
        packet[18] = (byte)(ack >> 8);
        packet[19] = (byte)ack;
        payload.CopyTo(packet.AsSpan(20));
        return packet;
    }

    private static void WriteU32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }
}
