package com.syncsamurai.agent

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ApiTest {
    @Test fun addressGetsTheDefaultPort() {
        assertEquals("mypc:47321", Api.normalize("mypc"))
        assertEquals("192.168.1.5:50000", Api.normalize("https://192.168.1.5:50000/"))
    }

    @Test fun pathsMatchThePcRules() {
        assertTrue(Api.safePath("DCIM/Camera/IMG_1.jpg"))
        assertTrue(Api.safePath("a:b?.jpg")) // the PC stores it under a safe name and restores the original
        assertFalse(Api.safePath("../etc/passwd"))
        assertFalse(Api.safePath("/abs"))
        assertFalse(Api.safePath("a//b"))
        assertFalse(Api.safePath("a\\b"))
    }

    @Test fun fingerprintFormat() {
        val fp = Api.fingerprint(byteArrayOf(1, 2, 3))
        assertEquals(32, fp.split(':').size)
        assertEquals(8, Api.short(fp).split(':').size)
    }

    @Test fun sha256IsUppercaseHex() {
        assertEquals("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD", Api.sha256("abc".byteInputStream()))
    }
}
