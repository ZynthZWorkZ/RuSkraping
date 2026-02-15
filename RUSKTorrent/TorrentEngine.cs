using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    private int _listenPort = 6881;
    private bool _disposed;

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
            _listenPort = await _peerListener.StartAsync(6881);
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
                
                lock (context.PeerLock)
                {
                    peer.MessageReceived += (s, msg) => OnPeerMessageReceived(context, peer, msg);
                    context.Peers.Add(peer);
                    context.IncomingPeerSignal.Release(); // Signal the download loop
                }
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
    /// Add a torrent from a .torrent file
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
    /// Start downloading a torrent
    /// </summary>
    public async Task StartTorrentAsync(TorrentDownload torrent)
    {
        if (!_activeTorrents.Contains(torrent))
            throw new InvalidOperationException("Torrent not found in engine");

        if (_torrentContexts.ContainsKey(torrent.InfoHash))
            return; // Already started

        torrent.State = TorrentState.Downloading;
        TorrentUpdated?.Invoke(this, torrent);

        var metadata = torrent.Metadata;
        if (metadata == null)
        {
            torrent.State = TorrentState.Error;
            TorrentUpdated?.Invoke(this, torrent);
            return;
        }

        // Create download context
        var context = new TorrentContext
        {
            Torrent = torrent,
            Metadata = metadata,
            PieceManager = new PieceManager(metadata),
            DiskManager = new DiskManager(torrent.SavePath, metadata),
            TrackerClient = new TrackerClient(metadata, _peerId, _listenPort),
            CancellationTokenSource = new CancellationTokenSource()
        };

        lock (_torrentContexts)
        {
            _torrentContexts[torrent.InfoHash] = context;
        }

        // Start download in background — fully observed
        _ = DownloadTorrentSafeAsync(context);

        await Task.CompletedTask;
    }

    /// <summary>
    /// Safe wrapper — catches everything so the task never faults unobserved.
    /// </summary>
    private async Task DownloadTorrentSafeAsync(TorrentContext context)
    {
        try
        {
            await Task.Run(() => DownloadTorrentAsync(context));
        }
        catch (Exception ex)
        {
            // Already handled inside DownloadTorrentAsync, but just in case
            if (ex is not OperationCanceledException)
                ErrorLogger.LogMessage($"[TorrentEngine] Unhandled download error for {context.Torrent.Name}: {ex.Message}", "ERROR");
        }
    }

    /// <summary>
    /// Pause a torrent
    /// </summary>
    public Task PauseTorrentAsync(TorrentDownload torrent)
    {
        if (!_activeTorrents.Contains(torrent))
            throw new InvalidOperationException("Torrent not found in engine");

        if (_torrentContexts.TryGetValue(torrent.InfoHash, out var context))
        {
            context.CancellationTokenSource?.Cancel();
            lock (_torrentContexts)
            {
                _torrentContexts.Remove(torrent.InfoHash);
            }
        }

        torrent.State = TorrentState.Paused;
        TorrentUpdated?.Invoke(this, torrent);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stop a torrent
    /// </summary>
    public Task StopTorrentAsync(TorrentDownload torrent)
    {
        if (!_activeTorrents.Contains(torrent))
            throw new InvalidOperationException("Torrent not found in engine");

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

        torrent.State = TorrentState.Stopped;
        TorrentUpdated?.Invoke(this, torrent);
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
        // Add public trackers as fallback if the torrent has limited trackers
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

            // Step 1: Announce to trackers
            ErrorLogger.LogMessage($"[TorrentEngine] Announcing to all trackers...", "INFO");
            
            var trackerResponse = await context.TrackerClient!.AnnounceAsync(
                torrent.Uploaded,
                torrent.Downloaded,
                torrent.TotalSize - torrent.Downloaded,
                TrackerEvent.Started
            );

            ErrorLogger.LogMessage($"[TorrentEngine] Found {trackerResponse.Peers.Count} unique peers from all trackers", "INFO");

            // Step 2: Try connecting to peers (outgoing) - connects to ALL reachable peers
            int connectedCount = await TryConnectToPeersAsync(context, trackerResponse.Peers, ct);

            // Step 3: If no outgoing connections worked, wait for incoming + re-announce
            if (connectedCount == 0)
            {
                ErrorLogger.LogMessage($"[TorrentEngine] No outgoing connections succeeded. Waiting for incoming peers + re-announcing...", "INFO");
                bool foundPeer = await WaitForPeerWithReAnnounce(context, ct);
                if (!foundPeer || ct.IsCancellationRequested)
                {
                    ErrorLogger.LogMessage($"[TorrentEngine] Could not find any connectable peers after all attempts.", "ERROR");
                    torrent.State = TorrentState.Error;
                    TorrentUpdated?.Invoke(this, torrent);
                    return;
                }
            }

            // Step 4: Start re-announce loop in background — fully observed
            _ = ReAnnounceLoopSafeAsync(context, ct);

            // Step 5: Download pieces using multi-peer pipelining!
            await DownloadPiecesAsync(context, ct);

            // Download complete!
            if (context.PieceManager.IsComplete)
            {
                ErrorLogger.LogMessage($"[TorrentEngine] ✓ Download complete! {torrent.Name}", "INFO");
                torrent.State = TorrentState.Seeding;
                torrent.Progress = 100.0;
                TorrentUpdated?.Invoke(this, torrent);
                
                try
                {
                    await context.TrackerClient!.AnnounceAsync(
                        torrent.Uploaded, torrent.Downloaded, 0, TrackerEvent.Completed);
                }
                catch { /* Non-fatal */ }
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

                ErrorLogger.LogMessage(
                    $"[TorrentEngine] ⚡ {torrent.Progress:F1}% | " +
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
            // 1. Reserve a piece for this peer
            var piece = context.PieceManager.ReservePiece(
                peer.PeerBitfield ?? new BitField(0));

            if (piece == null)
            {
                // No unreserved pieces that this peer has — wait and re-check
                await Task.Delay(500, ct);
                continue;
            }

            bool success = false;
            try
            {
                // 2. Pipeline all block requests for this piece
                success = await DownloadPiecePipelinedAsync(peer, piece, ct);
            }
            catch (Exception ex) when (
                ex is InvalidOperationException
                || ex is IOException
                || ex is SocketException)
            {
                // Peer died during download — expected
                success = false;
            }

            if (!success)
            {
                piece.Reset();
                context.PieceManager.ReleasePiece(piece.Index);
                if (!peer.IsConnected || peer.PeerChoking)
                    break; // Peer died or choked — exit worker
                continue;  // Pick another piece
            }

            // 3. Verify SHA-1 hash
            if (piece.Verify())
            {
                byte[] data = piece.GetPieceData();
                await context.DiskManager!.WritePieceAsync(piece.Index, data);
                context.PieceManager.MarkPieceComplete(piece.Index);
                piecesFromThisPeer++;

                // Free block memory now that piece is written to disk
                piece.FreeBlockData();
            }
            else
            {
                ErrorLogger.LogMessage(
                    $"[Worker {tag}] Piece {piece.Index} FAILED hash check, releasing", "WARN");
                piece.Reset();
                context.PieceManager.ReleasePiece(piece.Index);
            }
        }

        ErrorLogger.LogMessage(
            $"[Worker {tag}] ■ Stopped (downloaded {piecesFromThisPeer} pieces, " +
            $"connected={peer.IsConnected}, choking={peer.PeerChoking})", "INFO");
    }

    /// <summary>
    /// Downloads all blocks for a single piece using aggressive pipelining.
    /// Keeps up to PIPELINE_DEPTH requests in-flight at all times, refilling
    /// the pipeline as responses arrive. Uses batch sending for efficiency.
    /// </summary>
    private async Task<bool> DownloadPiecePipelinedAsync(
        PeerConnection peer, Piece piece, CancellationToken ct)
    {
        var startTime = DateTime.UtcNow;

        while (!piece.IsComplete && peer.IsConnected && !peer.PeerChoking && !ct.IsCancellationRequested)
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

            // Fill the pipeline up to PIPELINE_DEPTH
            int slotsAvailable = PIPELINE_DEPTH - inFlight;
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
                    // Send all requests in a single TCP write
                    await peer.SendRequestBatchAsync(batch);
                }
            }

            // Brief wait to avoid busy-spinning
            if (!piece.IsComplete)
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
                var peer = new PeerConnection(
                    peerInfo.IP, peerInfo.Port,
                    context.Metadata!.GetInfoHashBytes(), _peerId);

                try
                {
                    bool connected = await peer.ConnectAsync(8000);
                    if (connected)
                    {
                        lock (context.PeerLock)
                        {
                            context.Peers.Add(peer);
                            peer.MessageReceived += (s, msg) => OnPeerMessageReceived(context, peer, msg);
                        }
                        Interlocked.Increment(ref successCount);
                        return;
                    }
                    peer.Dispose();
                    Interlocked.Increment(ref failCount);
                }
                catch
                {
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
        const int waitBetweenAnnouncesSeconds = 30;

        for (int attempt = 0; attempt < maxRetries && !ct.IsCancellationRequested; attempt++)
        {
            ErrorLogger.LogMessage($"[TorrentEngine] Waiting for incoming peers (attempt {attempt + 1}/{maxRetries})...", "INFO");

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
        while (!ct.IsCancellationRequested && !context.PieceManager!.IsComplete)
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
                    {
                        await SendInterestedToAllPeers(context);
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                ErrorLogger.LogMessage($"[TorrentEngine] Re-announce error: {ex.Message}", "WARN");
            }
        }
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
    //  PEER MESSAGE HANDLER
    // ═══════════════════════════════════════════════════════════

    private void OnPeerMessageReceived(TorrentContext context, PeerConnection peer, PeerMessage message)
    {
        if (message is PieceMessage pieceMsg)
        {
            var piece = context.PieceManager!.GetPiece(pieceMsg.Index);
            piece?.ReceiveBlock(pieceMsg.Begin, pieceMsg.Block);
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

        // Stop listener
        try { _peerListener?.Dispose(); } catch { }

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
    public object PeerLock { get; } = new object();
    public SemaphoreSlim IncomingPeerSignal { get; } = new SemaphoreSlim(0);
    public CancellationTokenSource? CancellationTokenSource { get; set; }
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
