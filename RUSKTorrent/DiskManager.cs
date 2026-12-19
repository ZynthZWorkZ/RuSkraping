using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace RuSkraping.RUSKTorrent;

/// <summary>
/// Handles all disk I/O operations for torrent downloads.
/// Writes pieces to disk and reads them back as needed.
/// Thread-safe: uses async-friendly locking and retry logic
/// to handle temporary file locks from Windows Defender, indexer, etc.
/// </summary>
public class DiskManager : IDisposable
{
    private readonly string _downloadPath;
    private readonly TorrentMetadata _metadata;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _readLock = new(1, 1);

    // Retry settings for file I/O (handles transient locks from AV / indexer)
    private const int MAX_RETRIES = 5;
    private const int INITIAL_RETRY_DELAY_MS = 50;

    public DiskManager(string downloadPath, TorrentMetadata metadata)
    {
        _downloadPath = downloadPath;
        _metadata = metadata;
        
        // Create download directory if it doesn't exist
        Directory.CreateDirectory(_downloadPath);
    }

    /// <summary>
    /// Writes a complete piece to disk.
    /// Uses async-friendly locking and retry logic for robustness.
    /// </summary>
    public async Task WritePieceAsync(int pieceIndex, byte[] pieceData)
    {
        await _writeLock.WaitAsync();
        try
        {
            long pieceOffset = (long)pieceIndex * _metadata.PieceLength;
            await WritePieceToFilesWithRetryAsync(pieceOffset, pieceData);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Writes piece data across potentially multiple files, with retry on transient IO errors.
    /// </summary>
    private async Task WritePieceToFilesWithRetryAsync(long pieceOffset, byte[] pieceData)
    {
        foreach (var file in _metadata.Files)
        {
            // Check if this file contains part of this piece
            if (pieceOffset < file.Offset + file.Length && pieceOffset + pieceData.Length > file.Offset)
            {
                // Calculate where in the file to write
                long fileWriteOffset = Math.Max(0, pieceOffset - file.Offset);
                long pieceReadOffset = Math.Max(0, file.Offset - pieceOffset);
                long bytesToWrite = Math.Min(
                    file.Length - fileWriteOffset,
                    pieceData.Length - pieceReadOffset
                );

                if (bytesToWrite > 0)
                {
                    string filePath = Path.Combine(_downloadPath, file.Path);
                    
                    // Create directory structure for the file
                    string? directory = Path.GetDirectoryName(filePath);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    // Retry loop to handle transient file locks (AV, Windows indexer, etc.)
                    await WriteWithRetryAsync(filePath, fileWriteOffset, pieceData, (int)pieceReadOffset, (int)bytesToWrite);
                }
            }
        }
    }

    /// <summary>
    /// Writes data to a file at a specific offset, with retry logic for transient IO errors.
    /// Uses FileShare.ReadWrite to allow concurrent access from other processes.
    /// </summary>
    private static async Task WriteWithRetryAsync(
        string filePath, long fileOffset, byte[] data, int dataOffset, int count)
    {
        int retryDelay = INITIAL_RETRY_DELAY_MS;

        for (int attempt = 1; attempt <= MAX_RETRIES; attempt++)
        {
            try
            {
                using var fileStream = new FileStream(
                    filePath,
                    FileMode.OpenOrCreate,
                    FileAccess.Write,
                    FileShare.ReadWrite  // Allow concurrent access — prevents "file in use" from AV/indexer
                );

                fileStream.Seek(fileOffset, SeekOrigin.Begin);
                fileStream.Write(data, dataOffset, count);
                fileStream.Flush();
                return; // Success
            }
            catch (IOException) when (attempt < MAX_RETRIES)
            {
                // Transient file lock — wait and retry with exponential backoff
                ErrorLogger.LogMessage(
                    $"[DiskManager] File write attempt {attempt}/{MAX_RETRIES} failed for {Path.GetFileName(filePath)}, retrying in {retryDelay}ms...", "WARN");
                await Task.Delay(retryDelay);
                retryDelay *= 2; // Exponential backoff: 50 → 100 → 200 → 400ms
            }
            // Last attempt: let the exception propagate
        }
    }

    /// <summary>
    /// Reads a piece only when every byte of it is already in the save folder.
    /// Returns null when a file is missing or shorter than this piece needs.
    /// </summary>
    public byte[]? TryReadCompletePiece(int pieceIndex)
    {
        _readLock.Wait();
        try
        {
            long pieceLength = CalculatePieceLength(pieceIndex);
            if (pieceLength <= 0 || pieceLength > int.MaxValue)
                return null;

            long pieceOffset = (long)pieceIndex * _metadata.PieceLength;
            byte[] buffer = new byte[pieceLength];
            long covered = 0;

            foreach (var file in _metadata.Files)
            {
                long pieceEnd = pieceOffset + pieceLength;
                long fileEnd = file.Offset + file.Length;
                if (pieceOffset >= fileEnd || pieceEnd <= file.Offset)
                    continue;

                long fileReadOffset = Math.Max(0, pieceOffset - file.Offset);
                long pieceWriteOffset = Math.Max(0, file.Offset - pieceOffset);
                long bytesToRead = Math.Min(file.Length - fileReadOffset, pieceLength - pieceWriteOffset);
                if (bytesToRead <= 0)
                    continue;

                string filePath = Path.Combine(_downloadPath, file.Path);
                if (!File.Exists(filePath))
                    return null;

                var info = new FileInfo(filePath);
                if (info.Length < fileReadOffset + bytesToRead)
                    return null;

                using var fileStream = new FileStream(
                    filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                fileStream.Seek(fileReadOffset, SeekOrigin.Begin);

                int read = 0;
                int need = (int)bytesToRead;
                int dest = (int)pieceWriteOffset;
                while (read < need)
                {
                    int n = fileStream.Read(buffer, dest + read, need - read);
                    if (n <= 0)
                        return null;
                    read += n;
                }

                covered += bytesToRead;
            }

            return covered == pieceLength ? buffer : null;
        }
        finally
        {
            _readLock.Release();
        }
    }

    /// <summary>
    /// Reads a piece from disk (for verification or seeding).
    /// </summary>
    public async Task<byte[]> ReadPieceAsync(int pieceIndex)
    {
        await _readLock.WaitAsync();
        try
        {
            long pieceLength = CalculatePieceLength(pieceIndex);
            byte[] pieceData = new byte[pieceLength];
            long pieceOffset = (long)pieceIndex * _metadata.PieceLength;

            ReadPieceFromFiles(pieceOffset, pieceData);
            return pieceData;
        }
        finally
        {
            _readLock.Release();
        }
    }

    private void ReadPieceFromFiles(long pieceOffset, byte[] buffer)
    {
        foreach (var file in _metadata.Files)
        {
            if (pieceOffset < file.Offset + file.Length && pieceOffset + buffer.Length > file.Offset)
            {
                long fileReadOffset = Math.Max(0, pieceOffset - file.Offset);
                long pieceWriteOffset = Math.Max(0, file.Offset - pieceOffset);
                long bytesToRead = Math.Min(
                    file.Length - fileReadOffset,
                    buffer.Length - pieceWriteOffset
                );

                if (bytesToRead > 0)
                {
                    string filePath = Path.Combine(_downloadPath, file.Path);
                    
                    if (File.Exists(filePath))
                    {
                        using var fileStream = new FileStream(
                            filePath,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.ReadWrite  // Allow concurrent writes while reading
                        );

                        fileStream.Seek(fileReadOffset, SeekOrigin.Begin);
                        fileStream.Read(buffer, (int)pieceWriteOffset, (int)bytesToRead);
                    }
                }
            }
        }
    }

    private long CalculatePieceLength(int pieceIndex)
    {
        if (pieceIndex == _metadata.PieceCount - 1)
        {
            long remainder = _metadata.TotalSize % _metadata.PieceLength;
            return remainder == 0 ? _metadata.PieceLength : remainder;
        }
        return _metadata.PieceLength;
    }

    /// <summary>
    /// Checks if all files exist and have the correct size.
    /// </summary>
    public bool VerifyFiles()
    {
        foreach (var file in _metadata.Files)
        {
            string filePath = Path.Combine(_downloadPath, file.Path);
            if (!File.Exists(filePath))
                return false;

            var fileInfo = new FileInfo(filePath);
            if (fileInfo.Length != file.Length)
                return false;
        }
        return true;
    }

    public void Dispose()
    {
        _writeLock.Dispose();
        _readLock.Dispose();
        GC.SuppressFinalize(this);
    }
}
