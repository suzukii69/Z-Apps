plugins {
    id("com.android.application")
}

// SyncSamurai Pro Device Backup Agent for Android. Platform APIs only (no AndroidX), Kotlin built into AGP 9.
val agentVersion: String = rootProject.file("version.txt").readText().trim()
val parts = Regex("""(\d+)\.(\d+)\.(\d+)""").matchEntire(agentVersion) ?: error("version.txt must look like 1.1.0 (patch 0-9, minor 0-4)")
// SyncSamurai Pro restarted the numbering at 1.0, but Android refuses an update whose versionCode is lower than the
// installed one (9.5 had 905, 1.1 had 1101), so codes start above 10000: 1.1.0 -> 11010, 1.4.9 -> 11049, 2.0.0 -> 12000.
val code = 10000 + parts.groupValues[1].toInt() * 1000 + parts.groupValues[2].toInt() * 10 + parts.groupValues[3].toInt()
val stage = Regex("<ReleaseStage>(.*?)</ReleaseStage>").find(rootProject.file("../../Directory.Build.props").readText())?.groupValues?.get(1).orEmpty()

android {
    namespace = "com.syncsamurai.agent"
    compileSdk = 36

    defaultConfig {
        applicationId = "com.syncsamurai.agent"
        minSdk = 26
        targetSdk = 36
        versionCode = code
        versionName = if (stage.isEmpty()) agentVersion else "$agentVersion($stage)"
    }

    buildTypes {
        release {
            isMinifyEnabled = false
        }
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

dependencies {
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20231013")
}
