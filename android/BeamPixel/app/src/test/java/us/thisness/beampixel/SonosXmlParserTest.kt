package us.thisness.beampixel

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class SonosXmlParserTest {

    @Test
    fun parsesZpStatusTags() {
        val xml = """
            <ZPSupportInfo><ZPInfo>
                <ZoneName>beam</ZoneName>
                <LocalUID>RINCON_000E58A1B2C301400</LocalUID>
                <SoftwareVersion>98.0-82170</SoftwareVersion>
                <HTAudioInCode>2</HTAudioInCode>
            </ZPInfo></ZPSupportInfo>
        """.trimIndent()

        assertEquals("beam", SonosXmlParser.xmlTag("ZoneName", xml))
        assertEquals("RINCON_000E58A1B2C301400", SonosXmlParser.xmlTag("LocalUID", xml))
        assertEquals("Stereo PCM 2.0", SonosXmlParser.decodeHTAudioIn(SonosXmlParser.xmlTag("HTAudioInCode", xml)!!.toInt()))
        assertNull(SonosXmlParser.xmlTag("MissingTag", xml))
        assertTrue(SonosXmlParser.isZonePlayerStatus(xml))
    }

    @Test
    fun onlineNeedsAZonePlayerStatusDocument() {
        assertFalse(SonosXmlParser.isZonePlayerStatus(null))
        assertFalse(SonosXmlParser.isZonePlayerStatus(""))
        assertFalse(SonosXmlParser.isZonePlayerStatus("<html><body>router login</body></html>"))
        assertTrue(SonosXmlParser.isZonePlayerStatus("<?xml version=\"1.0\"?><zpsupportinfo/>"))
    }

    @Test
    fun matchesCrossPlatformEqPresets() {
        assertEquals("flat", SonosPresets.matchId(0, 0, 0, false, false, false))
        assertEquals("music", SonosPresets.matchId(2, 2, 0, true, false, false))
        assertEquals("cinema", SonosPresets.matchId(3, 2, 4, true, false, true))
        assertEquals("night", SonosPresets.matchId(-2, 0, 0, false, true, true))
        assertEquals("voice", SonosPresets.matchId(-2, 3, 0, false, false, true))
        assertEquals("", SonosPresets.matchId(1, 1, 1, false, false, false))
    }
}
