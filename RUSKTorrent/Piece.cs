using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace RuSkraping.RUSKTorrent;

/// <summary>
/// Represents a single piece in a torrent.
/// A piece is divided into blocks (typically 16KB each).
/// </summary>
public class Piece
{
    public int Index { get; }
    public long Length { get; }
    public byte[] Hash { get; }
    public List<Block> Blocks { get; }
    public bool IsComplete => Blocks.All(b => b.IsReceived);
    public bool HasAnyReceived => Blocks.Any(b => b.IsReceived);
    public bool IsVerified { get; private set; }

    /// <summary>
    /// Atomic flag: set to 1 by the first worker that completes and verifies this piece.
    /// Prevents duplicate writes in endgame mode where multiple peers download the same piece.
    /// </summary>
    private int _writtenToDisk; // 0 = not written, 1 = written (atomic via Interlocked)
    
    private readonly object _lock = new object();

    public Piece(int index, long length, byte[] hash, int blockSize = 16384)
    {
        Index = index;
        Length = length;
        Hash = hash;
        Blocks = new List<Block>();
        
        // Divide piece into blocks
        long offset = 0;
        while (offset < length)
        {
            int currentBlockSize = (int)Math.Min(blockSize, length - offset);
            Blocks.Add(new Block(offset, currentBlockSize));
            offset += currentBlockSize;
        }
    }

    /// <summary>
    /// Gets the next block that needs to be requested.
    /// </summary>
    public Block? GetNextBlockToRequest()
    {
        lock (_lock)
        {
            return Blocks.FirstOrDefault(b => !b.IsReceived && !b.IsRequested);
        }
    }

    /// <summary>
    /// Marks a block as requested.
    /// </summary>
    public void MarkBlockRequested(int blockOffset)
    {
        lock (_lock)
        {
            var block = Blocks.FirstOrDefault(b => b.Offset == blockOffset);
            if (block != null)
            {
                block.IsRequested = true;
                block.RequestedAt = DateTime.UtcNow;
            }
        }
    }

    /// <summary>
    /// Stores received block data.
    /// </summary>
    public bool ReceiveBlock(int blockOffset, byte[] data)
    {
        lock (_lock)
        {
            var block = Blocks.FirstOrDefault(b => b.Offset == blockOffset);
            if (block == null || block.Length != data.Length)
                return false;

            block.Data = data;
            block.IsReceived = true;
            block.ReceivedAt = DateTime.UtcNow;
            return true;
        }
    }

    /// <summary>
    /// Gets all piece data by concatenating all blocks.
    /// Returns null if any block data has been freed (endgame race condition).
    /// </summary>
    public byte[]? GetPieceData()
    {
        lock (_lock)
        {
            if (!IsComplete)
                throw new InvalidOperationException("Piece is not complete");

            byte[] pieceData = new byte[Length];
            foreach (var block in Blocks)
            {
                if (block.Data == null)
                    return null; // Block data already freed by another worker
                Array.Copy(block.Data, 0, pieceData, block.Offset, block.Length);
            }
            return pieceData;
        }
    }

    /// <summary>
    /// Verifies the piece hash using SHA-1.
    /// </summary>
    public bool Verify()
    {
        lock (_lock)
        {
            if (!IsComplete)
                return false;

            // If already verified, don't re-verify (saves CPU + avoids null block data)
            if (IsVerified)
                return true;

            byte[]? pieceData = GetPieceData();
            if (pieceData == null)
                return false; // Block data freed by another worker (endgame race)

            using var sha1 = System.Security.Cryptography.SHA1.Create();
            byte[] computedHash = sha1.ComputeHash(pieceData);

            IsVerified = computedHash.SequenceEqual(Hash);
            return IsVerified;
        }
    }

    /// <summary>
    /// Hashes bytes already on disk. A match marks the piece verified and claimed,
    /// so it will not be downloaded or written again.
    /// </summary>
    public bool AcceptIfHashMatches(byte[] data)
    {
        if (data.LongLength != Length)
            return false;

        lock (_lock)
        {
            if (IsVerified)
                return true;

            using var sha1 = System.Security.Cryptography.SHA1.Create();
            byte[] computedHash = sha1.ComputeHash(data);
            if (!computedHash.AsSpan().SequenceEqual(Hash))
                return false;

            IsVerified = true;
            Interlocked.Exchange(ref _writtenToDisk, 1);
            return true;
        }
    }

    /// <summary>
    /// Atomically claims the right to write this piece to disk.
    /// Returns true for EXACTLY ONE caller; all others get false.
    /// Used in endgame mode to prevent multiple workers writing the same piece.
    /// </summary>
    public bool TryClaimForWrite()
    {
        return Interlocked.CompareExchange(ref _writtenToDisk, 1, 0) == 0;
    }

    /// <summary>
    /// Resets all blocks to unreceived state (for retry).
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            foreach (var block in Blocks)
            {
                block.Reset();
            }
            IsVerified = false;
            Interlocked.Exchange(ref _writtenToDisk, 0);
        }
    }

    /// <summary>
    /// Frees block data memory after the piece has been written to disk.
    /// Keeps the block metadata intact but releases the byte arrays.
    /// </summary>
    public void FreeBlockData()
    {
        lock (_lock)
        {
            foreach (var block in Blocks)
            {
                block.Data = null;
            }
        }
    }

    public int GetReceivedBlockCount()
    {
        lock (_lock)
        {
            return Blocks.Count(b => b.IsReceived);
        }
    }

    public double GetProgress()
    {
        lock (_lock)
        {
            if (Blocks.Count == 0) return 0;
            return (double)GetReceivedBlockCount() / Blocks.Count * 100.0;
        }
    }
}

/// <summary>
/// Represents a single block within a piece.
/// Standard block size is 16KB (16384 bytes).
/// </summary>
public class Block
{
    public long Offset { get; }
    public int Length { get; }
    public byte[]? Data { get; set; }
    public bool IsReceived { get; set; }
    public bool IsRequested { get; set; }
    public DateTime? RequestedAt { get; set; }
    public DateTime? ReceivedAt { get; set; }

    public Block(long offset, int length)
    {
        Offset = offset;
        Length = length;
    }

    public void Reset()
    {
        Data = null;
        IsReceived = false;
        IsRequested = false;
        RequestedAt = null;
        ReceivedAt = null;
    }

    public bool IsTimedOut(TimeSpan timeout)
    {
        return IsRequested && !IsReceived && 
               RequestedAt.HasValue && 
               (DateTime.UtcNow - RequestedAt.Value) > timeout;
    }
}
