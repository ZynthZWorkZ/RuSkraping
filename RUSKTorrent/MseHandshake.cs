using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RuSkraping.RUSKTorrent;

/// <summary>
/// Message Stream Encryption (MSE / PE), the Diffie-Hellman plus RC4 handshake
/// BitTorrent clients use so the info-hash is not visible on the wire.
/// </summary>
public static class MseHandshake
{
    private static readonly byte[] PrimeBytes =
    {
        0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xC9, 0x0F, 0xDA, 0xA2,
        0x21, 0x68, 0xC2, 0x34, 0xC4, 0xC6, 0x62, 0x8B, 0x80, 0xDC, 0x1C, 0xD1,
        0x29, 0x02, 0x4E, 0x08, 0x8A, 0x67, 0xCC, 0x74, 0x02, 0x0B, 0xBE, 0xA6,
        0x3B, 0x13, 0x9B, 0x22, 0x51, 0x4A, 0x08, 0x79, 0x8E, 0x34, 0x04, 0xDD,
        0xEF, 0x95, 0x19, 0xB3, 0xCD, 0x3A, 0x43, 0x1B, 0x30, 0x2B, 0x0A, 0x6D,
        0xF2, 0x5F, 0x14, 0x37, 0x4F, 0xE1, 0x35, 0x6D, 0x6D, 0x51, 0xC2, 0x45,
        0xE4, 0x85, 0xB5, 0x76, 0x62, 0x5E, 0x7E, 0xC6, 0xF4, 0x4C, 0x42, 0xE9,
        0xA6, 0x3A, 0x36, 0x21, 0x00, 0x00, 0x00, 0x00, 0x00, 0x09, 0x05, 0x63
    };

    private static readonly BigInteger Prime = new(PrimeBytes, isUnsigned: true, isBigEndian: true);
    private static readonly BigInteger Generator = new(2);

    public static async Task<Stream> WrapOutgoingAsync(Stream stream, byte[] infoHash, byte[] initialPayload, CancellationToken ct)
    {
        var secretExp = RandomExponent();
        byte[] ya = To96(BigInteger.ModPow(Generator, secretExp, Prime));
        await stream.WriteAsync(ya, ct);

        byte[] yb = await ReadExact(stream, 96, ct);
        byte[] shared = To96(BigInteger.ModPow(new BigInteger(yb, isUnsigned: true, isBigEndian: true), secretExp, Prime));

        byte[] req1 = Hash("req1", shared);
        byte[] mixed = Xor(Hash("req2", infoHash), Hash("req3", shared));
        await stream.WriteAsync(req1, ct);
        await stream.WriteAsync(mixed, ct);

        var outgoing = new Rc4(Hash("keyA", shared, infoHash));
        outgoing.Discard(1024);

        int padLen = Random.Shared.Next(0, 33);
        var plain = new byte[8 + 4 + 2 + padLen + 2 + initialPayload.Length];
        // VC is eight zero bytes
        WriteInt(plain, 8, 0x3); // plaintext or RC4
        plain[12] = (byte)(padLen >> 8);
        plain[13] = (byte)padLen;
        int iaAt = 14 + padLen;
        plain[iaAt] = (byte)(initialPayload.Length >> 8);
        plain[iaAt + 1] = (byte)initialPayload.Length;
        Buffer.BlockCopy(initialPayload, 0, plain, iaAt + 2, initialPayload.Length);
        outgoing.Crypt(plain);
        await stream.WriteAsync(plain, ct);

        var incoming = new Rc4(Hash("keyB", shared, infoHash));
        incoming.Discard(1024);
        await ReadPeerCryptoHeader(stream, incoming, ct);
        return new CipherStream(stream, incoming, outgoing);
    }

    /// <summary>
    /// Completes an incoming MSE handshake. <paramref name="initialPayload"/> is the
    /// bytes the peer attached, usually its BitTorrent handshake.
    /// </summary>
    public static async Task<(Stream Stream, byte[] InfoHash, byte[] InitialPayload)?> AcceptAsync(
        Stream stream, byte firstByte, IReadOnlyList<byte[]> infoHashes, CancellationToken ct)
    {
        if (infoHashes.Count == 0)
            return null;

        byte[] ya = new byte[96];
        ya[0] = firstByte;
        await ReadExactInto(stream, ya, 1, 95, ct);

        var secretExp = RandomExponent();
        byte[] yb = To96(BigInteger.ModPow(Generator, secretExp, Prime));
        await stream.WriteAsync(yb, ct);
        byte[] shared = To96(BigInteger.ModPow(new BigInteger(ya, isUnsigned: true, isBigEndian: true), secretExp, Prime));

        byte[] expectedReq1 = Hash("req1", shared);
        if (!await SyncTo(stream, expectedReq1, 96, ct))
            return null;

        byte[] mixed = await ReadExact(stream, 20, ct);
        byte[] req3 = Hash("req3", shared);
        byte[] req2 = Xor(mixed, req3);

        byte[]? infoHash = null;
        foreach (var candidate in infoHashes)
        {
            if (candidate.Length == 20 && FixedEquals(req2, Hash("req2", candidate)))
            {
                infoHash = candidate;
                break;
            }
        }
        if (infoHash == null)
            return null;

        var incoming = new Rc4(Hash("keyA", shared, infoHash));
        incoming.Discard(1024);
        byte[]? ia = await ReadInitiatorPayload(stream, incoming, ct);
        if (ia == null)
            return null;

        var outgoing = new Rc4(Hash("keyB", shared, infoHash));
        outgoing.Discard(1024);
        var reply = new byte[8 + 4 + 2];
        WriteInt(reply, 8, 0x2); // select RC4
        outgoing.Crypt(reply);
        await stream.WriteAsync(reply, ct);

        return (new CipherStream(stream, incoming, outgoing), infoHash, ia);
    }

    private static async Task ReadPeerCryptoHeader(Stream stream, Rc4 incoming, CancellationToken ct)
    {
        // VC (8 zeros) sits after a pad of at most 512 bytes.
        var window = new byte[8];
        int matched = 0;
        for (int i = 0; i < 520 && matched < 8; i++)
        {
            byte[] one = await ReadExact(stream, 1, ct);
            incoming.Crypt(one);
            if (one[0] == 0)
            {
                window[matched++] = 0;
            }
            else
            {
                matched = 0;
            }
        }
        if (matched < 8)
            throw new InvalidDataException("MSE sync failed");

        byte[] select = await ReadExact(stream, 4, ct);
        incoming.Crypt(select);
        byte[] padLenBytes = await ReadExact(stream, 2, ct);
        incoming.Crypt(padLenBytes);
        int padLen = (padLenBytes[0] << 8) | padLenBytes[1];
        if (padLen > 512)
            throw new InvalidDataException("MSE pad too long");
        if (padLen > 0)
        {
            byte[] pad = await ReadExact(stream, padLen, ct);
            incoming.Crypt(pad);
        }
    }

    private static async Task<byte[]?> ReadInitiatorPayload(Stream stream, Rc4 incoming, CancellationToken ct)
    {
        var window = new byte[8];
        int matched = 0;
        for (int i = 0; i < 520 && matched < 8; i++)
        {
            byte[] one = await ReadExact(stream, 1, ct);
            incoming.Crypt(one);
            if (one[0] == 0)
                window[matched++] = 0;
            else
                matched = 0;
        }
        if (matched < 8)
            return null;

        byte[] provide = await ReadExact(stream, 4, ct);
        incoming.Crypt(provide);
        int offered = (provide[0] << 24) | (provide[1] << 16) | (provide[2] << 8) | provide[3];
        if ((offered & 0x2) == 0)
            return null;

        byte[] padLenBytes = await ReadExact(stream, 2, ct);
        incoming.Crypt(padLenBytes);
        int padLen = (padLenBytes[0] << 8) | padLenBytes[1];
        if (padLen > 512)
            return null;
        if (padLen > 0)
        {
            byte[] pad = await ReadExact(stream, padLen, ct);
            incoming.Crypt(pad);
        }

        byte[] iaLenBytes = await ReadExact(stream, 2, ct);
        incoming.Crypt(iaLenBytes);
        int iaLen = (iaLenBytes[0] << 8) | iaLenBytes[1];
        if (iaLen > 65535)
            return null;
        if (iaLen == 0)
            return Array.Empty<byte>();
        byte[] ia = await ReadExact(stream, iaLen, ct);
        incoming.Crypt(ia);
        return ia;
    }

    private static async Task<bool> SyncTo(Stream stream, byte[] needle, int maxExtra, CancellationToken ct)
    {
        var buffer = new byte[needle.Length];
        int filled = 0;
        int seen = 0;
        while (seen < needle.Length + maxExtra)
        {
            byte[] one = await ReadExact(stream, 1, ct);
            seen++;
            if (filled < buffer.Length)
            {
                buffer[filled++] = one[0];
            }
            else
            {
                Buffer.BlockCopy(buffer, 1, buffer, 0, buffer.Length - 1);
                buffer[^1] = one[0];
            }
            if (filled == needle.Length && FixedEquals(buffer, needle))
                return true;
        }
        return false;
    }

    private static BigInteger RandomExponent()
    {
        byte[] bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        bytes[0] &= 0x7F;
        if (bytes[^1] == 0)
            bytes[^1] = 1;
        return new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
    }

    private static byte[] To96(BigInteger value)
    {
        byte[] raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (raw.Length == 96)
            return raw;
        var padded = new byte[96];
        if (raw.Length > 96)
            Buffer.BlockCopy(raw, raw.Length - 96, padded, 0, 96);
        else
            Buffer.BlockCopy(raw, 0, padded, 96 - raw.Length, raw.Length);
        return padded;
    }

    private static byte[] Hash(string prefix, params byte[][] parts)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha.AppendData(Encoding.ASCII.GetBytes(prefix));
        foreach (var part in parts)
            sha.AppendData(part);
        return sha.GetHashAndReset();
    }

    private static byte[] Xor(byte[] a, byte[] b)
    {
        var result = new byte[a.Length];
        for (int i = 0; i < a.Length; i++)
            result[i] = (byte)(a[i] ^ b[i]);
        return result;
    }

    private static bool FixedEquals(byte[] a, byte[] b)
    {
        if (a.Length != b.Length)
            return false;
        int diff = 0;
        for (int i = 0; i < a.Length; i++)
            diff |= a[i] ^ b[i];
        return diff == 0;
    }

    private static void WriteInt(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static async Task<byte[]> ReadExact(Stream stream, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        await ReadExactInto(stream, buffer, 0, count, ct);
        return buffer;
    }

    private static async Task ReadExactInto(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        int readTotal = 0;
        while (readTotal < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset + readTotal, count - readTotal), ct);
            if (n == 0)
                throw new EndOfStreamException("Peer closed during MSE handshake");
            readTotal += n;
        }
    }

    private sealed class Rc4
    {
        private readonly byte[] _s = new byte[256];
        private int _i;
        private int _j;

        public Rc4(byte[] key)
        {
            for (int i = 0; i < 256; i++)
                _s[i] = (byte)i;
            int j = 0;
            for (int i = 0; i < 256; i++)
            {
                j = (j + _s[i] + key[i % key.Length]) & 255;
                (_s[i], _s[j]) = (_s[j], _s[i]);
            }
        }

        public void Discard(int count)
        {
            var junk = new byte[count];
            Crypt(junk);
        }

        public void Crypt(byte[] data) => Crypt(data, 0, data.Length);

        public void Crypt(byte[] data, int offset, int count)
        {
            for (int n = 0; n < count; n++)
            {
                _i = (_i + 1) & 255;
                _j = (_j + _s[_i]) & 255;
                (_s[_i], _s[_j]) = (_s[_j], _s[_i]);
                data[offset + n] ^= _s[(_s[_i] + _s[_j]) & 255];
            }
        }
    }

    private sealed class CipherStream : Stream
    {
        private readonly Stream _inner;
        private readonly Rc4 _incoming;
        private readonly Rc4 _outgoing;
        private readonly object _readLock = new();
        private readonly object _writeLock = new();

        public CipherStream(Stream inner, Rc4 incoming, Rc4 outgoing)
        {
            _inner = inner;
            _incoming = incoming;
            _outgoing = outgoing;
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

        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            int n = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
            if (n > 0)
            {
                lock (_readLock)
                    _incoming.Crypt(buffer, offset, n);
            }
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = await _inner.ReadAsync(buffer, cancellationToken);
            if (n > 0)
            {
                var copy = buffer.Slice(0, n).ToArray();
                lock (_readLock)
                    _incoming.Crypt(copy);
                copy.CopyTo(buffer.Span);
            }
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var copy = new byte[count];
            Buffer.BlockCopy(buffer, offset, copy, 0, count);
            lock (_writeLock)
                _outgoing.Crypt(copy);
            await _inner.WriteAsync(copy, cancellationToken);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var copy = buffer.ToArray();
            lock (_writeLock)
                _outgoing.Crypt(copy);
            await _inner.WriteAsync(copy, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
