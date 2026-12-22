plugins {
    id("com.android.library")
}

android {
    namespace = "com.colorfly.chat"
    compileSdk = 36

    defaultConfig {
        minSdk = 24
        consumerProguardFiles("consumer-rules.pro")
    }

    // Every resource of the widget starts with colorfly_ so it never clashes with the host app's own.
    resourcePrefix = "colorfly_"

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

dependencies {
    implementation("androidx.appcompat:appcompat:1.8.0")

    testImplementation("junit:junit:4.13.2")
    // The real org.json: the one in android.jar is only stubs on the JVM.
    testImplementation("org.json:json:20240303")
}
