package us.thisness.beampixel

/**
 * BeamLink v1 Wire Protocol (1:1 compatible with macOS BeamLinkEngine.swift & Windows BeamLinkEngine.cs):
 *   UDP :18422
 *   16-byte header:
 *     [0..3]   Magic "BLNK" (0x42, 0x4C, 0x4E, 0x4B)
 *     [4]      Version = 1
 *     [5]      Flags   = 1 (Pixel Direct UDP -> host pixelRing; 0 = desktop peer ring)
 *     [6..7]   Frames  (u16 LE, 192 frames = 4.0 ms @ 48 kHz)
 *     [8..11]  Seq     (u32 LE)
 *     [12..15] Rate    (u32 LE, 48000)
 *   [16..]     Interleaved stereo int16 LE PCM (frames * 4 bytes = 768 bytes)
 */
object BeamLinkUdpPacket {
    const val AUDIO_PORT = 18422
    const val SAMPLE_RATE = 48000
    const val PACKET_FRAMES = 192
    const val HEADER_BYTES = 16
    const val PAYLOAD_BYTES = PACKET_FRAMES * 4 // 768 bytes
    const val TOTAL_BYTES = HEADER_BYTES + PAYLOAD_BYTES // 784 bytes
    const val VERSION: Byte = 1
    const val FLAG_PIXEL_DIRECT: Byte = 1

    data class ParsedHeader(
        val version: Int,
        val flags: Int,
        val frames: Int,
        val seq: Long,
        val sampleRate: Int
    )

    fun writeHeader(
        dst: ByteArray,
        frames: Int = PACKET_FRAMES,
        seq: Int,
        sampleRate: Int = SAMPLE_RATE,
        flags: Byte = FLAG_PIXEL_DIRECT
    ) {
        require(dst.size >= HEADER_BYTES) { "Buffer too small for BLNK header" }
        dst[0] = 0x42 // 'B'
        dst[1] = 0x4C // 'L'
        dst[2] = 0x4E // 'N'
        dst[3] = 0x4B // 'K'
        dst[4] = VERSION
        dst[5] = flags

        dst[6] = (frames and 0xFF).toByte()
        dst[7] = ((frames ushr 8) and 0xFF).toByte()

        dst[8] = (seq and 0xFF).toByte()
        dst[9] = ((seq ushr 8) and 0xFF).toByte()
        dst[10] = ((seq ushr 16) and 0xFF).toByte()
        dst[11] = ((seq ushr 24) and 0xFF).toByte()

        dst[12] = (sampleRate and 0xFF).toByte()
        dst[13] = ((sampleRate ushr 8) and 0xFF).toByte()
        dst[14] = ((sampleRate ushr 16) and 0xFF).toByte()
        dst[15] = ((sampleRate ushr 24) and 0xFF).toByte()
    }

    fun parseHeader(packet: ByteArray, length: Int = packet.size): ParsedHeader? {
        if (length < HEADER_BYTES) return null
        if (packet[0] != 0x42.toByte() || packet[1] != 0x4C.toByte() ||
            packet[2] != 0x4E.toByte() || packet[3] != 0x4B.toByte()
        ) {
            return null
        }
        val ver = packet[4].toInt() and 0xFF
        val flags = packet[5].toInt() and 0xFF
        val frames = (packet[6].toInt() and 0xFF) or ((packet[7].toInt() and 0xFF) shl 8)
        val seq = (packet[8].toLong() and 0xFFL) or
            ((packet[9].toLong() and 0xFFL) shl 8) or
            ((packet[10].toLong() and 0xFFL) shl 16) or
            ((packet[11].toLong() and 0xFFL) shl 24)
        val sr = (packet[12].toInt() and 0xFF) or
            ((packet[13].toInt() and 0xFF) shl 8) or
            ((packet[14].toInt() and 0xFF) shl 16) or
            ((packet[15].toInt() and 0xFF) shl 24)
        return ParsedHeader(ver, flags, frames, seq, sr)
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
}
