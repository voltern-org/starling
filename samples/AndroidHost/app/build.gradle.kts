// SPDX-License-Identifier: Apache-2.0
plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

// tools/run-android-browser.sh puts the engine library, the JNI library and the .NET crypto classes here.
val starlingDir = providers.gradleProperty("starlingDir")
    .orElse(rootDir.resolve("../../artifacts/android-browser").path)
    .map { file(it) }
    .get()

// Keep build output with the rest of the repository's build output.
layout.buildDirectory = starlingDir.resolve("build")

android {
    namespace = "dev.starling.androidhost"
    compileSdk = 35

    defaultConfig {
        applicationId = "dev.starling.androidhost"
        minSdk = 30
        targetSdk = 35
        versionCode = 1
        versionName = "0.1.0"
        ndk {
            abiFilters += "arm64-v8a"
        }
    }

    sourceSets["main"].jniLibs.srcDir(starlingDir.resolve("jniLibs"))

    packaging {
        // Native AOT writes the symbols to a separate file, so there is nothing to strip.
        jniLibs.keepDebugSymbols += "**/*.so"
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

kotlin {
    compilerOptions {
        jvmTarget = org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17
        allWarningsAsErrors = true
    }
}

dependencies {
    // .NET's Android crypto library calls these classes for TLS.
    implementation(files(starlingDir.resolve("libs/libSystem.Security.Cryptography.Native.Android.jar")))
}
