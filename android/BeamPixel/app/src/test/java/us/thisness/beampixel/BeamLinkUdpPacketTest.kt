package us.thisness.beampixel

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class BeamLinkUdpPacketTest {

    @Test
    fun headerMatchesBeamLinkV1LittleEndianSpec() {
        val buf = ByteArray(BeamLinkUdpPacket.TOTAL_BYTES)
        BeamLinkUdpPacket.writeHeader(
            dst = buf,
            frames = 192,
            seq = 0x01020304,
            sampleRate = 48000,
            flags = BeamLinkUdpPacket.FLAG_PIXEL_DIRECT
        )

        // Magic "BLNK"
        assertEquals('B'.code.toByte(), buf[0])
        assertEquals('L'.code.toByte(), buf[1])
        assertEquals('N'.code.toByte(), buf[2])
        assertEquals('K'.code.toByte(), buf[3])
        // Version = 1, Flags = 1 (Pixel Direct UDP)
        assertEquals(1.toByte(), buf[4])
        assertEquals(1.toByte(), buf[5])
        // Frames = 192 LE (0xC0, 0x00)
        assertEquals(0xC0.toByte(), buf[6])
        assertEquals(0x00.toByte(), buf[7])
        // Seq LE
        assertEquals(0x04.toByte(), buf[8])
        assertEquals(0x03.toByte(), buf[9])
        assertEquals(0x02.toByte(), buf[10])
        assertEquals(0x01.toByte(), buf[11])
        // Sample rate 48000 = 0x0000BB80 LE
        assertEquals(0x80.toByte(), buf[12])
        assertEquals(0xBB.toByte(), buf[13])
        assertEquals(0x00.toByte(), buf[14])
        assertEquals(0x00.toByte(), buf[15])

        val parsed = BeamLinkUdpPacket.parseHeader(buf)
        assertNotNull(parsed)
        assertEquals(1, parsed!!.version)
        assertEquals(1, parsed.flags)
        assertEquals(192, parsed.frames)
        assertEquals(0x01020304L, parsed.seq)
        assertEquals(48000, parsed.sampleRate)
    }

    @Test
    fun rejectsInvalidMagicOrShortBuffer() {
        assertNull(BeamLinkUdpPacket.parseHeader(ByteArray(8)))
        assertNull(BeamLinkUdpPacket.parseHeader("NOPE0123456789AB".toByteArray()))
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
