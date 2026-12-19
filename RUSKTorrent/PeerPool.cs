using System;
using System.Collections.Generic;
using System.Linq;

namespace RuSkraping.RUSKTorrent;

public enum PeerSource
{
    Tracker,
    Dht,
    Pex,
    Incoming
}

/// <summary>
/// Addresses this torrent has heard about, kept for the whole session.
/// Failed dials are retried on a growing delay. Peers that sent data are tried again sooner.
/// </summary>
public sealed class PeerPool
{
    private readonly object _lock = new();
    private readonly Dictionary<string, KnownPeer> _peers = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxPeers = 500;

    public int Count
    {
        get { lock (_lock) return _peers.Count; }
    }

    public void Add(IEnumerable<PeerInfo> peers, PeerSource source)
    {
        foreach (var peer in peers)
            Add(peer.IP, peer.Port, source);
    }

    public void Add(string ip, int port, PeerSource source)
    {
        if (string.IsNullOrWhiteSpace(ip) || port <= 0 || port > 65535)
            return;

        string key = Key(ip, port);
        lock (_lock)
        {
            if (_peers.TryGetValue(key, out var existing))
            {
                if (source == PeerSource.Incoming)
                    existing.Source = source;
                return;
            }

            _peers[key] = new KnownPeer
            {
                Ip = ip,
                Port = port,
                Source = source
            };

            if (_peers.Count > MaxPeers)
            {
                var worst = _peers.Values.OrderByDescending(p => p.Fruitless).ThenBy(p => p.LastDataTicks).First();
                _peers.Remove(Key(worst.Ip, worst.Port));
            }
        }
    }

    /// <summary>
    /// Marks the peer as being dialed. Returns false if it is already in use or still in backoff.
    /// </summary>
    public bool TryClaim(string ip, int port)
    {
        string key = Key(ip, port);
        lock (_lock)
        {
            if (!_peers.TryGetValue(key, out var peer))
            {
                peer = new KnownPeer { Ip = ip, Port = port, Source = PeerSource.Tracker };
                _peers[key] = peer;
            }

            if (peer.Connected || peer.Connecting)
                return false;
            if (!BackoffElapsed(peer))
                return false;

            peer.Connecting = true;
            peer.LastAttemptTicks = Environment.TickCount64;
            return true;
        }
    }

    public List<(string Ip, int Port)> ClaimReady(int max)
    {
        var chosen = new List<(string, int)>();
        long now = Environment.TickCount64;
        lock (_lock)
        {
            foreach (var peer in _peers.Values
                         .Where(p => !p.Connected && !p.Connecting && BackoffElapsed(p, now))
                         .OrderBy(p => p.Fruitless)
                         .ThenByDescending(p => p.LastDataTicks)
                         .Take(max))
            {
                peer.Connecting = true;
                peer.LastAttemptTicks = now;
                chosen.Add((peer.Ip, peer.Port));
            }
        }
        return chosen;
    }

    public void NoteConnected(string ip, int port)
    {
        lock (_lock)
        {
            if (!_peers.TryGetValue(Key(ip, port), out var peer))
                return;
            peer.Connecting = false;
            peer.Connected = true;
        }
    }

    public void NoteFailure(string ip, int port)
    {
        lock (_lock)
        {
            if (!_peers.TryGetValue(Key(ip, port), out var peer))
                return;
            peer.Connecting = false;
            peer.Connected = false;
            if (peer.Fruitless < 20)
                peer.Fruitless++;
        }
    }

    public void NoteDisconnected(string ip, int port, bool transferred)
    {
        lock (_lock)
        {
            if (!_peers.TryGetValue(Key(ip, port), out var peer))
                return;
            peer.Connecting = false;
            peer.Connected = false;
            if (transferred)
                peer.Fruitless = 0;
            else if (peer.Fruitless < 20)
                peer.Fruitless++;
        }
    }

    public void NoteData(string ip, int port)
    {
        lock (_lock)
        {
            if (!_peers.TryGetValue(Key(ip, port), out var peer))
                return;
            peer.LastDataTicks = Environment.TickCount64;
            peer.Fruitless = 0;
        }
    }

    public static string Key(string ip, int port) => $"{ip}:{port}";

    private static bool BackoffElapsed(KnownPeer peer, long now)
    {
        if (peer.LastAttemptTicks == 0)
            return true;
        long waitMs = BackoffMs(peer.Fruitless);
        return now - peer.LastAttemptTicks >= waitMs;
    }

    private static bool BackoffElapsed(KnownPeer peer) => BackoffElapsed(peer, Environment.TickCount64);

    /// <summary>Same shape as Transmission: a useless peer waits longer each time.</summary>
    private static long BackoffMs(int fruitless) => fruitless switch
    {
        0 => 0,
        1 => 10_000,
        2 => 120_000,
        3 => 900_000,
        4 => 1_800_000,
        5 => 3_600_000,
        _ => 7_200_000
    };

    private sealed class KnownPeer
    {
        public string Ip { get; set; } = string.Empty;
        public int Port { get; set; }
        public PeerSource Source { get; set; }
        public int Fruitless { get; set; }
        public long LastAttemptTicks { get; set; }
        public long LastDataTicks { get; set; }
        public bool Connecting { get; set; }
        public bool Connected { get; set; }
    }
}
