using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RuSkraping.RUSKTorrent;

/// <summary>
/// Mainline DHT (BEP 5) client. Finds peers for a public info-hash and can
/// announce our TCP listen port so other clients can connect back.
/// One socket is shared by every torrent. Private torrents must not use it.
/// </summary>
public sealed class DhtClient : IDisposable
{
    private const int QueryTimeoutMs = 2000;
    private const int MaxNodes = 512;
    private const int LookupTimeoutSeconds = 18;
    private const int MaxLookupQueries = 40;

    private static readonly (string Host, int Port)[] BootstrapHosts =
    {
        ("router.bittorrent.com", 6881),
        ("router.utorrent.com", 6881),
        ("dht.transmissionbt.com", 6881),
        ("dht.libtorrent.org", 25401),
        ("router.silotis.us", 6881),
        ("dht.aelitis.com", 6881)
    };

    private readonly ConcurrentDictionary<string, TaskCompletionSource<Dictionary<string, object?>?>> _pending = new();
    private readonly Dictionary<string, DhtNode> _nodes = new();
    private readonly object _nodesLock = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _bootstrapLock = new(1, 1);

    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private byte[] _nodeId = Array.Empty<byte>();
    private int _tid;
    private int _running;
    private long _lastBootstrapTicks;
    private List<IPEndPoint>? _seeds;

    public void Start()
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            return;

        try
        {
            StartCore();
        }
        catch
        {
            Interlocked.Exchange(ref _running, 0);
            try { _udp?.Dispose(); } catch { }
            _udp = null;
            throw;
        }
    }

    private void StartCore()
    {
        _nodeId = new byte[20];
        Random.Shared.NextBytes(_nodeId);
        _cts = new CancellationTokenSource();
        _udp = new UdpClient(0);
        try { _udp.Client.ReceiveBufferSize = 1024 * 1024; } catch { }
        // Windows reports ICMP "port unreachable" as a receive error and can
        // stall the socket. Ignore those so unanswered DHT nodes don't break the loop.
        try
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            _udp.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
        }
        catch { }

        var port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        ErrorLogger.LogMessage($"[DHT] Listening on UDP {port}", "INFO");

        _ = ReceiveLoopAsync(_cts.Token);
        _ = WarmupAsync(_cts.Token);
    }

    /// <summary>
    /// Iterative get_peers. <paramref name="onPeers"/> is called with each new
    /// batch as soon as a node returns some, so the download can start immediately.
    /// </summary>
    public async Task GetPeersAsync(byte[] infoHash, int announcePort, Action<List<PeerInfo>> onPeers, CancellationToken ct)
    {
        if (_running == 0 || infoHash.Length != 20)
            return;

        await _bootstrapLock.WaitAsync(ct);
        try
        {
            await BootstrapAsync(ct);
        }
        finally
        {
            _bootstrapLock.Release();
        }

        List<DhtNode> candidates;
        lock (_nodesLock)
        {
            candidates = _nodes.Values.ToList();
        }

        if (candidates.Count == 0)
        {
            ErrorLogger.LogMessage("[DHT] No nodes in the routing table", "WARN");
            return;
        }

        var queried = new HashSet<string>(StringComparer.Ordinal);
        var seenPeers = new HashSet<string>(StringComparer.Ordinal);
        var tokens = new List<(IPEndPoint EndPoint, byte[] Token)>();
        var deadline = DateTime.UtcNow.AddSeconds(LookupTimeoutSeconds);
        int queries = 0;

        while (queries < MaxLookupQueries && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var batch = candidates
                .Where(n => !queried.Contains(n.EndPoint.ToString()))
                .OrderBy(n => n, new XorComparer(infoHash))
                .Take(8)
                .ToList();

            if (batch.Count == 0)
                break;

            // Stop once the closest known nodes have all been asked.
            var closest = candidates.OrderBy(n => n, new XorComparer(infoHash)).Take(8).ToList();
            if (closest.Count > 0 && closest.All(n => queried.Contains(n.EndPoint.ToString())) && queries > 0)
                break;

            foreach (var node in batch)
                queried.Add(node.EndPoint.ToString());
            queries += batch.Count;

            var results = await Task.WhenAll(batch.Select(node =>
                QueryAsync(node.EndPoint, "get_peers", new Dictionary<string, object?>
                {
                    ["id"] = _nodeId,
                    ["info_hash"] = infoHash
                }, ct)));

            var found = new List<PeerInfo>();
            for (int i = 0; i < batch.Count; i++)
            {
                var response = results[i];
                if (response == null)
                    continue;

                if (response.TryGetValue("id", out var idObj) && idObj is byte[] id && id.Length == 20)
                    Remember(id, batch[i].EndPoint);

                if (response.TryGetValue("token", out var tokenObj) && tokenObj is byte[] token && token.Length > 0)
                    tokens.Add((batch[i].EndPoint, token));

                if (response.TryGetValue("values", out var valuesObj))
                    CollectPeers(valuesObj, found);

                if (response.TryGetValue("nodes", out var nodesObj) && nodesObj is byte[] compactNodes)
                {
                    foreach (var node in ParseNodes(compactNodes))
                    {
                        Remember(node.Id, node.EndPoint);
                        if (!queried.Contains(node.EndPoint.ToString()))
                            candidates.Add(node);
                    }
                }
            }

            var fresh = new List<PeerInfo>();
            foreach (var peer in found)
            {
                string key = $"{peer.IP}:{peer.Port}";
                if (seenPeers.Add(key))
                    fresh.Add(peer);
            }

            if (fresh.Count > 0)
            {
                ErrorLogger.LogMessage($"[DHT] get_peers returned {fresh.Count} new peers ({seenPeers.Count} total)", "INFO");
                try { onPeers(fresh); } catch { }
                if (seenPeers.Count >= 40)
                    break;
            }
        }

        if (announcePort > 0 && tokens.Count > 0 && !ct.IsCancellationRequested)
            _ = AnnounceOurselvesAsync(infoHash, announcePort, tokens, ct);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _running, 0) == 0 && _udp == null)
            return;

        try { _cts?.Cancel(); } catch { }
        try { _udp?.Dispose(); } catch { }
        _udp = null;

        foreach (var pending in _pending.Values)
            pending.TrySetResult(null);

        _pending.Clear();
        try { _cts?.Dispose(); } catch { }
        try { _sendLock.Dispose(); } catch { }
        try { _bootstrapLock.Dispose(); } catch { }
    }

    private async Task WarmupAsync(CancellationToken ct)
    {
        try
        {
            await _bootstrapLock.WaitAsync(ct);
            try
            {
                await BootstrapAsync(ct);
            }
            finally
            {
                _bootstrapLock.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ErrorLogger.LogMessage($"[DHT] Bootstrap failed: {ex.Message}", "WARN");
        }
    }

    private async Task BootstrapAsync(CancellationToken ct)
    {
        int count;
        lock (_nodesLock) count = _nodes.Count;
        if (count >= 32 && Environment.TickCount64 - _lastBootstrapTicks < TimeSpan.FromMinutes(5).TotalMilliseconds)
            return;

        var seeds = await ResolveSeedsAsync(ct);
        if (seeds.Count > 0)
            await QueryFindNodeAsync(seeds, _nodeId, ct);

        for (int round = 0; round < 2 && !ct.IsCancellationRequested; round++)
        {
            List<IPEndPoint> next;
            lock (_nodesLock)
            {
                next = _nodes.Values
                    .OrderBy(n => n, new XorComparer(_nodeId))
                    .Take(8)
                    .Select(n => n.EndPoint)
                    .ToList();
            }

            if (next.Count == 0)
                break;

            await QueryFindNodeAsync(next, _nodeId, ct);
        }

        _lastBootstrapTicks = Environment.TickCount64;
        lock (_nodesLock) count = _nodes.Count;
        ErrorLogger.LogMessage($"[DHT] Routing table has {count} nodes", "INFO");
    }

    private async Task QueryFindNodeAsync(List<IPEndPoint> endpoints, byte[] target, CancellationToken ct)
    {
        var tasks = endpoints.Select(async ep =>
        {
            var response = await QueryAsync(ep, "find_node", new Dictionary<string, object?>
            {
                ["id"] = _nodeId,
                ["target"] = target
            }, ct);

            if (response == null)
                return;

            if (response.TryGetValue("id", out var idObj) && idObj is byte[] id && id.Length == 20)
                Remember(id, ep);

            if (response.TryGetValue("nodes", out var nodesObj) && nodesObj is byte[] compact)
            {
                foreach (var node in ParseNodes(compact))
                    Remember(node.Id, node.EndPoint);
            }
        });

        await Task.WhenAll(tasks);
    }

    private async Task AnnounceOurselvesAsync(byte[] infoHash, int announcePort, List<(IPEndPoint EndPoint, byte[] Token)> tokens, CancellationToken ct)
    {
        try
        {
            foreach (var (endpoint, token) in tokens.Take(8))
            {
                if (ct.IsCancellationRequested)
                    return;

                await QueryAsync(endpoint, "announce_peer", new Dictionary<string, object?>
                {
                    ["id"] = _nodeId,
                    ["implied_port"] = 0,
                    ["info_hash"] = infoHash,
                    ["port"] = announcePort,
                    ["token"] = token
                }, ct);
            }

            ErrorLogger.LogMessage($"[DHT] Announced port {announcePort} to {Math.Min(8, tokens.Count)} nodes", "INFO");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ErrorLogger.LogMessage($"[DHT] Announce failed: {ex.Message}", "WARN");
        }
    }

    private async Task<Dictionary<string, object?>?> QueryAsync(
        IPEndPoint endpoint, string method, Dictionary<string, object?> args, CancellationToken ct)
    {
        var udp = _udp;
        if (udp == null || _running == 0)
            return null;

        int id = Interlocked.Increment(ref _tid);
        byte[] transaction = { (byte)(id >> 8), (byte)id };
        string key = Convert.ToHexString(transaction);

        var message = new Dictionary<string, object?>
        {
            ["a"] = args,
            ["q"] = method,
            ["t"] = transaction,
            ["y"] = "q"
        };

        var tcs = new TaskCompletionSource<Dictionary<string, object?>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[key] = tcs;

        try
        {
            byte[] payload = Encode(message);
            await _sendLock.WaitAsync(ct);
            try
            {
                await udp.SendAsync(payload, endpoint, ct);
            }
            finally
            {
                try { _sendLock.Release(); } catch { }
            }

            try
            {
                return await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(QueryTimeoutMs), ct);
            }
            catch (TimeoutException)
            {
                return null;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            _pending.TryRemove(key, out _);
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var udp = _udp;
        if (udp == null)
            return;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct);
                HandleDatagram(result.Buffer);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                // Windows surfaces ICMP "port unreachable" as a receive error. Keep listening.
            }
            catch (Exception ex)
            {
                ErrorLogger.LogMessage($"[DHT] Receive error: {ex.Message}", "WARN");
            }
        }
    }

    private void HandleDatagram(byte[] buffer)
    {
        try
        {
            if (BencodeParser.Parse(buffer) is not Dictionary<string, object?> message)
                return;
            if (!message.TryGetValue("t", out var tObj) || tObj is not byte[] transaction)
                return;

            string key = Convert.ToHexString(transaction);
            if (!_pending.TryGetValue(key, out var waiter))
                return;

            if (message.TryGetValue("y", out var yObj) && yObj is byte[] y && y.Length == 1 && y[0] == (byte)'r'
                && message.TryGetValue("r", out var rObj) && rObj is Dictionary<string, object?> response)
            {
                waiter.TrySetResult(response);
            }
            else
            {
                waiter.TrySetResult(null);
            }
        }
        catch
        {
            // Not a DHT packet.
        }
    }

    private async Task<List<IPEndPoint>> ResolveSeedsAsync(CancellationToken ct)
    {
        if (_seeds is { Count: > 0 })
            return _seeds;

        var seeds = new List<IPEndPoint>();
        foreach (var (host, port) in BootstrapHosts)
        {
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(host, ct);
                foreach (var address in addresses)
                {
                    if (address.AddressFamily == AddressFamily.InterNetwork)
                        seeds.Add(new IPEndPoint(address, port));
                }
            }
            catch (Exception ex)
            {
                ErrorLogger.LogMessage($"[DHT] Bootstrap {host} failed: {ex.Message}", "WARN");
            }
        }

        _seeds = seeds;
        ErrorLogger.LogMessage($"[DHT] Resolved {seeds.Count} bootstrap addresses", "INFO");
        return seeds;
    }

    private void Remember(byte[] id, IPEndPoint endpoint)
    {
        if (id.Length != 20 || endpoint.Port <= 0 || !IsRoutable(endpoint.Address))
            return;
        if (IdsEqual(id, _nodeId))
            return;

        lock (_nodesLock)
        {
            string key = endpoint.ToString();
            if (_nodes.TryGetValue(key, out var existing))
            {
                existing.Id = id;
                existing.LastSeen = Environment.TickCount64;
                return;
            }

            _nodes[key] = new DhtNode
            {
                Id = id,
                EndPoint = endpoint,
                LastSeen = Environment.TickCount64
            };

            if (_nodes.Count > MaxNodes)
            {
                var oldest = _nodes.Values.OrderBy(n => n.LastSeen).First();
                _nodes.Remove(oldest.EndPoint.ToString());
            }
        }
    }

    private static List<DhtNode> ParseNodes(byte[] compact)
    {
        var nodes = new List<DhtNode>();
        for (int i = 0; i + 26 <= compact.Length; i += 26)
        {
            var id = new byte[20];
            Buffer.BlockCopy(compact, i, id, 0, 20);
            var ipBytes = new byte[4];
            Buffer.BlockCopy(compact, i + 20, ipBytes, 0, 4);
            int port = (compact[i + 24] << 8) | compact[i + 25];
            var address = new IPAddress(ipBytes);
            if (port <= 0 || !IsRoutable(address))
                continue;

            nodes.Add(new DhtNode
            {
                Id = id,
                EndPoint = new IPEndPoint(address, port),
                LastSeen = Environment.TickCount64
            });
        }
        return nodes;
    }

    private static void CollectPeers(object? valuesObj, List<PeerInfo> into)
    {
        if (valuesObj is List<object?> list)
        {
            foreach (var item in list)
            {
                if (item is byte[] compact)
                    AddCompactPeers(compact, into);
            }
        }
        else if (valuesObj is byte[] single)
        {
            AddCompactPeers(single, into);
        }
    }

    private static void AddCompactPeers(byte[] compact, List<PeerInfo> into)
    {
        if (compact.Length < 6 || compact.Length % 6 != 0)
            return;

        for (int i = 0; i + 6 <= compact.Length; i += 6)
        {
            var ipBytes = new byte[4];
            Buffer.BlockCopy(compact, i, ipBytes, 0, 4);
            int port = (compact[i + 4] << 8) | compact[i + 5];
            var address = new IPAddress(ipBytes);
            if (port <= 0 || !IsRoutable(address))
                continue;

            into.Add(new PeerInfo { IP = address.ToString(), Port = port });
        }
    }

    private static bool IsRoutable(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork)
            return false;

        var b = ip.GetAddressBytes();
        if (b[0] == 0 || b[0] == 10 || b[0] == 127)
            return false;
        if (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
            return false;
        if (b[0] == 169 && b[1] == 254)
            return false;
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            return false;
        if (b[0] == 192 && b[1] == 168)
            return false;
        if (b[0] >= 224)
            return false;
        return true;
    }

    private static bool IdsEqual(byte[] a, byte[] b)
    {
        if (a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
                return false;
        }
        return true;
    }

    private static byte[] Encode(object? obj)
    {
        var result = new List<byte>(128);
        EncodeValue(obj, result);
        return result.ToArray();
    }

    private static void EncodeValue(object? obj, List<byte> result)
    {
        switch (obj)
        {
            case int or long:
                result.Add((byte)'i');
                result.AddRange(Encoding.ASCII.GetBytes(obj.ToString()!));
                result.Add((byte)'e');
                break;

            case string text:
                WriteBytes(Encoding.UTF8.GetBytes(text), result);
                break;

            case byte[] bytes:
                WriteBytes(bytes, result);
                break;

            case List<object?> list:
                result.Add((byte)'l');
                foreach (var item in list)
                    EncodeValue(item, result);
                result.Add((byte)'e');
                break;

            case Dictionary<string, object?> dict:
                result.Add((byte)'d');
                foreach (var key in dict.Keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    WriteBytes(Encoding.UTF8.GetBytes(key), result);
                    EncodeValue(dict[key], result);
                }
                result.Add((byte)'e');
                break;

            default:
                throw new ArgumentException($"Cannot bencode {obj?.GetType().Name ?? "null"}");
        }
    }

    private static void WriteBytes(byte[] bytes, List<byte> result)
    {
        result.AddRange(Encoding.ASCII.GetBytes(bytes.Length.ToString()));
        result.Add((byte)':');
        result.AddRange(bytes);
    }

    private sealed class DhtNode
    {
        public byte[] Id { get; set; } = Array.Empty<byte>();
        public IPEndPoint EndPoint { get; set; } = new(IPAddress.None, 0);
        public long LastSeen { get; set; }
    }

    /// <summary>Orders nodes by XOR distance to a target id. Closer nodes come first.</summary>
    private sealed class XorComparer : IComparer<DhtNode>
    {
        private readonly byte[] _target;
        public XorComparer(byte[] target) => _target = target;

        public int Compare(DhtNode? x, DhtNode? y)
        {
            if (x == null || y == null)
                return 0;

            var a = x.Id;
            var b = y.Id;
            int len = Math.Min(Math.Min(a.Length, b.Length), _target.Length);
            for (int i = 0; i < len; i++)
            {
                int da = a[i] ^ _target[i];
                int db = b[i] ^ _target[i];
                if (da != db)
                    return da.CompareTo(db);
            }
            return 0;
        }
    }
}
