package us.thisness.beampixel

import java.security.SecureRandom
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * BeamLink v2 Wire Protocol (1:1 compatible with macOS BeamLinkEngine.swift & Windows BeamLinkCrypto.cs):
 *   UDP :18422, every datagram AES-256-GCM sealed under the shared pairing key (link_key)
 *   24-byte header (cleartext, authenticated as GCM associated data):
 *     [0..3]   Magic   "BLNK" (0x42, 0x4C, 0x4E, 0x4B)
 *     [4]      Version = 2
 *     [5]      Flags   = 1 (Pixel Direct UDP -> host pixelRing; 0 = desktop peer ring)
 *     [6..7]   Frames  (u16 LE, 192 frames = 4.0 ms @ 48 kHz)
 *     [8..19]  Nonce   sender id (8 random bytes per stream start) + counter (u32 LE)
 *     [20..23] Time    (u32 LE, sender clock in Unix seconds; receivers allow ±300 s)
 *   [24..]     Ciphertext of interleaved stereo int16 LE PCM at 48 kHz (frames * 4 bytes = 768 bytes)
 *   [last 16]  GCM tag
 *   key = HMAC-SHA256(key = UTF-8(link_key trimmed), message = "BeamLink v2 AES-256-GCM")
 */
object BeamLinkUdpPacket {
    const val AUDIO_PORT = 18422
    const val SAMPLE_RATE = 48000
    const val PACKET_FRAMES = 192
    const val HEADER_BYTES = 24
    const val TAG_BYTES = 16
    const val PAYLOAD_BYTES = PACKET_FRAMES * 4 // 768 bytes
    const val TOTAL_BYTES = HEADER_BYTES + PAYLOAD_BYTES + TAG_BYTES // 808 bytes
    const val VERSION: Byte = 2
    const val FLAG_PIXEL_DIRECT: Byte = 1
    const val MIN_KEY_CHARS = 16
    const val MAX_CLOCK_SKEW_SECONDS = 300L

    private const val NONCE_OFFSET = 8
    private const val NONCE_BYTES = 12
    private const val TIME_OFFSET = 20
    private val KEY_LABEL = "BeamLink v2 AES-256-GCM".toByteArray(Charsets.UTF_8)

    data class ParsedHeader(
        val version: Int,
        val flags: Int,
        val frames: Int,
        val senderId: Long,
        val counter: Long,
        val unixSeconds: Long
    )

    /** AES-256 key for a pairing key, or null when it is missing or shorter than [MIN_KEY_CHARS]. */
    fun deriveKey(linkKey: String?): ByteArray? {
        val trimmed = linkKey?.trim().orEmpty()
        if (trimmed.length < MIN_KEY_CHARS) return null
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(trimmed.toByteArray(Charsets.UTF_8), "HmacSHA256"))
        return mac.doFinal(KEY_LABEL)
    }

    fun writeHeader(
        dst: ByteArray,
        frames: Int = PACKET_FRAMES,
        senderId: Long,
        counter: Int,
        unixSeconds: Long,
        flags: Byte = FLAG_PIXEL_DIRECT
    ) {
        require(dst.size >= HEADER_BYTES) { "Buffer too small for BLNK header" }
        dst[0] = 0x42 // 'B'
        dst[1] = 0x4C // 'L'
        dst[2] = 0x4E // 'N'
        dst[3] = 0x4B // 'K'
        dst[4] = VERSION
        dst[5] = flags
        writeLe(dst, 6, frames.toLong(), 2)
        writeLe(dst, NONCE_OFFSET, senderId, 8)
        writeLe(dst, NONCE_OFFSET + 8, counter.toLong(), 4)
        writeLe(dst, TIME_OFFSET, unixSeconds, 4)
    }

    fun parseHeader(packet: ByteArray, length: Int = packet.size): ParsedHeader? {
        if (length < HEADER_BYTES) return null
        if (packet[0] != 0x42.toByte() || packet[1] != 0x4C.toByte() ||
            packet[2] != 0x4E.toByte() || packet[3] != 0x4B.toByte()
        ) {
            return null
        }
        return ParsedHeader(
            version = packet[4].toInt() and 0xFF,
            flags = packet[5].toInt() and 0xFF,
            frames = readLe(packet, 6, 2).toInt(),
            senderId = readLe(packet, NONCE_OFFSET, 8),
            counter = readLe(packet, NONCE_OFFSET + 8, 4),
            unixSeconds = readLe(packet, TIME_OFFSET, 4)
        )
    }

    /**
     * Seals PCM for one sending stream. Each instance draws a random sender id and never reuses a
     * (sender id, counter) nonce. Not thread-safe: one instance per sending thread.
     */
    class Sealer(key: ByteArray, private val random: SecureRandom = SecureRandom()) {
        private val keySpec = SecretKeySpec(key, "AES")
        private val cipher: Cipher = Cipher.getInstance("AES/GCM/NoPadding")
        private var senderId: Long = random.nextLong()
        private var counter: Long = 0

        /**
         * Writes the header and the sealed [payloadLength] bytes of [pcm] (from [pcmOffset]) into [dst];
         * returns the datagram length (HEADER_BYTES + payloadLength + TAG_BYTES).
         */
        fun seal(
            pcm: ByteArray,
            pcmOffset: Int,
            payloadLength: Int,
            dst: ByteArray,
            frames: Int = PACKET_FRAMES,
            flags: Byte = FLAG_PIXEL_DIRECT,
            unixSeconds: Long = System.currentTimeMillis() / 1000L
        ): Int {
            require(dst.size >= HEADER_BYTES + payloadLength + TAG_BYTES) { "Buffer too small for sealed BLNK packet" }
            if (counter > 0xFFFFFFFFL) {
                senderId = random.nextLong()
                counter = 0
            }
            writeHeader(dst, frames, senderId, counter.toInt(), unixSeconds, flags)
            counter++
            cipher.init(Cipher.ENCRYPT_MODE, keySpec, GCMParameterSpec(TAG_BYTES * 8, dst, NONCE_OFFSET, NONCE_BYTES))
            cipher.updateAAD(dst, 0, HEADER_BYTES)
            return HEADER_BYTES + cipher.doFinal(pcm, pcmOffset, payloadLength, dst, HEADER_BYTES)
        }
    }

    /**
     * Authenticates and decrypts a v2 audio datagram (the desktop receivers' check, used by tests).
     * Returns the plaintext, or null for a wrong magic/version, a timestamp outside ±300 s of
     * [nowUnixSeconds] or a failed tag.
     */
    fun open(key: ByteArray, packet: ByteArray, length: Int, nowUnixSeconds: Long): ByteArray? {
        if (length < HEADER_BYTES + TAG_BYTES) return null
        val hdr = parseHeader(packet, length) ?: return null
        if (hdr.version != VERSION.toInt()) return null
        if (kotlin.math.abs(nowUnixSeconds - hdr.unixSeconds) > MAX_CLOCK_SKEW_SECONDS) return null
        return try {
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(
                Cipher.DECRYPT_MODE,
                SecretKeySpec(key, "AES"),
                GCMParameterSpec(TAG_BYTES * 8, packet, NONCE_OFFSET, NONCE_BYTES)
            )
            cipher.updateAAD(packet, 0, HEADER_BYTES)
            cipher.doFinal(packet, HEADER_BYTES, length - HEADER_BYTES)
        } catch (_: Exception) {
            null
        }
    }

    fun hasAudioActivity(pcmLeBytes: ByteArray, offset: Int, length: Int, threshold: Int = 8): Boolean {
        var i = offset
        val end = offset + length - 1
        while (i < end) {
            val lo = pcmLeBytes[i].toInt() and 0xFF
            val hi = pcmLeBytes[i + 1].toInt()
            val sample = (hi shl 8) or lo
            if (sample > threshold || sample < -threshold) return true
            i += 2
        }
        return false
    }

    private fun writeLe(dst: ByteArray, offset: Int, value: Long, bytes: Int) {
        for (i in 0 until bytes) {
            dst[offset + i] = ((value ushr (8 * i)) and 0xFF).toByte()
        }
    }

    private fun readLe(src: ByteArray, offset: Int, bytes: Int): Long {
        var v = 0L
        for (i in 0 until bytes) {
            v = v or ((src[offset + i].toLong() and 0xFFL) shl (8 * i))
        }
        return v
    }
}
