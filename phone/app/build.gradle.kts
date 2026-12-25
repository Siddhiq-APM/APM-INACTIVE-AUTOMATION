plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

android {
    namespace = "com.apmia.phone"
    compileSdk = 34
    defaultConfig {
        applicationId = "com.apmia.phone"
        minSdk = 26
        targetSdk = 34
        versionCode = 4
        versionName = "1.3"
        // The relay address and certificate fingerprint come from gradle.properties, so the screen is pre-filled.
        buildConfigField("String", "RELAY_ADDRESS", "\"" + (providers.gradleProperty("relayAddress").getOrElse("")) + "\"")
        buildConfigField("String", "RELAY_PIN", "\"" + (providers.gradleProperty("relayPin").getOrElse("")) + "\"")
    }
    buildFeatures { buildConfig = true; compose = true }
    composeOptions { kotlinCompilerExtensionVersion = "1.5.14" } // matches Kotlin 1.9.24
    compileOptions { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
    kotlinOptions { jvmTarget = "17" }
}

dependencies {
    implementation("com.journeyapps:zxing-android-embedded:4.3.0") // the Scan button
    implementation("androidx.core:core:1.13.1") // zxing's scanner screen calls ContextCompat and does not bring it in
    implementation(platform("androidx.compose:compose-bom:2024.06.00"))
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.foundation:foundation")
    implementation("androidx.compose.material:material-icons-core")
    implementation("androidx.activity:activity-compose:1.9.0")
    testImplementation("junit:junit:4.13.2")
}
