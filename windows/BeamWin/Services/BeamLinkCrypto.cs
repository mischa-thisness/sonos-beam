using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BeamWin.Services;

// BeamLink wire protocol v2: every UDP datagram on :18422 (audio) and :18423 (control) is
// encrypted and authenticated with AES-256-GCM under a key derived from the shared pairing key
// (config "link_key", the same string on both desktops and in BeamPixel). Byte-for-byte the
// same as BeamLinkEngine.swift (BeamLinkCrypto) and BeamPixel's BeamLinkUdpPacket.kt:
//
//   0..3    magic    "BLNK" audio (:18422) | "BLNC" control (:18423)
//   4       version  2
//   5       flags    audio: 0 desktop peer, 1 Android Direct UDP; control: 0
//   6..7    frames   u16 LE, PCM frames in the payload (control: 0)
//   8..19   nonce    sender id (8 random bytes, new each time a sender starts) + counter u32 LE
//   20..23  time     u32 LE, sender clock in Unix seconds
//   24..    payload  AES-256-GCM ciphertext (audio: frames * 4 bytes int16 LE stereo 48 kHz;
//                    control: UTF-8 JSON)
//   last 16 tag      GCM tag; bytes 0..23 are the associated data
//
//   key = HMAC-SHA256(key: UTF-8(link_key trimmed), message: "BeamLink v2 AES-256-GCM")
//
// Receivers drop anything that fails the tag, is more than MaxClockSkewSeconds away from their
// own clock, or replays a counter already seen (64-packet sliding window per stream).

internal static class BeamLinkWire
{
    public const byte Version = 2;
    public const int HeaderBytes = 24;
    public const int NonceOffset = 8;
    public const int NonceBytes = 12;
    public const int TimeOffset = 20;
    public const int TagBytes = 16;
    public const int Overhead = HeaderBytes + TagBytes;
    public const int MinKeyChars = 16;
    public const int MaxClockSkewSeconds = 300;

    public static ReadOnlySpan<byte> AudioMagic => "BLNK"u8;
    public static ReadOnlySpan<byte> ControlMagic => "BLNC"u8;
    private static ReadOnlySpan<byte> KeyLabel => "BeamLink v2 AES-256-GCM"u8;

    /// <summary>AES-256 key for a pairing key, or null when it is missing or shorter than MinKeyChars.</summary>
    public static byte[]? DeriveKey(string? linkKey)
    {
        string trimmed = (linkKey ?? "").Trim();
        if (trimmed.Length < MinKeyChars) return null;
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(trimmed), KeyLabel);
    }

    public static long NowUnixSeconds() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}

internal readonly record struct BeamLinkHeader(byte Flags, ushort Frames, ulong SenderId, uint Counter, uint UnixSeconds, int PayloadLength);

/// <summary>Nonce source of one sending socket: random sender id plus a counter that never repeats.</summary>
internal sealed class BeamLinkSender
{
    private readonly object _lock = new();
    private ulong _senderId;
    private uint _counter;

    public BeamLinkSender() => _senderId = NewId();

    private static ulong NewId() => BinaryPrimitives.ReadUInt64LittleEndian(RandomNumberGenerator.GetBytes(8));

    public void NextNonce(Span<byte> nonce)
    {
        lock (_lock)
        {
            if (_counter == uint.MaxValue)
            {
                _senderId = NewId();
                _counter = 0;
            }
            BinaryPrimitives.WriteUInt64LittleEndian(nonce, _senderId);
            BinaryPrimitives.WriteUInt32LittleEndian(nonce[8..], _counter++);
        }
    }

    /// <summary>
    /// True when <paramref name="senderId"/> is this sender's own id. Both directions share one key, so
    /// receivers drop such datagrams: they are this computer's own packets reflected back by a spoofer.
    /// </summary>
    public bool IsOwnId(ulong senderId)
    {
        lock (_lock) return senderId == _senderId;
    }
}

/// <summary>Seals and opens BeamLink v2 datagrams. Thread-safe.</summary>
internal sealed class BeamLinkCodec : IDisposable
{
    private readonly AesGcm _aes;
    private readonly object _lock = new();

    public BeamLinkCodec(byte[] key)
    {
        _aes = new AesGcm(key, BeamLinkWire.TagBytes);
    }

    /// <summary>Writes a sealed datagram into dst and returns its length.</summary>
    public int Seal(ReadOnlySpan<byte> magic, byte flags, ushort frames, BeamLinkSender sender,
        ReadOnlySpan<byte> plaintext, Span<byte> dst, long unixSeconds)
    {
        int total = BeamLinkWire.Overhead + plaintext.Length;
        if (dst.Length < total) throw new ArgumentException("buffer too small", nameof(dst));
        magic.CopyTo(dst);
        dst[4] = BeamLinkWire.Version;
        dst[5] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(6, 2), frames);
        sender.NextNonce(dst.Slice(BeamLinkWire.NonceOffset, BeamLinkWire.NonceBytes));
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(BeamLinkWire.TimeOffset, 4), (uint)unixSeconds);
        lock (_lock)
        {
            _aes.Encrypt(
                dst.Slice(BeamLinkWire.NonceOffset, BeamLinkWire.NonceBytes),
                plaintext,
                dst.Slice(BeamLinkWire.HeaderBytes, plaintext.Length),
                dst.Slice(BeamLinkWire.HeaderBytes + plaintext.Length, BeamLinkWire.TagBytes),
                dst[..BeamLinkWire.HeaderBytes]);
        }
        return total;
    }

    public byte[] SealControl(BeamLinkSender sender, ReadOnlySpan<byte> json, long unixSeconds)
    {
        var dst = new byte[BeamLinkWire.Overhead + json.Length];
        Seal(BeamLinkWire.ControlMagic, 0, 0, sender, json, dst, unixSeconds);
        return dst;
    }

    /// <summary>
    /// Authenticates and decrypts a datagram into plaintextDst. False for a wrong magic or version,
    /// a stale or future timestamp, or a failed tag; nothing is written to plaintextDst then.
    /// </summary>
    public bool TryOpen(ReadOnlySpan<byte> magic, ReadOnlySpan<byte> datagram, Span<byte> plaintextDst,
        long nowUnixSeconds, out BeamLinkHeader header)
    {
        header = default;
        if (datagram.Length < BeamLinkWire.Overhead) return false;
        if (!datagram[..4].SequenceEqual(magic) || datagram[4] != BeamLinkWire.Version) return false;
        uint ts = BinaryPrimitives.ReadUInt32LittleEndian(datagram.Slice(BeamLinkWire.TimeOffset, 4));
        if (Math.Abs(nowUnixSeconds - ts) > BeamLinkWire.MaxClockSkewSeconds) return false;
        int len = datagram.Length - BeamLinkWire.Overhead;
        if (plaintextDst.Length < len) return false;
        try
        {
            lock (_lock)
            {
                _aes.Decrypt(
                    datagram.Slice(BeamLinkWire.NonceOffset, BeamLinkWire.NonceBytes),
                    datagram.Slice(BeamLinkWire.HeaderBytes, len),
                    datagram.Slice(BeamLinkWire.HeaderBytes + len, BeamLinkWire.TagBytes),
                    plaintextDst[..len],
                    datagram[..BeamLinkWire.HeaderBytes]);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or ObjectDisposedException)
        {
            return false;
        }
        header = new BeamLinkHeader(
            datagram[5],
            BinaryPrimitives.ReadUInt16LittleEndian(datagram.Slice(6, 2)),
            BinaryPrimitives.ReadUInt64LittleEndian(datagram.Slice(BeamLinkWire.NonceOffset, 8)),
            BinaryPrimitives.ReadUInt32LittleEndian(datagram.Slice(BeamLinkWire.NonceOffset + 8, 4)),
            ts,
            len);
        return true;
    }

    public void Dispose() => _aes.Dispose();
}

/// <summary>
/// Replay filter for one authenticated stream (peer audio, phone audio or control). Within one
/// sender id it keeps a 64-counter sliding window; a different sender id (the sender restarted)
/// is accepted only if its timestamp is newer than anything seen from the current one, or the
/// current one has been silent longer than the clock-skew window, so old sessions cannot be replayed.
/// Not thread-safe: each receive loop owns its windows.
/// </summary>
internal sealed class BeamLinkReplayWindow
{
    private bool _has;
    private ulong _senderId;
    private uint _highest;
    private ulong _seen; // bit i set: counter (_highest - i) was accepted
    private uint _lastTs;
    private long _lastAcceptLocal;

    public bool Accept(in BeamLinkHeader h, long nowUnixSeconds)
    {
        if (!_has || h.SenderId != _senderId)
        {
            if (_has && h.UnixSeconds <= _lastTs && nowUnixSeconds - _lastAcceptLocal <= BeamLinkWire.MaxClockSkewSeconds)
                return false;
            _has = true;
            _senderId = h.SenderId;
            _highest = h.Counter;
            _seen = 1;
            _lastTs = h.UnixSeconds;
            _lastAcceptLocal = nowUnixSeconds;
            return true;
        }

        if (h.Counter > _highest)
        {
            uint shift = h.Counter - _highest;
            _seen = shift >= 64 ? 1UL : (_seen << (int)shift) | 1UL;
            _highest = h.Counter;
        }
        else
        {
            uint back = _highest - h.Counter;
            if (back >= 64) return false;
            ulong bit = 1UL << (int)back;
            if ((_seen & bit) != 0) return false;
            _seen |= bit;
        }
        if (h.UnixSeconds > _lastTs) _lastTs = h.UnixSeconds;
        _lastAcceptLocal = nowUnixSeconds;
        return true;
    }
}
