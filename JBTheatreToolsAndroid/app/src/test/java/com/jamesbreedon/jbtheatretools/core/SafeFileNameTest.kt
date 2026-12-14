package com.jamesbreedon.jbtheatretools.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** A name from a release feed is one plain base name, or nothing is touched. */
class SafeFileNameTest {

    private val app = CatalogApp(id = "helo", name = "Helo", owner = "o", repo = "HeloControl")

    @Test fun acceptsAPlainApkName() {
        assertTrue(SafeFileName.isPlainBaseName("HeloControl-v2.1.1-android-arm64.apk"))
        assertTrue(SafeFileName.isPlainBaseName("Cisco.Switch.Tools-v1.0.0-android-arm64.APK"))
    }

    @Test fun refusesNestedAndTraversingNames() {
        for (bad in listOf("a/b.apk", "../a.apk", "a/../b.apk", "..", ".", "a\\b.apk", "/etc/x.apk", "x..apk")) {
            assertFalse(bad, SafeFileName.isPlainBaseName(bad))
        }
    }

    @Test fun refusesControlCharactersEmptyAndWrongExtensions() {
        for (bad in listOf("", "a\u0000b.apk", "a\nb.apk", "a\u007fb.apk", "a.zip", ".apk", "name.apk ", " a.apk", "a".repeat(200) + ".apk")) {
            assertFalse(bad, SafeFileName.isPlainBaseName(bad))
        }
    }

    @Test fun aMaliciousTagYieldsNoAssetNameSoNothingIsCreated() {
        assertEquals(null, AndroidAsset.apkName(app, "v1/../../evil"))
        assertEquals(emptyList<String>(), AndroidAsset.candidates(app, "v1\\..\\x"))
        assertEquals(null, AndroidAsset.resolve(app, "v1/../../evil", listOf("HeloControl-v1/../../evil-android-arm64.apk")))
        // An ordinary tag still resolves.
        assertEquals("HeloControl-v2.1.1-android-arm64.apk", AndroidAsset.apkName(app, "v2.1.1"))
    }
}
