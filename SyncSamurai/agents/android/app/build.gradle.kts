plugins {
    id("com.android.application")
}

// SyncSamurai Device Backup Agent for Android. Platform APIs only (no AndroidX), Kotlin built into AGP 9.
val agentVersion: String = rootProject.file("version.txt").readText().trim()
val parts = Regex("""(\d+)\.(\d+)""").matchEntire(agentVersion) ?: error("version.txt must look like 1.0 (rule: 1.0 … 1.5, then 2.0)")
val code = parts.groupValues[1].toInt() * 100 + parts.groupValues[2].toInt() // 1.0 -> 100, 1.5 -> 105, 2.0 -> 200

android {
    namespace = "com.syncsamurai.agent"
    compileSdk = 36

    defaultConfig {
        applicationId = "com.syncsamurai.agent"
        minSdk = 26
        targetSdk = 36
        versionCode = code
        versionName = agentVersion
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
