package us.thisness.beampixel

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class BeamLinkUdpPacketTest {

    private val pairingKey = "example-beamlink-pairing-key"

    // Known-answer values produced by the Windows implementation (BeamLinkCrypto.cs) for
    // link_key "example-beamlink-pairing-key": sender id 0x0807060504030201, counter 5,
    // time 1764200000, flags 1, 2 frames, PCM 01 00 02 00 FF 7F 00 80.
    private val expectedKeyHex = "36B296F190CA1CFAF6B779FA2E6649FF2DE974358C80DEBE5CAC3989D9B8ACFF"
    private val windowsDatagramHex =
        "424C4E4B02010200010203040506070805000000408E2769DE83500B384AA742E59C1AED9B5138DE108918780450465E"

    private fun hex(s: String): ByteArray =
        ByteArray(s.length / 2) { i -> s.substring(i * 2, i * 2 + 2).toInt(16).toByte() }

    @Test
    fun keyDerivationMatchesDesktops() {
        assertArrayEquals(hex(expectedKeyHex), BeamLinkUdpPacket.deriveKey(pairingKey))
        assertArrayEquals(hex(expectedKeyHex), BeamLinkUdpPacket.deriveKey("  $pairingKey\n"))
        assertNull(BeamLinkUdpPacket.deriveKey("too-short"))
        assertNull(BeamLinkUdpPacket.deriveKey(""))
        assertNull(BeamLinkUdpPacket.deriveKey(null))
    }

    @Test
    fun opensDatagramSealedByWindows() {
        val key = BeamLinkUdpPacket.deriveKey(pairingKey)!!
        val packet = hex(windowsDatagramHex)
        val hdr = BeamLinkUdpPacket.parseHeader(packet)
        assertNotNull(hdr)
        assertEquals(2, hdr!!.version)
        assertEquals(1, hdr.flags)
        assertEquals(2, hdr.frames)
        assertEquals(0x0807060504030201L, hdr.senderId)
        assertEquals(5L, hdr.counter)
        assertEquals(1764200000L, hdr.unixSeconds)
        val plain = BeamLinkUdpPacket.open(key, packet, packet.size, 1764200000L)
        assertArrayEquals(byteArrayOf(1, 0, 2, 0, 0xFF.toByte(), 0x7F, 0x00, 0x80.toByte()), plain)
    }

    @Test
    fun sealedPacketMatchesBeamLinkV2Layout() {
        val key = BeamLinkUdpPacket.deriveKey(pairingKey)!!
        val pcm = ByteArray(BeamLinkUdpPacket.PAYLOAD_BYTES) { it.toByte() }
        val out = ByteArray(BeamLinkUdpPacket.TOTAL_BYTES)
        val sealer = BeamLinkUdpPacket.Sealer(key)
        val n = sealer.seal(pcm, 0, pcm.size, out, unixSeconds = 1764200000L)
        assertEquals(808, n)
        assertEquals(BeamLinkUdpPacket.TOTAL_BYTES, n)

        // Magic "BLNK", version 2, flags 1 (Pixel Direct UDP), frames 192 LE
        assertEquals('B'.code.toByte(), out[0])
        assertEquals('L'.code.toByte(), out[1])
        assertEquals('N'.code.toByte(), out[2])
        assertEquals('K'.code.toByte(), out[3])
        assertEquals(2.toByte(), out[4])
        assertEquals(1.toByte(), out[5])
        assertEquals(0xC0.toByte(), out[6])
        assertEquals(0x00.toByte(), out[7])
        // Time 1764200000 = 0x6927_8E40 LE
        assertEquals(0x40.toByte(), out[20])
        assertEquals(0x8E.toByte(), out[21])
        assertEquals(0x27.toByte(), out[22])
        assertEquals(0x69.toByte(), out[23])

        val hdr = BeamLinkUdpPacket.parseHeader(out)!!
        assertEquals(0L, hdr.counter)
        assertFalse("PCM must not travel in clear", out.copyOfRange(24, 24 + pcm.size).contentEquals(pcm))
        assertArrayEquals(pcm, BeamLinkUdpPacket.open(key, out, n, 1764200000L))

        // The next packet uses the next counter and the same sender id.
        val out2 = ByteArray(BeamLinkUdpPacket.TOTAL_BYTES)
        sealer.seal(pcm, 0, pcm.size, out2, unixSeconds = 1764200000L)
        val hdr2 = BeamLinkUdpPacket.parseHeader(out2)!!
        assertEquals(1L, hdr2.counter)
        assertEquals(hdr.senderId, hdr2.senderId)
    }

    @Test
    fun rejectsTamperingWrongKeyAndStaleTime() {
        val key = BeamLinkUdpPacket.deriveKey(pairingKey)!!
        val packet = hex(windowsDatagramHex)
        val now = 1764200000L

        val flipped = packet.copyOf().also { it[30] = (it[30].toInt() xor 1).toByte() }
        assertNull(BeamLinkUdpPacket.open(key, flipped, flipped.size, now))
        val flagsChanged = packet.copyOf().also { it[5] = 0 }
        assertNull(BeamLinkUdpPacket.open(key, flagsChanged, flagsChanged.size, now))
        val otherKey = BeamLinkUdpPacket.deriveKey("another-pairing-key-000")!!
        assertNull(BeamLinkUdpPacket.open(otherKey, packet, packet.size, now))
        assertNull(BeamLinkUdpPacket.open(key, packet, packet.size, now + 301))
        assertNull(BeamLinkUdpPacket.open(key, packet, packet.size, now - 301))
        assertNull(BeamLinkUdpPacket.open(key, packet, 20, now))
    }

    @Test
    fun rejectsInvalidMagicOrShortBuffer() {
        assertNull(BeamLinkUdpPacket.parseHeader(ByteArray(8)))
        assertNull(BeamLinkUdpPacket.parseHeader("NOPE0123456789ABCDEFGHIJ".toByteArray()))
    }

    @Test
    fun detectsAudioActivityAndSilenceGate() {
        val silent = ByteArray(768)
        assertFalse(BeamLinkUdpPacket.hasAudioActivity(silent, 0, silent.size))

        val noisy = ByteArray(768)
        // Put sample = -500 (0xFE0C LE -> 0x0C, 0xFE)
        noisy[20] = 0x0C.toByte()
        noisy[21] = 0xFE.toByte()
        assertTrue(BeamLinkUdpPacket.hasAudioActivity(noisy, 0, noisy.size))
    }
}
