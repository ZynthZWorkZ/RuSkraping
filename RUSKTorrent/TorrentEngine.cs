using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using RuSkraping.Models;
using RuSkraping.RUSKTorrent.Messages;

namespace RuSkraping.RUSKTorrent;

/// <summary>
/// Main RUSKTorrent engine - coordinates all torrent operations.
/// Includes TCP listener for incoming peers, periodic re-announce, and full download capability.
/// </summary>
public class TorrentEngine : IDisposable
{
    private readonly List<TorrentDownload> _activeTorrents;
    private readonly Dictionary<string, TorrentContext> _torrentContexts;
    private readonly string _downloadDirectory;
    private readonly string _peerId;
    private PeerListener? _peerListener;
    private readonly DhtClient _dht = new();
    private readonly UtpService _utp = new();
    private int _listenPort = 6881;
    private bool _disposed;

    // ═══ Queue system ═══════════════════════════════════════
    private readonly List<TorrentDownload> _downloadQueue = new();
    private readonly object _queueLock = new();
    private int _maxConcurrentDownloads = 2;

    /// <summary>
    /// Maximum number of torrents downloading at the same time.
    /// When a download finishes/stops, the next queued torrent starts automatically.
    /// </summary>
    public int MaxConcurrentDownloads
    {
        get => _maxConcurrentDownloads;
        set => _maxConcurrentDownloads = Math.Max(1, value);
    }

    public event EventHandler<TorrentDownload>? TorrentAdded;
    public event EventHandler<TorrentDownload>? TorrentRemoved;
    public event EventHandler<TorrentDownload>? TorrentUpdated;

    public TorrentEngine(string downloadDirectory = "Downloads")
    {
        _activeTorrents = new List<TorrentDownload>();
        _torrentContexts = new Dictionary<string, TorrentContext>();
        _downloadDirectory = downloadDirectory;
        _peerId = GeneratePeerId();

        // Ensure download directory exists
        if (!Directory.Exists(_downloadDirectory))
        {
            Directory.CreateDirectory(_downloadDirectory);
        }

        // Start the TCP listener for incoming peer connections — fully observed
        _ = StartListenerSafeAsync();

        try
        {
            _dht.Start();
        }
        catch (Exception ex)
        {
            ErrorLogger.LogMessage($"[DHT] Could not start: {ex.Message}", "WARN");
        }
    }

    /// <summary>
    /// Safe wrapper — catches everything so the task never faults unobserved.
    /// </summary>
    private async Task StartListenerSafeAsync()
    {
        try
        {
            _peerListener = new PeerListener();
            _peerListener.IncomingPeerHandshaked += OnIncomingPeerHandshaked;
            _peerListener.IncomingEncryptedPeer += OnIncomingEncrypted;
            _peerListener.GetInfoHashes = SnapshotInfoHashes;
            _listenPort = await _peerListener.StartAsync(6881);
            try
            {
                _utp.Start(_listenPort > 0 ? _listenPort : 6881);
                PeerConnection.Transports = _utp;
                _utp.Incoming += OnIncomingUtp;
            }
            catch (Exception ex)
            {
                ErrorLogger.LogMessage($"[uTP] Could not start: {ex.Message}", "WARN");
            }
            if (_listenPort > 0)
            {
                ErrorLogger.LogMessage($"[TorrentEngine] Peer listener started on port {_listenPort}", "INFO");
            }
        }
        catch (Exception ex)
        {
            ErrorLogger.LogMessage($"[TorrentEngine] Could not start peer listener: {ex.Message}", "WARN");
            _listenPort = 6881; // Use default port for announce even if listener failed
        }
    }

    /// <summary>
    /// Handle incoming peer connections from the listener.
    /// Uses async void because it's an event handler, but wraps everything in try-catch
    /// to prevent any unhandled exception from crashing the app.
    /// </summary>
    private async void OnIncomingPeerHandshaked(TcpClient client, byte[] infoHash, string remotePeerId)
    {
        try
        {
            string infoHashStr = BitConverter.ToString(infoHash).Replace("-", "").ToUpperInvariant();

            // Find the matching torrent context
            TorrentContext? context = null;
            lock (_torrentContexts)
            {
                _torrentContexts.TryGetValue(infoHashStr, out context);
            }

            if (context == null)
            {
                ErrorLogger.LogMessage($"[TorrentEngine] Incoming peer for unknown torrent {infoHashStr.Substring(0, 8)}..., closing", "WARN");
                try { client.Close(); } catch { }
                return;
            }

            // Create a PeerConnection from the incoming TcpClient
            var peer = await PeerConnection.CreateFromIncomingAsync(client, infoHash, _peerId);
            if (peer != null)
            {
                ErrorLogger.LogMessage($"[TorrentEngine] ✓ Incoming peer accepted for {context.Torrent.Name}: {peer.PeerIp}:{peer.PeerPort}", "INFO");
                AttachPeer(context, peer);
            }
        }
        catch (Exception ex)
        {
            ErrorLogger.LogMessage($"[TorrentEngine] Failed to accept incoming peer: {ex.Message}", "WARN");
            try { client.Close(); } catch { }
        }
    }

    private string GeneratePeerId()
    {
        // Generate peer ID: "-RK0001-" + 12 random chars
        const string prefix = "-RK0001-";
        string random = Guid.NewGuid().ToString("N").Substring(0, 12);
        return prefix + random;
    }

    /// <summary>
    /// Parse a .torrent file and return the metadata without adding the torrent.
    /// Used by the preview window to display details before the user confirms.
    /// </summary>
    public async Task<TorrentMetadata> ParseTorrentFileAsync(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Torrent file not found", filePath);

        byte[] torrentData = await File.ReadAllBytesAsync(filePath);
        var metadata = TorrentMetadata.Parse(torrentData);

        // Enrich with public trackers if needed
        if (metadata.Trackers.Count < 5)
        {
            ErrorLogger.LogMessage($"[TorrentEngine] Torrent has only {metadata.Trackers.Count} trackers, adding public tracker fallbacks", "INFO");
            var publicTrackers = PublicTrackers.GetPublicTrackers();
            foreach (var tracker in publicTrackers)
            {
                if (!metadata.Trackers.Contains(tracker))
                    metadata.Trackers.Add(tracker);
            }
            ErrorLogger.LogMessage($"[TorrentEngine] Total trackers after adding fallbacks: {metadata.Trackers.Count}", "INFO");
        }

        return metadata;
    }

    /// <summary>
    /// Add a torrent from already-parsed metadata with a user-chosen save path.
    /// Called after the user confirms the preview dialog.
    /// </summary>
    public Task<TorrentDownload> AddTorrentFromMetadataAsync(TorrentMetadata metadata, string savePath)
    {
        var torrent = CreateTorrentFromMetadata(metadata, "preview");
        torrent.SavePath = savePath;

        _activeTorrents.Add(torrent);
        TorrentAdded?.Invoke(this, torrent);

        return Task.FromResult(torrent);
    }

    /// <summary>
    /// Add a torrent from a .torrent file (legacy — adds immediately without preview).
    /// </summary>
    public async Task<TorrentDownload> AddTorrentFromFileAsync(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Torrent file not found", filePath);

        // Read torrent file
        byte[] torrentData = await File.ReadAllBytesAsync(filePath);

        // Parse metadata
        var metadata = TorrentMetadata.Parse(torrentData);

        // Create TorrentDownload model
        var torrent = CreateTorrentFromMetadata(metadata, filePath);

        // Add to active torrents
        _activeTorrents.Add(torrent);

        // Raise event
        TorrentAdded?.Invoke(this, torrent);

        return torrent;
    }

    /// <summary>
    /// Add a torrent from magnet link
    /// </summary>
    public async Task<TorrentDownload> AddTorrentFromMagnetAsync(string magnetUri)
    {
        // Parse magnet link
        var magnet = MagnetLink.Parse(magnetUri);

        // Create TorrentDownload model from magnet
        var torrent = CreateTorrentFromMagnet(magnet);

        // Add to active torrents
        _activeTorrents.Add(torrent);

        // Raise event
        TorrentAdded?.Invoke(this, torrent);

        await Task.CompletedTask;
        return torrent;
    }

    /// <summary>
    /// Add a torrent from raw .torrent data
    /// </summary>
    public async Task<TorrentDownload> AddTorrentFromBytesAsync(byte[] torrentData, string sourceName = "Unknown")
    {
        // Parse metadata
        var metadata = TorrentMetadata.Parse(torrentData);

        // Create TorrentDownload model
        var torrent = CreateTorrentFromMetadata(metadata, sourceName);

        // Add to active torrents
        _activeTorrents.Add(torrent);

        // Raise event
        TorrentAdded?.Invoke(this, torrent);

        await Task.CompletedTask;
        return torrent;
    }

    /// <summary>
    /// Remove a torrent
    /// </summary>
    public async Task RemoveTorrentAsync(TorrentDownload torrent, bool deleteData = false)
    {
        if (!_activeTorrents.Contains(torrent))
            return;

        // Stop torrent if running
        await StopTorrentAsync(torrent);

        // Remove from list
        _activeTorrents.Remove(torrent);

        // Delete data if requested
        if (deleteData && !string.IsNullOrEmpty(torrent.SavePath))
        {
            try
            {
                if (Directory.Exists(torrent.SavePath))
                    Directory.Delete(torrent.SavePath, true);
                else if (File.Exists(torrent.SavePath))
                    File.Delete(torrent.SavePath);
            }
            catch (Exception ex)
            {
                ErrorLogger.LogMessage($"[TorrentEngine] Failed to delete data: {ex.Message}", "WARN");
            }
        }

        // Raise event
        TorrentRemoved?.Invoke(this, torrent);
    }

    /// <summary>
    /// Start or enqueue a torrent for downloading.
    /// If there's room in the concurrent download slots, starts immediately.
    /// Otherwise, the torrent is queued and will start automatically when a slot opens.
    /// </summary>
    public async Task StartTorrentAsync(TorrentDownload torrent)
    {
        if (!_activeTorrents.Contains(torrent))
            throw new InvalidOperationException("Torrent not found in engine");

        if (_torrentContexts.ContainsKey(torrent.InfoHash))
            return; // Already downloading

        // Check if we can start immediately or need to queue
        lock (_queueLock)
        {
            // Remove from queue if already in it (re-start scenario)
            _downloadQueue.Remove(torrent);

            int activeDownloads = _torrentContexts.Count;
            if (activeDownloads >= _maxConcurrentDownloads)
            {
                // Queue it
                _downloadQueue.Add(torrent);
                torrent.State = TorrentState.QueuedForDownload;
                torrent.QueuePosition = _downloadQueue.IndexOf(torrent) + 1;
                ErrorLogger.LogMessage($"[TorrentEngine] Queued: {torrent.Name} (position #{torrent.QueuePosition}, {activeDownloads} active)", "INFO");
                TorrentUpdated?.Invoke(this, torrent);
                UpdateQueuePositions();
                return;
            }
        }

        // Start immediately
        await StartTorrentInternalAsync(torrent);
    }

    /// <summary>
    /// Start all stopped / queued torrents. They'll be queued and processed in order.
    /// </summary>
    public async Task StartAllTorrentsAsync()
    {
        var toStart = _activeTorrents
            .Where(t => t.State == TorrentState.Stopped || t.State == TorrentState.Paused || t.State == TorrentState.Error)
            .ToList();

        foreach (var torrent in toStart)
        {
            await StartTorrentAsync(torrent);
        }
    }

    /// <summary>
    /// Internal: actually begin downloading a torrent (no queue check).
    /// </summary>
    private async Task StartTorrentInternalAsync(TorrentDownload torrent)
    {
        torrent.State = TorrentState.Checking;
        torrent.ActivityText = "Checking existing files…";
        torrent.QueuePosition = 0;
        TorrentUpdated?.Invoke(this, torrent);

        var metadata = torrent.Metadata;
        if (metadata == null)
        {
            torrent.State = TorrentState.Error;
            TorrentUpdated?.Invoke(this, torrent);
            ProcessQueue(); // Slot freed — process queue
            return;
        }

        var context = new TorrentContext
        {
            Torrent = torrent,
            Metadata = metadata,
            PieceManager = new PieceManager(metadata),
            DiskManager = new DiskManager(torrent.SavePath, metadata),
            TrackerClient = new TrackerClient(metadata, _peerId, _listenPort),
            CancellationTokenSource = new CancellationTokenSource(),
            AllowPex = !metadata.IsPrivate
        };

        lock (_torrentContexts)
        {
            _torrentContexts[torrent.InfoHash] = context;
        }

        ErrorLogger.LogMessage($"[TorrentEngine] Starting download: {torrent.Name} (slot {_torrentContexts.Count}/{_maxConcurrentDownloads})", "INFO");

        // Start download in background — fully observed
        _ = DownloadTorrentSafeAsync(context);

        await Task.CompletedTask;
    }

    /// <summary>
    /// Safe wrapper — catches everything so the task never faults unobserved.
    /// On completion (success, error, cancel), processes the queue to start the next torrent.
    /// </summary>
    private async Task DownloadTorrentSafeAsync(TorrentContext context)
    {
        try
        {
            await Task.Run(() => DownloadTorrentAsync(context));
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
                ErrorLogger.LogMessage($"[TorrentEngine] Unhandled download error for {context.Torrent.Name}: {ex.Message}", "ERROR");
        }
        finally
        {
            // Download finished (success/error/cancel) — process queue
            ProcessQueue();
        }
    }

    /// <summary>
    /// Processes the download queue: starts the next queued torrent if a slot is free.
    /// </summary>
    private void ProcessQueue()
    {
        TorrentDownload? nextTorrent = null;
        lock (_queueLock)
        {
            int activeDownloads = _torrentContexts.Count(kv =>
            {
                // Only count contexts that are still actively downloading
                var t = kv.Value.Torrent;
                return t.State == TorrentState.Downloading;
            });

            if (activeDownloads < _maxConcurrentDownloads && _downloadQueue.Count > 0)
            {
                nextTorrent = _downloadQueue[0];
                _downloadQueue.RemoveAt(0);
                UpdateQueuePositions();
            }
        }

        if (nextTorrent != null)
        {
            ErrorLogger.LogMessage($"[TorrentEngine] Queue: starting next torrent: {nextTorrent.Name}", "INFO");
            _ = StartTorrentInternalAsync(nextTorrent);
        }
    }

    /// <summary>
    /// Updates the QueuePosition property on all queued torrents.
    /// Must be called inside _queueLock.
    /// </summary>
    private void UpdateQueuePositions()
    {
        for (int i = 0; i < _downloadQueue.Count; i++)
        {
            _downloadQueue[i].QueuePosition = i + 1;
        }
    }

    /// <summary>
    /// Pause a torrent
    /// </summary>
    public Task PauseTorrentAsync(TorrentDownload torrent)
    {
        if (!_activeTorrents.Contains(torrent))
            throw new InvalidOperationException("Torrent not found in engine");

        // Remove from queue if queued
        lock (_queueLock)
        {
            _downloadQueue.Remove(torrent);
            UpdateQueuePositions();
        }

        if (_torrentContexts.TryGetValue(torrent.InfoHash, out var context))
        {
            context.CancellationTokenSource?.Cancel();
            lock (_torrentContexts)
            {
                _torrentContexts.Remove(torrent.InfoHash);
            }
        }

        torrent.DownloadSpeed = 0;
        torrent.ETA = TimeSpan.Zero;
        torrent.State = TorrentState.Paused;
        torrent.QueuePosition = 0;
        TorrentUpdated?.Invoke(this, torrent);
        ProcessQueue(); // Slot freed — process queue
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stop a torrent
    /// </summary>
    public Task StopTorrentAsync(TorrentDownload torrent)
    {
        if (!_activeTorrents.Contains(torrent))
            throw new InvalidOperationException("Torrent not found in engine");

        // Remove from queue if queued
        lock (_queueLock)
        {
            _downloadQueue.Remove(torrent);
            UpdateQueuePositions();
        }

        if (_torrentContexts.TryGetValue(torrent.InfoHash, out var context))
        {
            try { context.CancellationTokenSource?.Cancel(); } catch { }
            try { context.DiskManager?.Dispose(); } catch { }
            
            lock (context.PeerLock)
            {
                foreach (var peer in context.Peers)
                {
                    try { peer.Dispose(); } catch { }
                }
                context.Peers.Clear();
            }
            
            lock (_torrentContexts)
            {
                _torrentContexts.Remove(torrent.InfoHash);
            }
        }

        torrent.DownloadSpeed = 0;
        torrent.ETA = TimeSpan.Zero;
        torrent.State = TorrentState.Stopped;
        torrent.QueuePosition = 0;
        TorrentUpdated?.Invoke(this, torrent);
        ProcessQueue(); // Slot freed — process queue
        return Task.CompletedTask;
    }

    /// <summary>
    /// Get all active torrents
    /// </summary>
    public IReadOnlyList<TorrentDownload> GetAllTorrents()
    {
        return _activeTorrents.AsReadOnly();
    }

    /// <summary>
    /// Get detailed information about a torrent's metadata
    /// </summary>
    public TorrentInfo? GetTorrentInfo(TorrentDownload torrent)
    {
        return null; // Phase 0: Metadata display in UI
    }

    private TorrentDownload CreateTorrentFromMetadata(TorrentMetadata metadata, string source)
    {
        // Enrich with public trackers if not already done
        if (metadata.Trackers.Count < 5)
        {
            var publicTrackers = PublicTrackers.GetPublicTrackers();
            foreach (var tracker in publicTrackers)
            {
                if (!metadata.Trackers.Contains(tracker))
                    metadata.Trackers.Add(tracker);
            }
        }
        
        var torrent = new TorrentDownload
        {
            Name = metadata.Name,
            InfoHash = metadata.GetInfoHashString(),
            TotalSize = metadata.TotalSize,
            Downloaded = 0,
            Uploaded = 0,
            State = TorrentState.Stopped,
            SavePath = Path.Combine(_downloadDirectory, SanitizePath(metadata.Name)),
            AddedDate = DateTime.Now,
            Metadata = metadata
        };

        foreach (var file in metadata.Files)
        {
            torrent.Files.Add(new TorrentFile
            {
                Path = file.Path,
                Size = file.Length,
                Downloaded = 0,
                Priority = FilePriority.Normal
            });
        }

        return torrent;
    }

    private TorrentDownload CreateTorrentFromMagnet(MagnetLink magnet)
    {
        return new TorrentDownload
        {
            Name = magnet.DisplayName ?? $"Magnet_{magnet.InfoHash.Substring(0, 8)}",
            InfoHash = magnet.InfoHash,
            TotalSize = magnet.ExactLength ?? 0,
            Downloaded = 0,
            Uploaded = 0,
            State = TorrentState.Stopped,
            SavePath = Path.Combine(_downloadDirectory, SanitizePath(magnet.DisplayName ?? "Unknown")),
            AddedDate = DateTime.Now
        };
    }

    private string SanitizePath(string path)
    {
        var invalid = Path.GetInvalidFileNameChars();
        foreach (char c in invalid)
            path = path.Replace(c, '_');
        return path;
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  MAIN DOWNLOAD LOOP — Aggressive pipelining + multi-peer parallel
    // ═══════════════════════════════════════════════════════════════════════

    // Tuning constants
    private const int PIPELINE_DEPTH      = 16;   // Block requests in-flight per peer
    private const int BLOCK_TIMEOUT_SEC   = 15;   // Re-request a block after this
    private const int PIECE_TIMEOUT_SEC   = 60;   // Abandon a piece after this
    private const int PROGRESS_INTERVAL_MS = 3000; // Log progress every N ms
    private const int ENDGAME_PIPELINE    = 5;     // Smaller pipeline in endgame (less spam)

    /// <summary>
    /// Hashes files already in the save folder and marks matching pieces done.
    /// Missing or different bytes are left for the download.
    /// </summary>
    private void CheckExistingData(TorrentContext context, CancellationToken ct)
    {
        var pieceManager = context.PieceManager!;
        var disk = context.DiskManager!;
        var torrent = context.Torrent;
        var metadata = context.Metadata;
        if (metadata == null || pieceManager.Pieces.Count == 0)
            return;

        if (string.IsNullOrEmpty(torrent.SavePath) || !Directory.Exists(torrent.SavePath))
            return;

        bool anyFile = false;
        foreach (var file in metadata.Files)
        {
            if (File.Exists(Path.Combine(torrent.SavePath, file.Path)))
            {
                anyFile = true;
                break;
            }
        }
        if (!anyFile)
        {
            ErrorLogger.LogMessage($"[TorrentEngine] No existing files in {torrent.SavePath}", "INFO");
            return;
        }

        ErrorLogger.LogMessage($"[TorrentEngine] Checking existing files for {torrent.Name}", "INFO");
        int total = pieceManager.Pieces.Count;
        int matched = 0;
        var lastUi = DateTime.UtcNow;

        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();

            byte[]? data = null;
            try
            {
                data = disk.TryReadCompletePiece(i);
            }
            catch (Exception ex)
            {
                ErrorLogger.LogMessage($"[TorrentEngine] Could not read piece {i}: {ex.Message}", "WARN");
            }

            if (data != null && pieceManager.Pieces[i].AcceptIfHashMatches(data))
            {
                pieceManager.MarkPieceComplete(i);
                matched++;
            }

            bool last = i == total - 1;
            if (last || i % 32 == 0 || (DateTime.UtcNow - lastUi).TotalMilliseconds >= 200)
            {
                torrent.State = TorrentState.Checking;
                torrent.Downloaded = pieceManager.GetDownloadedBytes();
                torrent.Progress = pieceManager.GetProgress();
                torrent.ActivityText = $"Checking existing files · {i + 1} / {total} pieces · {matched} found";
                TorrentUpdated?.Invoke(this, torrent);
                lastUi = DateTime.UtcNow;
            }
        }

        torrent.Downloaded = pieceManager.GetDownloadedBytes();
        torrent.Progress = pieceManager.GetProgress();

        ErrorLogger.LogMessage($"[TorrentEngine] Existing data: {matched}/{total} pieces match for {torrent.Name}", "INFO");
    }

    private async Task DownloadTorrentAsync(TorrentContext context)
    {
        var ct = context.CancellationTokenSource!.Token;
        var torrent = context.Torrent;

        try
        {
            ErrorLogger.LogMessage($"[TorrentEngine] Starting download for: {torrent.Name}", "INFO");
            ErrorLogger.LogMessage($"[TorrentEngine] Save path: {torrent.SavePath}", "INFO");
            ErrorLogger.LogMessage($"[TorrentEngine] Total size: {FormatBytes(torrent.TotalSize)}", "INFO");
            ErrorLogger.LogMessage($"[TorrentEngine] Listening on port: {_listenPort}", "INFO");
            ErrorLogger.LogMessage($"[TorrentEngine] Info hash: {torrent.InfoHash}", "INFO");
            ErrorLogger.LogMessage($"[TorrentEngine] Piece map built: {context.PieceManager!.Pieces.Count} pieces, pipeline depth: {PIPELINE_DEPTH}", "INFO");

            torrent.State = TorrentState.Checking;
            torrent.ActivityText = "Checking existing files…";
            TorrentUpdated?.Invoke(this, torrent);

            try
            {
                CheckExistingData(context, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                ErrorLogger.LogMessage($"[TorrentEngine] Existing-file check failed, downloading anyway: {ex.Message}", "WARN");
            }
            if (ct.IsCancellationRequested)
                return;

            if (context.PieceManager.IsComplete)
            {
                torrent.Downloaded = torrent.TotalSize;
                torrent.Progress = 100;
                torrent.DownloadSpeed = 0;
                torrent.ETA = TimeSpan.Zero;
                torrent.ActivityText = string.Empty;
                torrent.State = TorrentState.Seeding;
                TorrentUpdated?.Invoke(this, torrent);
                ErrorLogger.LogMessage($"[TorrentEngine] All pieces already on disk, seeding: {torrent.Name}", "INFO");
                EnsureSessionLoops(context, ct);
                try
                {
                    await context.TrackerClient!.AnnounceAsync(torrent.Uploaded, torrent.Downloaded, 0, TrackerEvent.Completed);
                }
                catch { /* Non-fatal */ }
                await Task.Delay(Timeout.Infinite, ct);
                return;
            }

            torrent.Downloaded = context.PieceManager.GetDownloadedBytes();
            torrent.Progress = context.PieceManager.GetProgress();
            torrent.DownloadSpeed = 0;
            torrent.State = TorrentState.Downloading;
            torrent.ActivityText = "Finding peers…";
            TorrentUpdated?.Invoke(this, torrent);

            // Connect as soon as any tracker answers. Waiting for all of them
            // left the row sitting still for half a minute after the check.
            var peerQueue = new ConcurrentQueue<List<PeerInfo>>();
            using var peerPulse = new SemaphoreSlim(0);
            int announceFinished = 0;
            int dhtFinished = 0;
            int downloadStarted = 0;
            var firstPeer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            void EnqueuePeers(List<PeerInfo> peers, PeerSource source = PeerSource.Tracker)
            {
                if (peers.Count == 0) return;
                context.Pool.Add(peers, source);
                peerQueue.Enqueue(peers);
                try { peerPulse.Release(); } catch (ObjectDisposedException) { }
            }

            async Task AnnounceAndFinishAsync()
            {
                try
                {
                    ErrorLogger.LogMessage($"[TorrentEngine] Announcing to all trackers...", "INFO");
                    var response = await context.TrackerClient!.AnnounceAsync(
                        torrent.Uploaded,
                        torrent.Downloaded,
                        torrent.TotalSize - torrent.Downloaded,
                        TrackerEvent.Started,
                        peers => EnqueuePeers(peers));
                    ErrorLogger.LogMessage($"[TorrentEngine] Found {response.Peers.Count} unique peers from all trackers", "INFO");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    ErrorLogger.LogMessage($"[TorrentEngine] Announce failed: {ex.Message}", "WARN");
                }
                finally
                {
                    Interlocked.Exchange(ref announceFinished, 1);
                    try { peerPulse.Release(); } catch (ObjectDisposedException) { }
                }
            }

            async Task ConnectAsPeersArriveAsync()
            {
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        bool signaled = await peerPulse.WaitAsync(TimeSpan.FromMilliseconds(250), ct);
                        if (!signaled
                            && Volatile.Read(ref announceFinished) == 1
                            && Volatile.Read(ref dhtFinished) == 1
                            && peerQueue.IsEmpty)
                            break;

                        while (peerQueue.TryDequeue(out var batch))
                        {
                            if (Volatile.Read(ref downloadStarted) == 0)
                            {
                                torrent.ActivityText = $"Connecting to {batch.Count} peers…";
                                TorrentUpdated?.Invoke(this, torrent);
                            }

                            int connected = await TryConnectToPeersAsync(context, batch, ct);
                            if (connected > 0)
                                firstPeer.TrySetResult();
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
            }

            async Task LookupDhtAsync()
            {
                try
                {
                    if (context.Metadata?.IsPrivate == true)
                    {
                        ErrorLogger.LogMessage($"[DHT] {torrent.Name} is private, using trackers only", "INFO");
                        return;
                    }

                    var hash = context.Metadata?.GetInfoHashBytes();
                    if (hash == null || hash.Length != 20)
                        return;

                    if (Volatile.Read(ref downloadStarted) == 0)
                    {
                        torrent.ActivityText = "Searching DHT…";
                        TorrentUpdated?.Invoke(this, torrent);
                    }

                    await _dht.GetPeersAsync(hash, _listenPort, peers =>
                    {
                        ErrorLogger.LogMessage($"[DHT] {peers.Count} peers for {torrent.Name}", "INFO");
                        EnqueuePeers(peers, PeerSource.Dht);
                    }, ct);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    ErrorLogger.LogMessage($"[DHT] Lookup failed: {ex.Message}", "WARN");
                }
                finally
                {
                    Interlocked.Exchange(ref dhtFinished, 1);
                    try { peerPulse.Release(); } catch (ObjectDisposedException) { }
                }
            }

            var announceTask = AnnounceAndFinishAsync();
            var dhtTask = LookupDhtAsync();
            var connectTask = ConnectAsPeersArriveAsync();
            _ = dhtTask.ContinueWith(t =>
            {
                if (t.IsFaulted)
                    ErrorLogger.LogMessage($"[DHT] Lookup stopped: {t.Exception?.GetBaseException().Message}", "WARN");
            }, TaskScheduler.Default);
            _ = announceTask.ContinueWith(t =>
            {
                if (t.IsFaulted)
                    ErrorLogger.LogMessage($"[TorrentEngine] Announce stopped: {t.Exception?.GetBaseException().Message}", "WARN");
            }, TaskScheduler.Default);
            _ = connectTask.ContinueWith(t =>
            {
                if (t.IsFaulted)
                    ErrorLogger.LogMessage($"[TorrentEngine] Peer connect loop stopped: {t.Exception?.GetBaseException().Message}", "WARN");
            }, TaskScheduler.Default);

            await Task.WhenAny(firstPeer.Task, connectTask);
            ct.ThrowIfCancellationRequested();

            EnsureSessionLoops(context, ct);

            if (!firstPeer.Task.IsCompleted)
            {
                ErrorLogger.LogMessage($"[TorrentEngine] No peers yet. Keeping the peer list and retrying.", "INFO");
                while (!ct.IsCancellationRequested)
                {
                    bool any;
                    lock (context.PeerLock)
                        any = context.Peers.Any(p => p.IsConnected);
                    if (any)
                        break;
                    torrent.State = TorrentState.Downloading;
                    torrent.ActivityText = $"Looking for peers · {context.Pool.Count} known";
                    TorrentUpdated?.Invoke(this, torrent);
                    await Task.Delay(2000, ct);
                }
            }

            Interlocked.Exchange(ref downloadStarted, 1);

            // Step 5: Download pieces using multi-peer pipelining!
            await DownloadPiecesAsync(context, ct);

            // Download complete!
            if (context.PieceManager.IsComplete)
            {
                ErrorLogger.LogMessage($"[TorrentEngine] ✓ Download complete! {torrent.Name}", "INFO");
                torrent.DownloadSpeed = 0;
                torrent.ETA = TimeSpan.Zero;
                torrent.State = TorrentState.Seeding;
                torrent.Progress = 100.0;
                TorrentUpdated?.Invoke(this, torrent);
                
                try
                {
                    await context.TrackerClient!.AnnounceAsync(
                        torrent.Uploaded, torrent.Downloaded, 0, TrackerEvent.Completed);
                }
                catch { /* Non-fatal */ }

                torrent.ActivityText = string.Empty;
                TorrentUpdated?.Invoke(this, torrent);
                await Task.Delay(Timeout.Infinite, ct);
            }
        }
        catch (OperationCanceledException)
        {
            ErrorLogger.LogMessage($"[TorrentEngine] Download cancelled: {torrent.Name}", "INFO");
            torrent.State = TorrentState.Stopped;
            TorrentUpdated?.Invoke(this, torrent);
        }
        catch (Exception ex)
        {
            ErrorLogger.LogException(ex, $"[TorrentEngine] Download error for {torrent.Name}");
            torrent.State = TorrentState.Error;
            TorrentUpdated?.Invoke(this, torrent);
        }
    }

    // ═══════════════════════════════════════════════════════════
    //  MULTI-PEER PIPELINED DOWNLOAD
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// Downloads pieces using multiple per-peer workers in parallel.
    /// Each worker pipelines block requests (keeps PIPELINE_DEPTH requests in-flight).
    /// The manager loop spawns workers for new unchoked peers and reports progress.
    /// </summary>
    private async Task DownloadPiecesAsync(TorrentContext context, CancellationToken ct)
    {
        var torrent = context.Torrent;

        // Send interested to ALL connected peers so they can unchoke us
        await SendInterestedToAllPeers(context);

        // Track per-peer worker tasks: peer → worker task
        var activeWorkers = new Dictionary<PeerConnection, Task>();
        long lastProgressBytes = 0;
        var lastProgressTime = DateTime.UtcNow;
        int lastLoggedPieces = 0;
        int noWorkerCycles = 0;

        while (!context.PieceManager!.IsComplete && !ct.IsCancellationRequested)
        {
            // Peers that connect after the download has started still need
            // an interested message before they will unchoke us.
            List<PeerConnection> needInterested;
            lock (context.PeerLock)
            {
                needInterested = context.Peers
                    .Where(p => p.IsConnected && p.PeerChoking && !activeWorkers.ContainsKey(p))
                    .ToList();
            }
            foreach (var peer in needInterested)
            {
                try { await peer.SendInterestedAsync(); } catch { }
            }

            // ── Gather unchoked peers ──────────────────────────────
            List<PeerConnection> unchokedPeers;
            lock (context.PeerLock)
            {
                unchokedPeers = context.Peers
                    .Where(p => p.IsConnected && !p.PeerChoking && p.PeerBitfield != null)
                    .ToList();
            }

            // ── Spawn a worker for each unchoked peer that doesn't have one ──
            foreach (var peer in unchokedPeers)
            {
                if (!activeWorkers.TryGetValue(peer, out var existingTask) || existingTask.IsCompleted)
                {
                    activeWorkers[peer] = PeerDownloadWorkerSafeAsync(context, peer, ct);
                }
            }

            // ── Prune dead workers ────────────────────────────────
            var dead = activeWorkers
                .Where(kv => kv.Value.IsCompleted || !kv.Key.IsConnected)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var d in dead)
                activeWorkers.Remove(d);

            // ── Report progress ───────────────────────────────────
            var now = DateTime.UtcNow;
            int completedPieces = context.PieceManager.CompletedPiecesCount;
            int reservedPieces  = context.PieceManager.ReservedPiecesCount;

            if (completedPieces > lastLoggedPieces || (now - lastProgressTime).TotalMilliseconds >= PROGRESS_INTERVAL_MS)
            {
                long currentBytes = context.PieceManager.GetDownloadedBytes();
                double elapsedSec = (now - lastProgressTime).TotalSeconds;
                long bytesDelta = currentBytes - lastProgressBytes;
                double speed = elapsedSec > 0 ? bytesDelta / elapsedSec : 0;

                torrent.Downloaded = currentBytes;
                torrent.Progress = context.PieceManager.GetProgress();
                if (!string.IsNullOrEmpty(torrent.ActivityText))
                    torrent.ActivityText = string.Empty;
                torrent.DownloadSpeed = (int)Math.Clamp(speed, 0, int.MaxValue);

                int connected;
                int known;
                lock (context.PeerLock)
                {
                    known = context.Peers.Count;
                    connected = context.Peers.Count(p => p.IsConnected);
                }
                torrent.PeersConnected = connected;
                torrent.PeersTotal = known;

                long remaining = Math.Max(0, torrent.TotalSize - currentBytes);
                torrent.ETA = speed > 1 ? TimeSpan.FromSeconds(remaining / speed) : TimeSpan.Zero;

                string modeTag = context.PieceManager.IsEndgameMode ? " 🏁ENDGAME" : "";
                ErrorLogger.LogMessage(
                    $"[TorrentEngine] ⚡ {torrent.Progress:F1}%{modeTag} | " +
                    $"{completedPieces}/{context.PieceManager.Pieces.Count} pieces | " +
                    $"{FormatBytes(currentBytes)}/{FormatBytes(torrent.TotalSize)} | " +
                    $"{FormatSpeed(speed)} | " +
                    $"{activeWorkers.Count} workers, {reservedPieces} in-flight, {unchokedPeers.Count} unchoked",
                    "INFO");

                TorrentUpdated?.Invoke(this, torrent);

                lastProgressBytes = currentBytes;
                lastProgressTime  = now;
                lastLoggedPieces  = completedPieces;
            }

            // ── Handle starvation ─────────────────────────────────
            if (activeWorkers.Count == 0)
            {
                noWorkerCycles++;

                if (noWorkerCycles >= 3)
                {
                    // Try to find any usable peer
                    var peer = await WaitForUnchokedPeer(context, ct);
                    if (peer == null && !context.PieceManager.IsComplete)
                    {
                        ErrorLogger.LogMessage("[TorrentEngine] No usable peers after waiting. Giving up.", "ERROR");
                        torrent.State = TorrentState.Error;
                        TorrentUpdated?.Invoke(this, torrent);
                        return;
                    }
                    noWorkerCycles = 0;
                }
                else
                {
                    await Task.Delay(1000, ct);
                }
            }
            else
            {
                noWorkerCycles = 0;
                await Task.Delay(250, ct); // Normal polling interval
            }
        }

        // Wait for all workers to finish
        if (activeWorkers.Count > 0)
        {
            try { await Task.WhenAll(activeWorkers.Values); } catch { }
        }
    }

    /// <summary>
    /// Safe wrapper — catches everything so the task never faults unobserved.
    /// </summary>
    private async Task PeerDownloadWorkerSafeAsync(
        TorrentContext context, PeerConnection peer, CancellationToken ct)
    {
        try
        {
            await PeerDownloadWorkerAsync(context, peer, ct);
        }
        catch (OperationCanceledException) { /* Expected during shutdown */ }
        catch (Exception ex)
        {
            ErrorLogger.LogMessage(
                $"[Worker {peer.PeerIp}:{peer.PeerPort}] Worker crashed: {ex.Message}", "WARN");
        }
    }

    /// <summary>
    /// Per-peer download worker: picks pieces, pipelines block requests, verifies & writes.
    /// Runs until the peer disconnects, chokes us, or the download completes.
    /// Automatically switches to endgame mode when remaining pieces ≤ 1%.
    /// </summary>
    private async Task PeerDownloadWorkerAsync(
        TorrentContext context, PeerConnection peer, CancellationToken ct)
    {
        string tag = $"{peer.PeerIp}:{peer.PeerPort}";
        int piecesFromThisPeer = 0;

        ErrorLogger.LogMessage($"[Worker {tag}] ▶ Started (pipeline depth: {PIPELINE_DEPTH})", "INFO");

        while (peer.IsConnected
            && !peer.PeerChoking
            && !context.PieceManager!.IsComplete
            && !ct.IsCancellationRequested)
        {
            bool endgame = context.PieceManager.IsEndgameMode;

            // 1. Reserve a piece for this peer
            List<BitField> swarm;
            lock (context.PeerLock)
            {
                swarm = context.Peers
                    .Where(p => p.IsConnected && p.PeerBitfield != null)
                    .Select(p => p.PeerBitfield!)
                    .ToList();
            }

            Piece? piece;
            var offered = peer.PeerBitfield ?? new BitField(0);
            piece = endgame
                ? context.PieceManager.ReservePieceEndgame(offered, swarm)
                : context.PieceManager.ReservePiece(offered, swarm);

            if (piece == null)
            {
                // No pieces this peer has — wait and re-check
                await Task.Delay(500, ct);
                continue;
            }

            if (endgame && !context.EndgameLogged)
            {
                context.EndgameLogged = true;
                ErrorLogger.LogMessage(
                    $"[TorrentEngine] 🏁 ENDGAME MODE activated! {context.PieceManager.RemainingPiecesCount} pieces remaining", "INFO");
            }

            // If piece was already completed by another peer (endgame race), skip immediately
            if (piece.IsVerified)
                continue;

            bool success = false;
            bool isEndgamePiece = endgame;
            try
            {
                // 2. Pipeline all block requests for this piece
                int pipelineDepth = endgame ? ENDGAME_PIPELINE : PIPELINE_DEPTH;
                success = await DownloadPiecePipelinedAsync(peer, piece, ct, pipelineDepth);
            }
            catch (Exception ex) when (
                ex is InvalidOperationException
                || ex is IOException
                || ex is SocketException)
            {
                // Peer died during download — expected
                success = false;
            }

            // After download, check again if another worker already completed this piece
            if (piece.IsVerified)
                continue;

            if (!success)
            {
                if (!isEndgamePiece)
                {
                    piece.Reset();
                    context.PieceManager.ReleasePiece(piece.Index);
                }
                if (!peer.IsConnected || peer.PeerChoking)
                    break; // Peer died or choked — exit worker
                continue;  // Pick another piece
            }

            // 3. Verify SHA-1 hash
            if (!piece.Verify())
            {
                ErrorLogger.LogMessage(
                    $"[Worker {tag}] Piece {piece.Index} FAILED hash check, releasing", "WARN");
                piece.Reset();
                if (!isEndgamePiece)
                    context.PieceManager.ReleasePiece(piece.Index);
                continue;
            }

            // 4. Atomically claim the right to write this piece to disk.
            //    In endgame, multiple workers may verify the same piece — only one should write.
            if (!piece.TryClaimForWrite())
            {
                // Another worker already claimed this piece — skip
                continue;
            }

            try
            {
                byte[]? data = piece.GetPieceData();
                if (data == null)
                {
                    // Block data was freed by another worker — piece already handled
                    continue;
                }

                await context.DiskManager!.WritePieceAsync(piece.Index, data);
                context.PieceManager.MarkPieceComplete(piece.Index);
                context.Pool.NoteData(peer.PeerIp, peer.PeerPort);
                piecesFromThisPeer++;
                _ = BroadcastHaveAsync(context, piece.Index);

                // Free block memory now that piece is written to disk
                piece.FreeBlockData();

                // Endgame: cancel duplicate requests for this piece on all other peers
                if (isEndgamePiece)
                {
                    await CancelDuplicateRequestsAsync(context, peer, piece);
                }
            }
            catch (Exception ex)
            {
                ErrorLogger.LogMessage(
                    $"[Worker {tag}] Failed to write piece {piece.Index} to disk: {ex.Message}", "ERROR");
                // Don't reset the piece — it was verified, just disk write failed.
                // Another attempt (or a retry) can try again.
                if (!isEndgamePiece)
                    context.PieceManager.ReleasePiece(piece.Index);
            }
        }

        ErrorLogger.LogMessage(
            $"[Worker {tag}] ■ Stopped (downloaded {piecesFromThisPeer} pieces, " +
            $"connected={peer.IsConnected}, choking={peer.PeerChoking})", "INFO");
    }

    /// <summary>
    /// Endgame mode: Cancel outstanding requests for a completed piece on all other peers.
    /// This prevents wasting bandwidth on blocks we already have.
    /// </summary>
    private async Task CancelDuplicateRequestsAsync(TorrentContext context, PeerConnection completedBy, Piece piece)
    {
        List<PeerConnection> otherPeers;
        lock (context.PeerLock)
        {
            otherPeers = context.Peers
                .Where(p => p != completedBy && p.IsConnected)
                .ToList();
        }

        if (otherPeers.Count == 0) return;

        // Build cancel list for all blocks in this piece
        var cancels = piece.Blocks
            .Select(b => (piece.Index, (int)b.Offset, b.Length))
            .ToList();

        ErrorLogger.LogMessage(
            $"[Endgame] Cancelling {cancels.Count} blocks of piece {piece.Index} on {otherPeers.Count} other peers", "INFO");

        var cancelTasks = otherPeers.Select(p => p.SendCancelBatchAsync(cancels));
        try { await Task.WhenAll(cancelTasks); } catch { /* best-effort */ }
    }

    /// <summary>
    /// Downloads all blocks for a single piece using aggressive pipelining.
    /// Keeps up to the specified pipeline depth requests in-flight at all times,
    /// refilling the pipeline as responses arrive. Uses batch sending for efficiency.
    /// In endgame mode, also checks if the piece was already completed by another peer.
    /// </summary>
    private async Task<bool> DownloadPiecePipelinedAsync(
        PeerConnection peer, Piece piece, CancellationToken ct, int pipelineDepth = PIPELINE_DEPTH)
    {
        var startTime = DateTime.UtcNow;

        while (!piece.IsComplete && !piece.IsVerified
            && peer.IsConnected && !peer.PeerChoking && !ct.IsCancellationRequested)
        {
            // Check piece-level timeout
            if ((DateTime.UtcNow - startTime).TotalSeconds > PIECE_TIMEOUT_SEC)
            {
                ErrorLogger.LogMessage(
                    $"[Pipeline {peer.PeerIp}] Piece {piece.Index} timed out after {PIECE_TIMEOUT_SEC}s", "WARN");
                return false;
            }

            // Count in-flight blocks
            int inFlight = 0;
            foreach (var b in piece.Blocks)
                if (b.IsRequested && !b.IsReceived) inFlight++;

            // Re-request timed-out blocks (makes them available for GetNextBlockToRequest)
            foreach (var b in piece.Blocks)
            {
                if (b.IsTimedOut(TimeSpan.FromSeconds(BLOCK_TIMEOUT_SEC)))
                {
                    b.Reset();
                    inFlight--;
                }
            }

            // Fill the pipeline up to depth
            int slotsAvailable = pipelineDepth - inFlight;
            if (slotsAvailable > 0)
            {
                var batch = new List<(int, int, int)>();

                for (int i = 0; i < slotsAvailable; i++)
                {
                    var block = piece.GetNextBlockToRequest();
                    if (block == null) break;

                    piece.MarkBlockRequested((int)block.Offset);
                    batch.Add((piece.Index, (int)block.Offset, block.Length));
                }

                if (batch.Count > 0)
                {
                    await peer.SendRequestBatchAsync(batch);
                }
            }

            // Brief wait to avoid busy-spinning
            if (!piece.IsComplete && !piece.IsVerified)
                await Task.Delay(15, ct);
        }

        return piece.IsComplete;
    }

    // ═══════════════════════════════════════════════════════════
    //  PEER MANAGEMENT HELPERS
    // ═══════════════════════════════════════════════════════════

    /// <summary>
    /// Try to connect to peers from the tracker response (outgoing connections).
    /// Connects to ALL reachable peers, not just the first one.
    /// Returns the number of newly connected peers.
    /// </summary>
    private async Task<int> TryConnectToPeersAsync(
        TorrentContext context, List<PeerInfo> peers, CancellationToken ct)
    {
        if (peers.Count == 0) return 0;

        // Filter out peers we already have
        var existingPeers = new HashSet<string>();
        lock (context.PeerLock)
        {
            foreach (var p in context.Peers)
                existingPeers.Add($"{p.PeerIp}:{p.PeerPort}");
        }

        var newPeers = peers.Where(p => !existingPeers.Contains($"{p.IP}:{p.Port}")).ToList();
        if (newPeers.Count == 0)
        {
            ErrorLogger.LogMessage($"[TorrentEngine] All {peers.Count} peers already known", "INFO");
            return 0;
        }

        ErrorLogger.LogMessage($"[TorrentEngine] Attempting to connect to {newPeers.Count} new peers (parallel)...", "INFO");
        
        int successCount = 0;
        int failCount = 0;

        // Connect in parallel batches of 20
        const int batchSize = 20;
        for (int batchStart = 0; batchStart < newPeers.Count; batchStart += batchSize)
        {
            if (ct.IsCancellationRequested) break;

            var batch = newPeers.Skip(batchStart).Take(batchSize).ToList();

            var peerTasks = batch.Select(async peerInfo =>
            {
                if (!context.Pool.TryClaim(peerInfo.IP, peerInfo.Port))
                    return;

                var peer = new PeerConnection(
                    peerInfo.IP, peerInfo.Port,
                    context.Metadata!.GetInfoHashBytes(), _peerId);

                try
                {
                    bool connected = await peer.ConnectAsync(8000);
                    if (connected)
                    {
                        AttachPeer(context, peer);
                        Interlocked.Increment(ref successCount);
                        return;
                    }
                    context.Pool.NoteFailure(peerInfo.IP, peerInfo.Port);
                    peer.Dispose();
                    Interlocked.Increment(ref failCount);
                }
                catch
                {
                    context.Pool.NoteFailure(peerInfo.IP, peerInfo.Port);
                    peer.Dispose();
                    Interlocked.Increment(ref failCount);
                }
            });

            await Task.WhenAll(peerTasks);
        }

        ErrorLogger.LogMessage($"[TorrentEngine] Peer connection results: {successCount} connected, {failCount} failed", "INFO");
        
        int totalConnected;
        lock (context.PeerLock)
        {
            totalConnected = context.Peers.Count(p => p.IsConnected);
        }
        ErrorLogger.LogMessage($"[TorrentEngine] Total connected peers now: {totalConnected}", "INFO");

        return successCount;
    }

    /// <summary>
    /// Wait for incoming peers while periodically re-announcing to find new peers.
    /// Gives up after 3 re-announce cycles with no success.
    /// </summary>
    private async Task<bool> WaitForPeerWithReAnnounce(TorrentContext context, CancellationToken ct)
    {
        const int maxRetries = 3;
        const int waitBetweenAnnouncesSeconds = 10;

        for (int attempt = 0; attempt < maxRetries && !ct.IsCancellationRequested; attempt++)
        {
            if (attempt == 0 && context.Metadata?.IsPrivate != true)
            {
                context.Torrent.ActivityText = "Searching DHT…";
                TorrentUpdated?.Invoke(this, context.Torrent);
                try
                {
                    int dhtConnected = await ConnectDhtPeersAsync(context, ct);
                    if (dhtConnected > 0)
                        return true;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    ErrorLogger.LogMessage($"[DHT] Retry lookup failed: {ex.Message}", "WARN");
                }
            }

            ErrorLogger.LogMessage($"[TorrentEngine] Waiting for incoming peers (attempt {attempt + 1}/{maxRetries})...", "INFO");
            context.Torrent.ActivityText = $"No peers yet · try {attempt + 1} of {maxRetries}";
            context.Torrent.State = TorrentState.Downloading;
            TorrentUpdated?.Invoke(this, context.Torrent);

            try
            {
                bool gotPeer = await context.IncomingPeerSignal.WaitAsync(
                    TimeSpan.FromSeconds(waitBetweenAnnouncesSeconds), ct);

                if (gotPeer)
                {
                    lock (context.PeerLock)
                    {
                        if (context.Peers.Any(p => p.IsConnected))
                        {
                            ErrorLogger.LogMessage($"[TorrentEngine] ✓ Got incoming peer!", "INFO");
                            return true;
                        }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }

            // Re-announce to trackers
            ErrorLogger.LogMessage($"[TorrentEngine] Re-announcing to trackers...", "INFO");
            context.Torrent.ActivityText = "Finding more peers…";
            TorrentUpdated?.Invoke(this, context.Torrent);
            try
            {
                var response = await context.TrackerClient!.AnnounceAsync(
                    context.Torrent.Uploaded,
                    context.Torrent.Downloaded,
                    context.Torrent.TotalSize - context.Torrent.Downloaded,
                    TrackerEvent.Started
                );

                if (response.Peers.Count > 0)
                {
                    int connected = await TryConnectToPeersAsync(context, response.Peers, ct);
                    if (connected > 0) return true;
                }
            }
            catch (Exception ex)
            {
                ErrorLogger.LogMessage($"[TorrentEngine] Re-announce failed: {ex.Message}", "WARN");
            }
        }

        return false;
    }

    /// <summary>
    /// Safe wrapper for ReAnnounceLoopAsync.
    /// </summary>
    private async Task ReAnnounceLoopSafeAsync(TorrentContext context, CancellationToken ct)
    {
        try
        {
            await ReAnnounceLoopAsync(context, ct);
        }
        catch (OperationCanceledException) { /* Expected during shutdown */ }
        catch (Exception ex)
        {
            ErrorLogger.LogMessage($"[TorrentEngine] Re-announce loop crashed: {ex.Message}", "WARN");
        }
    }

    /// <summary>
    /// Periodic re-announce in background to discover new peers while downloading.
    /// </summary>
    private async Task ReAnnounceLoopAsync(TorrentContext context, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(2), ct);

                ErrorLogger.LogMessage($"[TorrentEngine] Periodic re-announce...", "INFO");
                var response = await context.TrackerClient!.AnnounceAsync(
                    context.Torrent.Uploaded,
                    context.Torrent.Downloaded,
                    context.Torrent.TotalSize - context.Torrent.Downloaded,
                    TrackerEvent.Started
                );

                if (response.Peers.Count > 0)
                {
                    int connected = await TryConnectToPeersAsync(context, response.Peers, ct);
                    if (connected > 0)
                        await SendInterestedToAllPeers(context);
                }

                int dhtConnected = await ConnectDhtPeersAsync(context, ct);
                if (dhtConnected > 0)
                    await SendInterestedToAllPeers(context);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                ErrorLogger.LogMessage($"[TorrentEngine] Re-announce error: {ex.Message}", "WARN");
            }
        }
    }

    /// <summary>
    /// Ask the DHT for peers and connect to whatever it returns.
    /// Private torrents are skipped.
    /// </summary>
    private async Task<int> ConnectDhtPeersAsync(TorrentContext context, CancellationToken ct)
    {
        if (context.Metadata == null || context.Metadata.IsPrivate)
            return 0;

        var hash = context.Metadata.GetInfoHashBytes();
        if (hash.Length != 20)
            return 0;

        var found = new List<PeerInfo>();
        await _dht.GetPeersAsync(hash, _listenPort, batch =>
        {
            lock (found)
                found.AddRange(batch);
        }, ct);

        List<PeerInfo> copy;
        lock (found)
            copy = found.DistinctBy(p => $"{p.IP}:{p.Port}").ToList();

        if (copy.Count == 0)
            return 0;

        ErrorLogger.LogMessage($"[DHT] Connecting to {copy.Count} peers for {context.Torrent.Name}", "INFO");
        return await TryConnectToPeersAsync(context, copy, ct);
    }

    /// <summary>
    /// Send interested message to all connected peers so they may unchoke us.
    /// </summary>
    private async Task SendInterestedToAllPeers(TorrentContext context)
    {
        List<PeerConnection> connectedPeers;
        lock (context.PeerLock)
        {
            connectedPeers = context.Peers.Where(p => p.IsConnected).ToList();
        }

        ErrorLogger.LogMessage($"[TorrentEngine] Sending interested to {connectedPeers.Count} connected peers", "INFO");

        foreach (var peer in connectedPeers)
        {
            try
            {
                await peer.SendInterestedAsync();
            }
            catch (Exception ex)
            {
                ErrorLogger.LogMessage(
                    $"[TorrentEngine] Failed to send interested to {peer.PeerIp}:{peer.PeerPort}: {ex.Message}", "WARN");
            }
        }
    }

    /// <summary>
    /// Wait for an unchoked peer, sending interested messages and waiting for unchoke.
    /// </summary>
    private async Task<PeerConnection?> WaitForUnchokedPeer(TorrentContext context, CancellationToken ct)
    {
        // Check if we have any connected peers that are just choking us
        List<PeerConnection> chokingPeers;
        lock (context.PeerLock)
        {
            chokingPeers = context.Peers.Where(p => p.IsConnected && p.PeerChoking).ToList();
        }

        if (chokingPeers.Count > 0)
        {
            ErrorLogger.LogMessage(
                $"[TorrentEngine] {chokingPeers.Count} peers are choking us, sending interested and waiting...", "INFO");

            foreach (var peer in chokingPeers)
            {
                try { await peer.SendInterestedAsync(); } catch { }
            }

            // Wait up to 15 seconds for any peer to unchoke us
            for (int i = 0; i < 150 && !ct.IsCancellationRequested; i++)
            {
                await Task.Delay(100, ct);
                lock (context.PeerLock)
                {
                    var unchoked = context.Peers
                        .FirstOrDefault(p => p.IsConnected && !p.PeerChoking && p.PeerBitfield != null);
                    if (unchoked != null)
                    {
                        ErrorLogger.LogMessage(
                            $"[TorrentEngine] Peer {unchoked.PeerIp}:{unchoked.PeerPort} unchoked us!", "INFO");
                        return unchoked;
                    }
                }
            }
        }

        // No connected peers at all — wait for incoming or re-announce
        ErrorLogger.LogMessage($"[TorrentEngine] No usable peers. Waiting for incoming/re-announce...", "WARN");

        for (int attempt = 0; attempt < 3 && !ct.IsCancellationRequested; attempt++)
        {
            bool gotPeer = await context.IncomingPeerSignal.WaitAsync(TimeSpan.FromSeconds(30), ct);
            if (gotPeer)
            {
                await SendInterestedToAllPeers(context);
                await Task.Delay(3000, ct);
                lock (context.PeerLock)
                {
                    var unchoked = context.Peers
                        .FirstOrDefault(p => p.IsConnected && !p.PeerChoking && p.PeerBitfield != null);
                    if (unchoked != null) return unchoked;
                }
            }

            // Re-announce
            try
            {
                var response = await context.TrackerClient!.AnnounceAsync(
                    context.Torrent.Uploaded, context.Torrent.Downloaded,
                    context.Torrent.TotalSize - context.Torrent.Downloaded,
                    TrackerEvent.Started);

                if (response.Peers.Count > 0)
                {
                    int connected = await TryConnectToPeersAsync(context, response.Peers, ct);
                    if (connected > 0)
                    {
                        await SendInterestedToAllPeers(context);
                        await Task.Delay(3000, ct);
                        lock (context.PeerLock)
                        {
                            var unchoked = context.Peers
                                .FirstOrDefault(p => p.IsConnected && !p.PeerChoking && p.PeerBitfield != null);
                            if (unchoked != null) return unchoked;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLogger.LogMessage($"[TorrentEngine] Re-announce failed: {ex.Message}", "WARN");
            }
        }

        return null;
    }

    // ═══════════════════════════════════════════════════════════
    //  PEER POOL, UPLOAD, PEX
    // ═══════════════════════════════════════════════════════════

    private IReadOnlyList<byte[]> SnapshotInfoHashes()
    {
        lock (_torrentContexts)
        {
            return _torrentContexts.Values
                .Select(c => c.Metadata?.GetInfoHashBytes())
                .Where(h => h is { Length: 20 })
                .Cast<byte[]>()
                .ToList();
        }
    }

    private TorrentContext? FindContext(byte[] infoHash)
    {
        string key = BitConverter.ToString(infoHash).Replace("-", "").ToUpperInvariant();
        lock (_torrentContexts)
        {
            return _torrentContexts.TryGetValue(key, out var context) ? context : null;
        }
    }

    private void OnIncomingUtp(UtpConnection connection)
    {
        _ = HandleIncomingUtpAsync(connection);
    }

    private async Task HandleIncomingUtpAsync(UtpConnection connection)
    {
        try
        {
            byte[] first = new byte[1];
            if (await connection.ReadAsync(first, 0, 1) != 1)
            {
                connection.Dispose();
                return;
            }

            Stream stream = connection;
            byte[]? infoHash;
            string peerId;
            if (first[0] == 19)
            {
                var handshakeBytes = new byte[68];
                handshakeBytes[0] = 19;
                int got = 1;
                while (got < 68)
                {
                    int n = await stream.ReadAsync(handshakeBytes.AsMemory(got, 68 - got));
                    if (n == 0)
                    {
                        connection.Dispose();
                        return;
                    }
                    got += n;
                }
                var handshake = HandshakeMessage.Decode(handshakeBytes);
                if (handshake == null)
                {
                    connection.Dispose();
                    return;
                }
                infoHash = handshake.InfoHash;
                peerId = handshake.PeerId;
            }
            else
            {
                var accepted = await MseHandshake.AcceptAsync(stream, first[0], SnapshotInfoHashes(), CancellationToken.None);
                if (accepted == null || accepted.Value.InitialPayload.Length < 68)
                {
                    connection.Dispose();
                    return;
                }
                stream = accepted.Value.Stream;
                var handshake = HandshakeMessage.Decode(accepted.Value.InitialPayload);
                if (handshake == null)
                {
                    connection.Dispose();
                    return;
                }
                infoHash = handshake.InfoHash;
                peerId = handshake.PeerId;
            }

            var context = FindContext(infoHash);
            if (context == null)
            {
                connection.Dispose();
                return;
            }

            var peer = await PeerConnection.AdoptIncomingAsync(
                stream, null, connection.Remote.Address.ToString(), connection.Remote.Port, infoHash, _peerId);
            if (peer == null)
            {
                connection.Dispose();
                return;
            }
            AttachPeer(context, peer);
        }
        catch
        {
            try { connection.Dispose(); } catch { }
        }
    }

    private async void OnIncomingEncrypted(Stream stream, TcpClient client, byte[] infoHash, string remotePeerId)
    {
        try
        {
            var context = FindContext(infoHash);
            if (context == null)
            {
                try { client.Close(); } catch { }
                return;
            }

            string ip = "unknown";
            int port = 0;
            if (client.Client.RemoteEndPoint is IPEndPoint ep)
            {
                ip = ep.Address.ToString();
                port = ep.Port;
            }

            var peer = await PeerConnection.AdoptIncomingAsync(stream, client, ip, port, infoHash, _peerId);
            if (peer != null)
                AttachPeer(context, peer);
        }
        catch (Exception ex)
        {
            ErrorLogger.LogMessage($"[TorrentEngine] Encrypted incoming peer failed: {ex.Message}", "WARN");
            try { client.Close(); } catch { }
        }
    }

    private void EnsureSessionLoops(TorrentContext context, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref context.LoopsStarted, 1) == 1)
            return;
        _ = MaintainPeersSafeAsync(context, ct);
        _ = ReAnnounceLoopSafeAsync(context, ct);
        _ = UploadStatsLoopAsync(context, ct);
    }

    private async Task MaintainPeersSafeAsync(TorrentContext context, CancellationToken ct)
    {
        try { await MaintainPeersAsync(context, ct); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ErrorLogger.LogMessage($"[TorrentEngine] Peer pool stopped: {ex.Message}", "WARN");
        }
    }

    private async Task MaintainPeersAsync(TorrentContext context, CancellationToken ct)
    {
        int tick = 0;
        while (!ct.IsCancellationRequested)
        {
            var batch = context.Pool.ClaimReady(8);
            var dials = batch.Select(async target =>
            {
                var peer = new PeerConnection(target.Ip, target.Port, context.Metadata!.GetInfoHashBytes(), _peerId);
                try
                {
                    if (await peer.ConnectAsync(8000))
                        AttachPeer(context, peer);
                    else
                    {
                        context.Pool.NoteFailure(target.Ip, target.Port);
                        peer.Dispose();
                    }
                }
                catch
                {
                    context.Pool.NoteFailure(target.Ip, target.Port);
                    peer.Dispose();
                }
            });
            await Task.WhenAll(dials);

            tick++;
            if (tick % 5 == 0)
                await RefreshUnchokesAsync(context);
            if (tick % 30 == 0 && context.AllowPex)
                await BroadcastPexAsync(context);

            await Task.Delay(2000, ct);
        }
    }

    private void AttachPeer(TorrentContext context, PeerConnection peer)
    {
        context.Pool.Add(peer.PeerIp, peer.PeerPort, PeerSource.Incoming);
        context.Pool.NoteConnected(peer.PeerIp, peer.PeerPort);
        peer.MessageReceived += (_, msg) => OnPeerMessageReceived(context, peer, msg);
        peer.PexPeers += found =>
        {
            if (context.AllowPex)
                context.Pool.Add(found, PeerSource.Pex);
        };
        peer.Disconnected += (_, _) =>
            context.Pool.NoteDisconnected(peer.PeerIp, peer.PeerPort, peer.Transferred);
        lock (context.PeerLock)
        {
            context.Peers.Add(peer);
            try { context.IncomingPeerSignal.Release(); } catch { }
        }
        _ = PreparePeerAsync(context, peer);
    }

    private async Task PreparePeerAsync(TorrentContext context, PeerConnection peer)
    {
        try
        {
            await peer.SendBitfieldAsync(context.PieceManager!.GetBitField());
            await peer.SendExtendedHandshakeAsync(_listenPort, context.AllowPex);
            if (context.PieceManager.IsComplete)
                await peer.SendNotInterestedAsync();
            else
                await peer.SendInterestedAsync();
            await RefreshUnchokesAsync(context);
        }
        catch (Exception ex)
        {
            ErrorLogger.LogMessage($"[TorrentEngine] Could not greet {peer.PeerIp}:{peer.PeerPort}: {ex.Message}", "WARN");
        }
    }

    private async Task RefreshUnchokesAsync(TorrentContext context)
    {
        List<PeerConnection> peers;
        lock (context.PeerLock)
            peers = context.Peers.Where(p => p.IsConnected).ToList();

        var slots = peers
            .Where(p => p.PeerInterested)
            .OrderByDescending(p => p.BytesDownloaded)
            .Take(4)
            .ToList();

        foreach (var peer in peers)
        {
            try
            {
                if (slots.Contains(peer))
                {
                    if (peer.AmChoking)
                        await peer.SendUnchokeAsync();
                }
                else if (!peer.AmChoking)
                {
                    await peer.SendChokeAsync();
                }
            }
            catch { /* Peer left mid-update. */ }
        }
    }

    private async Task BroadcastHaveAsync(TorrentContext context, int pieceIndex)
    {
        List<PeerConnection> peers;
        lock (context.PeerLock)
            peers = context.Peers.Where(p => p.IsConnected).ToList();
        foreach (var peer in peers)
        {
            try { await peer.SendHaveAsync(pieceIndex); }
            catch { /* Ignore a peer that left. */ }
        }
    }

    private async Task BroadcastPexAsync(TorrentContext context)
    {
        List<PeerConnection> peers;
        lock (context.PeerLock)
            peers = context.Peers.Where(p => p.IsConnected && p.RemotePexId != 0).ToList();
        if (peers.Count == 0)
            return;

        var infos = peers
            .Where(p => IPAddress.TryParse(p.PeerIp, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            .Take(50)
            .Select(p => new PeerInfo { IP = p.PeerIp, Port = p.PeerPort })
            .ToList();

        foreach (var peer in peers)
        {
            var others = infos.Where(i => i.IP != peer.PeerIp || i.Port != peer.PeerPort).ToList();
            if (others.Count == 0)
                continue;
            try { await peer.SendPexAsync(others); }
            catch { /* Ignore a peer that left. */ }
        }
    }

    private async Task ServeBlockAsync(TorrentContext context, PeerConnection peer, RequestMessage request)
    {
        try
        {
            if (peer.AmChoking || request.Length <= 0 || request.Length > 128 * 1024)
                return;
            if (context.PieceManager == null || !context.PieceManager.GetBitField().HasPiece(request.Index))
                return;

            byte[]? block = await ReadBlockAsync(context, request.Index, request.Begin, request.Length);
            if (block == null || !peer.IsConnected)
                return;

            await peer.SendPieceAsync(request.Index, request.Begin, block);
            lock (context.PeerLock)
                context.Torrent.Uploaded += block.Length;
        }
        catch (Exception ex)
        {
            ErrorLogger.LogMessage($"[TorrentEngine] Upload to {peer.PeerIp} failed: {ex.Message}", "WARN");
        }
    }

    private async Task<byte[]?> ReadBlockAsync(TorrentContext context, int pieceIndex, int begin, int length)
    {
        byte[] piece;
        lock (context.CacheLock)
        {
            if (context.CachedPiece == pieceIndex && context.CachedBytes != null)
            {
                piece = context.CachedBytes;
            }
            else
            {
                piece = Array.Empty<byte>();
            }
        }

        if (piece.Length == 0)
        {
            piece = await context.DiskManager!.ReadPieceAsync(pieceIndex);
            lock (context.CacheLock)
            {
                context.CachedPiece = pieceIndex;
                context.CachedBytes = piece;
            }
        }

        if (begin < 0 || length < 0 || begin + length > piece.Length)
            return null;
        var block = new byte[length];
        Buffer.BlockCopy(piece, begin, block, 0, length);
        return block;
    }

    private async Task UploadStatsLoopAsync(TorrentContext context, CancellationToken ct)
    {
        long lastUploaded = context.Torrent.Uploaded;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct);
                long uploaded = context.Torrent.Uploaded;
                context.Torrent.UploadSpeed = (int)Math.Max(0, uploaded - lastUploaded);
                lastUploaded = uploaded;

                int connected;
                lock (context.PeerLock)
                    connected = context.Peers.Count(p => p.IsConnected);
                context.Torrent.PeersConnected = connected;
                context.Torrent.PeersTotal = Math.Max(connected, context.Pool.Count);
                if (context.Torrent.State == TorrentState.Seeding)
                    TorrentUpdated?.Invoke(this, context.Torrent);
            }
        }
        catch (OperationCanceledException) { }
    }

    // ═══════════════════════════════════════════════════════════
    //  PEER MESSAGE HANDLER
    // ═══════════════════════════════════════════════════════════

    private void OnPeerMessageReceived(TorrentContext context, PeerConnection peer, PeerMessage message)
    {
        if (message is PieceMessage pieceMsg)
        {
            context.Pool.NoteData(peer.PeerIp, peer.PeerPort);
            var piece = context.PieceManager!.GetPiece(pieceMsg.Index);
            piece?.ReceiveBlock(pieceMsg.Begin, pieceMsg.Block);
        }
        else if (message is RequestMessage request)
        {
            _ = ServeBlockAsync(context, peer, request);
        }
        else if (message is InterestedMessage or NotInterestedMessage)
        {
            _ = RefreshUnchokesAsync(context);
        }
    }

    // ═══════════════════════════════════════════════════════════
    //  FORMATTING HELPERS
    // ═══════════════════════════════════════════════════════════

    private static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond >= 1024 * 1024)
            return $"{bytesPerSecond / (1024 * 1024):F1} MB/s";
        if (bytesPerSecond >= 1024)
            return $"{bytesPerSecond / 1024:F1} KB/s";
        return $"{bytesPerSecond:F0} B/s";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
        if (bytes >= 1024 * 1024)
            return $"{bytes / (1024.0 * 1024):F1} MB";
        if (bytes >= 1024)
            return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Stop listener and DHT
        try { _peerListener?.Dispose(); } catch { }
        try { _dht.Dispose(); } catch { }
        try { _utp.Dispose(); } catch { }

        // Clear download queue
        lock (_queueLock) { _downloadQueue.Clear(); }

        // Stop all torrents — use try-catch on each to not lose others on failure
        foreach (var torrent in _activeTorrents.ToList())
        {
            try { StopTorrentAsync(torrent).Wait(TimeSpan.FromSeconds(5)); } catch { }
        }

        _activeTorrents.Clear();
    }
}

/// <summary>
/// Internal context for managing a torrent download
/// </summary>
internal class TorrentContext
{
    public TorrentDownload Torrent { get; set; } = null!;
    public TorrentMetadata? Metadata { get; set; }
    public PieceManager? PieceManager { get; set; }
    public DiskManager? DiskManager { get; set; }
    public TrackerClient? TrackerClient { get; set; }
    public List<PeerConnection> Peers { get; set; } = new();
    public PeerPool Pool { get; } = new();
    public bool AllowPex { get; set; }
    public int LoopsStarted;
    public int CachedPiece = -1;
    public byte[]? CachedBytes;
    public object CacheLock { get; } = new();
    public object PeerLock { get; } = new object();
    public SemaphoreSlim IncomingPeerSignal { get; } = new SemaphoreSlim(0);
    public CancellationTokenSource? CancellationTokenSource { get; set; }
    public bool EndgameLogged { get; set; } // True once we've logged the endgame activation message
}

/// <summary>
/// Detailed torrent information (for display purposes)
/// </summary>
public class TorrentInfo
{
    public string Name { get; set; } = string.Empty;
    public string InfoHash { get; set; } = string.Empty;
    public long TotalSize { get; set; }
    public int PieceLength { get; set; }
    public int PieceCount { get; set; }
    public List<string> Trackers { get; set; } = new();
    public List<TorrentFileInfo> Files { get; set; } = new();
    public string Comment { get; set; } = string.Empty;
    public string CreatedBy { get; set; } = string.Empty;
    public DateTime? CreationDate { get; set; }
    public bool IsPrivate { get; set; }
}
