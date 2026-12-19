using System;
using System.Collections.Generic;
using System.Linq;

namespace RuSkraping.RUSKTorrent;

/// <summary>
/// Manages all pieces for a torrent download.
/// Tracks progress, verifies hashes, and coordinates piece requests.
/// Supports piece reservation for safe multi-peer parallel downloading.
/// </summary>
public class PieceManager
{
    public List<Piece> Pieces { get; }
    public long TotalSize { get; }
    public int PieceLength { get; }
    public bool IsComplete => CompletedPiecesCount == Pieces.Count;
    
    private readonly object _lock = new object();
    private readonly BitField _havePieces;
    private readonly HashSet<int> _reservedPieces = new();

    public PieceManager(TorrentMetadata metadata)
    {
        PieceLength = metadata.PieceLength;
        TotalSize = metadata.TotalSize;
        Pieces = new List<Piece>();
        var pieceHashes = metadata.GetPieceHashes();
        _havePieces = new BitField(pieceHashes.Count);

        // Create piece objects
        for (int i = 0; i < pieceHashes.Count; i++)
        {
            long pieceLength = CalculatePieceLength(i, metadata, pieceHashes.Count);
            Pieces.Add(new Piece(i, pieceLength, pieceHashes[i]));
        }
    }

    private long CalculatePieceLength(int pieceIndex, TorrentMetadata metadata, int totalPieces)
    {
        // Last piece might be smaller
        if (pieceIndex == totalPieces - 1)
        {
            long remainder = metadata.TotalSize % metadata.PieceLength;
            return remainder == 0 ? metadata.PieceLength : remainder;
        }
        return metadata.PieceLength;
    }

    /// <summary>
    /// Reserves the next available piece that the peer has and we need.
    /// The piece is locked so no other peer worker will try to download it.
    /// Returns null if no suitable piece is available.
    /// </summary>
    public Piece? ReservePiece(BitField peerBitfield, IReadOnlyList<BitField>? swarm = null)
    {
        lock (_lock)
        {
            return PickRarest(peerBitfield, swarm, unreservedOnly: true, reserve: true);
        }
    }

    /// <summary>
    /// Releases a previously reserved piece back to the pool (e.g. on failure).
    /// </summary>
    public void ReleasePiece(int pieceIndex)
    {
        lock (_lock)
        {
            _reservedPieces.Remove(pieceIndex);
        }
    }

    /// <summary>
    /// Returns true if the peer has any piece we still need and that is not reserved.
    /// </summary>
    public bool HasAnyUnreservedPiece(BitField peerBitfield)
    {
        lock (_lock)
        {
            for (int i = 0; i < Pieces.Count; i++)
            {
                if (peerBitfield.HasPiece(i) 
                    && !_havePieces.HasPiece(i) 
                    && !_reservedPieces.Contains(i)
                    && !Pieces[i].IsVerified)
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Gets the next piece to download from available pieces (legacy, non-reserving).
    /// </summary>
    public Piece? GetNextPieceToDownload(BitField peerBitfield)
    {
        lock (_lock)
        {
            for (int i = 0; i < Pieces.Count; i++)
            {
                if (peerBitfield.HasPiece(i) && !_havePieces.HasPiece(i) && !Pieces[i].IsComplete)
                {
                    return Pieces[i];
                }
            }
            return null;
        }
    }

    /// <summary>
    /// Gets a specific piece by index.
    /// </summary>
    public Piece? GetPiece(int index)
    {
        lock (_lock)
        {
            return index >= 0 && index < Pieces.Count ? Pieces[index] : null;
        }
    }

    /// <summary>
    /// Marks a piece as verified and complete. Also removes any reservation.
    /// </summary>
    public void MarkPieceComplete(int pieceIndex)
    {
        lock (_lock)
        {
            if (pieceIndex >= 0 && pieceIndex < Pieces.Count)
            {
                _havePieces.SetPiece(pieceIndex);
                _reservedPieces.Remove(pieceIndex);
            }
        }
    }

    /// <summary>
    /// Number of verified/completed pieces.
    /// </summary>
    public int CompletedPiecesCount
    {
        get { lock (_lock) { return _havePieces.CountSetBits(); } }
    }

    /// <summary>
    /// Number of currently reserved (in-progress) pieces.
    /// </summary>
    public int ReservedPiecesCount
    {
        get { lock (_lock) { return _reservedPieces.Count; } }
    }

    /// <summary>
    /// Gets the overall download progress percentage.
    /// </summary>
    public double GetProgress()
    {
        lock (_lock)
        {
            if (Pieces.Count == 0) return 0;
            return (double)_havePieces.CountSetBits() / Pieces.Count * 100.0;
        }
    }

    /// <summary>
    /// Gets the total number of bytes downloaded (verified pieces only).
    /// </summary>
    public long GetDownloadedBytes()
    {
        lock (_lock)
        {
            long total = 0;
            for (int i = 0; i < Pieces.Count; i++)
            {
                if (_havePieces.HasPiece(i))
                    total += Pieces[i].Length;
            }
            return total;
        }
    }

    /// <summary>
    /// Gets our bitfield representing pieces we have.
    /// </summary>
    public BitField GetBitField()
    {
        lock (_lock)
        {
            return _havePieces.Clone();
        }
    }

    // ═══════════════════════════════════════════════════════
    //  ENDGAME MODE
    // ═══════════════════════════════════════════════════════

    /// <summary>
    /// Endgame threshold: activate when remaining pieces are ≤ 1% of total (minimum 1).
    /// </summary>
    private int EndgameThreshold => Math.Max(1, Pieces.Count / 100);

    /// <summary>
    /// Returns true when endgame mode should be active.
    /// Endgame activates when the number of remaining (not completed) pieces ≤ 1% of total.
    /// </summary>
    public bool IsEndgameMode
    {
        get
        {
            lock (_lock)
            {
                int remaining = Pieces.Count - _havePieces.CountSetBits();
                return remaining > 0 && remaining <= EndgameThreshold;
            }
        }
    }

    /// <summary>
    /// Number of pieces still not completed.
    /// </summary>
    public int RemainingPiecesCount
    {
        get { lock (_lock) { return Pieces.Count - _havePieces.CountSetBits(); } }
    }

    /// <summary>
    /// Gets all incomplete pieces (for endgame mode — all peers should request all of these).
    /// Ignores reservations since endgame broadcasts to everyone.
    /// </summary>
    public List<Piece> GetEndgamePieces()
    {
        lock (_lock)
        {
            var result = new List<Piece>();
            for (int i = 0; i < Pieces.Count; i++)
            {
                if (!_havePieces.HasPiece(i) && !Pieces[i].IsVerified)
                    result.Add(Pieces[i]);
            }
            return result;
        }
    }

    /// <summary>
    /// In endgame mode, reserve a piece even if it's already reserved by another worker.
    /// Returns null only if the peer has no incomplete pieces at all.
    /// </summary>
    public Piece? ReservePieceEndgame(BitField peerBitfield, IReadOnlyList<BitField>? swarm = null)
    {
        lock (_lock)
        {
            var unreserved = PickRarest(peerBitfield, swarm, unreservedOnly: true, reserve: true);
            if (unreserved != null)
                return unreserved;
            return PickRarest(peerBitfield, swarm, unreservedOnly: false, reserve: false);
        }
    }

    /// <summary>
    /// Picks the rarest piece this peer can offer. A half-downloaded piece wins over a fresh one
    /// so it can be finished and shared. Ties fall to the lower piece index.
    /// </summary>
    private Piece? PickRarest(BitField peerBitfield, IReadOnlyList<BitField>? swarm, bool unreservedOnly, bool reserve)
    {
        int bestIndex = -1;
        int bestScore = int.MaxValue;
        for (int i = 0; i < Pieces.Count; i++)
        {
            if (!peerBitfield.HasPiece(i) || _havePieces.HasPiece(i) || Pieces[i].IsVerified)
                continue;
            if (unreservedOnly && _reservedPieces.Contains(i))
                continue;

            int rarity = 0;
            if (swarm != null)
            {
                foreach (var bits in swarm)
                {
                    if (bits.HasPiece(i))
                        rarity++;
                }
            }
            else
            {
                rarity = i;
            }

            bool partial = Pieces[i].Blocks.Any(b => b.IsReceived);
            int score = partial ? rarity - 10_000 : rarity;
            if (score < bestScore)
            {
                bestScore = score;
                bestIndex = i;
            }
        }

        if (bestIndex < 0)
            return null;
        if (reserve)
            _reservedPieces.Add(bestIndex);
        return Pieces[bestIndex];
    }
}

/// <summary>
/// Represents a bitfield indicating which pieces are available.
/// Used in the BitTorrent protocol to communicate piece availability.
/// </summary>
public class BitField
{
    private readonly byte[] _data;
    public int Length { get; }

    public BitField(int pieceCount)
    {
        Length = pieceCount;
        _data = new byte[(pieceCount + 7) / 8]; // Round up to nearest byte
    }

    public BitField(byte[] data, int pieceCount)
    {
        _data = (byte[])data.Clone();
        Length = pieceCount;
    }

    public bool HasPiece(int index)
    {
        if (index < 0 || index >= Length)
            return false;

        int byteIndex = index / 8;
        int bitIndex = 7 - (index % 8); // MSB first
        return (_data[byteIndex] & (1 << bitIndex)) != 0;
    }

    public void SetPiece(int index)
    {
        if (index < 0 || index >= Length)
            return;

        int byteIndex = index / 8;
        int bitIndex = 7 - (index % 8);
        _data[byteIndex] |= (byte)(1 << bitIndex);
    }

    public void ClearPiece(int index)
    {
        if (index < 0 || index >= Length)
            return;

        int byteIndex = index / 8;
        int bitIndex = 7 - (index % 8);
        _data[byteIndex] &= (byte)~(1 << bitIndex);
    }

    public byte[] ToBytes()
    {
        return (byte[])_data.Clone();
    }

    public BitField Clone()
    {
        return new BitField(_data, Length);
    }

    public int CountSetBits()
    {
        int count = 0;
        for (int i = 0; i < Length; i++)
        {
            if (HasPiece(i))
                count++;
        }
        return count;
    }
}
