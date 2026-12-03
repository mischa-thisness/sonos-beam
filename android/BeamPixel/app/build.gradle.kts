plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

// Release signing is opt-in: point BEAMPIXEL_KEYSTORE at your own keystore (and set
// BEAMPIXEL_KEYSTORE_PASSWORD, BEAMPIXEL_KEY_ALIAS, optionally BEAMPIXEL_KEY_PASSWORD) and
// android/install.sh / install.ps1 build and install the release APK, which is not debuggable,
// so adb run-as cannot read the app's settings (control token, pairing key). Nothing is stored in
// the repository; without the variables the debug APK is built as before.
val releaseKeystore: String? = System.getenv("BEAMPIXEL_KEYSTORE")?.trim()?.takeIf { it.isNotEmpty() }

// One version for every component: the repository's VERSION file (MAJOR.MINOR.PATCH, see CHANGELOG.md).
// versionCode is derived from it (MAJOR * 10000 + MINOR * 100 + PATCH), so it rises with every release.
val beamVersion: String = rootProject.file("../../VERSION").readText().trim()
val beamVersionCode: Int = run {
    val parts = beamVersion.split(".")
    require(parts.size == 3 && parts.all { p -> p.isNotEmpty() && p.all { it.isDigit() } }) {
        "VERSION must be MAJOR.MINOR.PATCH, got '$beamVersion'"
    }
    val (major, minor, patch) = parts.map { it.toInt() }
    require(minor < 100 && patch < 100) { "VERSION minor and patch must be below 100 for versionCode" }
    major * 10000 + minor * 100 + patch
}

android {
    namespace = "us.thisness.beampixel"
    compileSdk = 35

    defaultConfig {
        applicationId = "us.thisness.beampixel"
        minSdk = 29
        targetSdk = 35
        versionCode = beamVersionCode
        versionName = beamVersion
    }

    buildFeatures {
        // BuildConfig.VERSION_NAME is shown in the main screen footer.
        buildConfig = true
    }

    signingConfigs {
        val keystorePath = releaseKeystore
        if (keystorePath != null) {
            create("release") {
                storeFile = file(keystorePath)
                storePassword = System.getenv("BEAMPIXEL_KEYSTORE_PASSWORD")
                keyAlias = System.getenv("BEAMPIXEL_KEY_ALIAS")
                keyPassword = System.getenv("BEAMPIXEL_KEY_PASSWORD") ?: System.getenv("BEAMPIXEL_KEYSTORE_PASSWORD")
            }
        }
    }

    buildTypes {
        release {
            if (releaseKeystore != null) {
                signingConfig = signingConfigs.getByName("release")
            }
            // R8 shrinks, optimizes and obfuscates the release APK and drops unused
            // Material/AppCompat resources. Manifest components and library consumer rules
            // are kept automatically; app-specific rules live in proguard-rules.pro.
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(
                getDefaultProguardFile("proguard-android-optimize.txt"),
                "proguard-rules.pro"
            )
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    kotlinOptions {
        jvmTarget = "17"
    }

    testOptions {
        unitTests.isReturnDefaultValues = true
    }
}

dependencies {
    implementation("androidx.core:core-ktx:1.13.1")
    implementation("androidx.appcompat:appcompat:1.7.0")
    implementation("com.google.android.material:material:1.12.0")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.8.1")

    testImplementation("junit:junit:4.13.2")
    // Real org.json for JVM unit tests: android.jar only has stubs, which return defaults here
    // (unitTests.isReturnDefaultValues), so BeamlinkStatusParseTest would parse nothing.
    testImplementation("org.json:json:20240303")
}
