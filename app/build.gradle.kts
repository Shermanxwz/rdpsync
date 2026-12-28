plugins {
    alias(libs.plugins.android.application)
    alias(libs.plugins.kotlin.android)
    alias(libs.plugins.kotlin.compose)
    alias(libs.plugins.ksp)
}

android {
    sourceSets {
        getByName("main") {
            jniLibs.srcDirs("src/main/jniLibs")
            assets.srcDir(layout.buildDirectory.dir("generated/scrcpy-assets"))
        }
    }
    namespace = "com.rdp.sync"
    compileSdk = 35

    defaultConfig {
        applicationId = "com.rdp.sync"
        minSdk = 26
        targetSdk = 35
        versionCode = 43
        versionName = "1.7.2"

        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
        ndk {
            abiFilters += (providers.gradleProperty("nativeAbis").orNull ?: "arm64-v8a").split(",")
        }
    }

    signingConfigs {
        val releaseStoreFile = providers.environmentVariable("RDPSYNC_RELEASE_STORE_FILE").orNull
            ?: providers.gradleProperty("RDPSYNC_RELEASE_STORE_FILE").orNull
        val releaseStorePassword = providers.environmentVariable("RDPSYNC_RELEASE_STORE_PASSWORD").orNull
            ?: providers.gradleProperty("RDPSYNC_RELEASE_STORE_PASSWORD").orNull
        val releaseKeyAlias = providers.environmentVariable("RDPSYNC_RELEASE_KEY_ALIAS").orNull
            ?: providers.gradleProperty("RDPSYNC_RELEASE_KEY_ALIAS").orNull
        val releaseKeyPassword = providers.environmentVariable("RDPSYNC_RELEASE_KEY_PASSWORD").orNull
            ?: providers.gradleProperty("RDPSYNC_RELEASE_KEY_PASSWORD").orNull
        if (!releaseStoreFile.isNullOrBlank() &&
            !releaseStorePassword.isNullOrBlank() &&
            !releaseKeyAlias.isNullOrBlank() &&
            !releaseKeyPassword.isNullOrBlank() &&
            file(releaseStoreFile).isFile
        ) {
            create("release") {
                storeFile = file(releaseStoreFile)
                storePassword = releaseStorePassword
                keyAlias = releaseKeyAlias
                keyPassword = releaseKeyPassword
                enableV1Signing = true
                enableV2Signing = true
                enableV3Signing = true
            }
        }
    }

    buildTypes {
        debug {
            isMinifyEnabled = false
        }
        release {
            isMinifyEnabled = false
            signingConfig = signingConfigs.findByName("release") ?: signingConfigs.getByName("debug")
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
    buildFeatures {
        compose = true
    }
    packaging {
        resources {
            excludes += setOf(
                "META-INF/versions/*/OSGI-INF/MANIFEST.MF"
            )
        }
    }
    lint {
        // Compose lint detectors crash with this AGP/Compose combo on JDK 21.
        disable += listOf(
            "ModifierParameter",
            "ModifierFactoryExtensionFunction",
            "ModifierFactoryReturnType",
            "ModifierFactoryUnreferencedReceiver",
            "ComposableNaming"
        )
    }
}

dependencies {
    // Core
    implementation("androidx.core:core-ktx:1.15.0")
    implementation("androidx.lifecycle:lifecycle-runtime-ktx:2.8.7")
    implementation("androidx.activity:activity-compose:1.10.1")
    
    // Compose
    implementation(platform("androidx.compose:compose-bom:2024.09.00"))
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.ui:ui-graphics")
    implementation("androidx.compose.ui:ui-tooling-preview")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.material:material-icons-extended")
    
    // Navigation
    implementation("androidx.navigation:navigation-compose:2.8.9")
    
    // Room Database
    implementation("androidx.room:room-runtime:2.6.1")
    implementation("androidx.room:room-ktx:2.6.1")
    ksp("androidx.room:room-compiler:2.6.1")
    
    // Coroutines
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.10.1")
    
    // WebDAV (OkHttp)
    implementation("com.squareup.okhttp3:okhttp:4.12.0")
    implementation("com.squareup.okhttp3:logging-interceptor:4.12.0")
    
    // BSD-3-Clause SSH transport + MIT Bouncy Castle crypto backend for Android ART
    // Ed25519/Ed448, Curve25519/ML-KEM KEX, and ChaCha20-Poly1305; retain pinned notices in the APK.
    implementation("com.github.mwiede:jsch:2.28.9")
    implementation("org.bouncycastle:bcprov-jdk18on:1.87")

    // Gson for JSON
    implementation("com.google.code.gson:gson:2.12.1")
    
    // ViewModel
    implementation("androidx.lifecycle:lifecycle-viewmodel-compose:2.8.7")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.8.7")
    
    // DataStore for settings
    implementation("androidx.datastore:datastore-preferences:1.1.2")
    
    // Testing
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20240303")
    // In-process localhost SSH fixture for JVM tests only; never included in the APK.
    testImplementation(project(":vnc-loopback"))
    testImplementation("com.squareup.okhttp3:mockwebserver:4.12.0")
    testImplementation("org.jetbrains.kotlinx:kotlinx-coroutines-test:1.10.1")
    androidTestImplementation("androidx.test.ext:junit:1.2.1")
    androidTestImplementation("androidx.test.espresso:espresso-core:3.6.1")
    androidTestImplementation(platform("androidx.compose:compose-bom:2024.09.00"))
    androidTestImplementation("androidx.compose.ui:ui-test-junit4")
    debugImplementation("androidx.compose.ui:ui-tooling")
    debugImplementation("androidx.compose.ui:ui-test-manifest")
}

val restoreScrcpyServer by tasks.registering(Exec::class) {
    group = "build setup"
    description = "Restore verified stock and adaptive video servers"
    val scriptFile = rootProject.file("scripts/restore-scrcpy-server.py")
    val outputFile = layout.buildDirectory.file("generated/scrcpy-assets/scrcpy/scrcpy-server.jar")
    inputs.file(scriptFile)
    inputs.dir(rootProject.file("scripts/scrcpy-live"))
    outputs.file(outputFile)
    outputs.file(layout.buildDirectory.file("generated/scrcpy-assets/scrcpy/rdpsync-codec-v1.jar"))
    outputs.file(layout.buildDirectory.file("generated/scrcpy-assets/scrcpy/rdpsync-video-5.1-v1.jar"))
    workingDir = rootProject.projectDir
    val pythonCmd = if (System.getProperty("os.name").lowercase().contains("win")) "python" else "python3"
    commandLine(pythonCmd, scriptFile.absolutePath, outputFile.get().asFile.absolutePath)
}

tasks.configureEach {
    if (name == "preBuild" || (name.startsWith("merge") && name.endsWith("Assets"))) {
        dependsOn(restoreScrcpyServer)
    }
}
