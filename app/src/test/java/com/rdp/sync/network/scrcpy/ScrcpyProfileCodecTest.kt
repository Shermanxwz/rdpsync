// SPDX-License-Identifier: MIT
package com.rdp.sync.network.scrcpy

import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test
import java.util.UUID

class ScrcpyProfileCodecTest {
    @Test
    fun roundTripAllSchemaV1Fields() {
        val profile = ScrcpyProfile(
            id = UUID.fromString("11111111-2222-3333-4444-555555555555").toString(),
            name = "Cloud Android 13",
            sortOrder = 2,
            connectionMode = ScrcpyConnectionMode.SSH_TUNNEL,
            adbHost = "127.0.0.1",
            adbPort = 5555,
            usbSerial = "PIXEL-TEST-01",
            linkedSshProfileId = UUID.fromString("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee").toString(),
            sshHost = "android.example.invalid",
            sshPort = 2222,
            sshUsername = "fixture",
            sshAuthMethod = ScrcpySshAuthMethod.PRIVATE_KEY,
            videoSource = ScrcpyVideoSource.CAMERA,
            qualityPreset = ScrcpyQualityPreset.CUSTOM,
            videoCodec = ScrcpyVideoCodec.H265,
            maxSize = 1440,
            videoBitRate = 12_000_000,
            maxFps = 90,
            displayId = 2,
            newDisplayEnabled = true,
            newDisplaySpec = "1080x1920/320",
            cameraFacing = ScrcpyCameraFacing.FRONT,
            cameraId = "1",
            cameraSize = "1920x1080",
            cameraFps = 60,
            cameraHighSpeed = true,
            audioEnabled = true,
            audioCodec = ScrcpyAudioCodec.AAC,
            audioSource = ScrcpyAudioSource.PLAYBACK,
            audioDup = true,
            audioBitRate = 192_000,
            clipboardAutosync = false,
            stayAwake = false,
            turnScreenOff = true,
            powerOffOnClose = true,
            showTouches = true,
            inputMode = ScrcpyInputMode.UHID,
            displayScaleMode = ScrcpyDisplayScaleMode.FILL,
            remembered = true,
        )

        val encoded = ScrcpyProfileCodec.encode(listOf(profile))
        val decoded = ScrcpyProfileCodec.decode(encoded)
        assertEquals(listOf(profile), decoded)
        for (flag in listOf(true, false)) {
            val old = org.json.JSONObject(encoded)
            old.getJSONArray("profiles").getJSONObject(0).put("localImeTakeover", flag)
            val upgraded = ScrcpyProfileCodec.decode(old.toString())
            assertEquals(decoded, upgraded)
            assertEquals(false, ScrcpyProfileCodec.encode(upgraded).contains("localImeTakeover"))
        }
    }

    @Test
    fun rejectsDuplicateKeysAndInvalidPorts() {
        val dupJson = """{"format":"rdpsync-scrcpy-profiles","schema":1,"schema":1,"profiles":[]}"""
        assertThrows(IllegalArgumentException::class.java) {
            ScrcpyProfileCodec.decode(dupJson)
        }
        assertThrows(IllegalArgumentException::class.java) {
            ScrcpyProfileCodec.encode(listOf(ScrcpyProfile(name = "Bad", adbPort = 70000)))
        }
    }

    @Test
    fun threeWayMergeRespectsDeletesAddsAndLocalWinsOnConflict() {
        val baseA = ScrcpyProfile(id = "00000000-0000-0000-0000-000000000001", name = "A", sortOrder = 0)
        val baseB = ScrcpyProfile(id = "00000000-0000-0000-0000-000000000002", name = "B", sortOrder = 1)
        val baseC = ScrcpyProfile(id = "00000000-0000-0000-0000-000000000003", name = "C", sortOrder = 2)
        val localAdded = ScrcpyProfile(id = "00000000-0000-0000-0000-000000000004", name = "LocalNew", sortOrder = 3)
        val remoteAdded = ScrcpyProfile(id = "00000000-0000-0000-0000-000000000005", name = "RemoteNew", sortOrder = 4)

        // Local deletes A, edits B; Remote edits B concurrently and keeps C, adds remoteAdded
        val local = listOf(baseB.copy(name = "B-Local"), baseC, localAdded)
        val remote = listOf(baseA, baseB.copy(name = "B-Remote"), baseC.copy(maxFps = 120), remoteAdded)

        val merged = ScrcpyProfileMerge.merge(listOf(baseA, baseB, baseC), local, remote)
        assertEquals(4, merged.size)
        assertEquals(listOf("B-Local", "C", "LocalNew", "RemoteNew"), merged.map { it.name })
        assertEquals(120, merged.first { it.id == baseC.id }.maxFps)
    }

    @Test
    fun qualityPresetAutoRoundTripsCleanly() {
        val autoProfile = ScrcpyProfile(
            id = "99999999-8888-7777-6666-555555555555",
            name = "Smart Auto Phone",
            qualityPreset = ScrcpyQualityPreset.AUTO,
        )
        val encoded = ScrcpyProfileCodec.encode(listOf(autoProfile))
        assert(encoded.contains("\"qualityPreset\":\"auto\""))
        val decoded = ScrcpyProfileCodec.decode(encoded)
        assertEquals(ScrcpyQualityPreset.AUTO, decoded.single().qualityPreset)
    }
}
