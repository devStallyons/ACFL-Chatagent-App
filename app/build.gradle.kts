import java.util.Properties

plugins {
    id("com.android.application")
}

// Developer settings for the debug build, from local.properties (never committed):
//   colorfly.dev.tenant=<tenant key>
//   colorfly.dev.email=someone@example.com
//   colorfly.dev.password=...
val local = Properties().apply {
    val file = rootProject.file("local.properties")
    if (file.exists()) file.inputStream().use { load(it) }
}

// A -Pcolorfly.dev.x=... on the command line wins over local.properties (e.g. for a demo server).
fun dev(name: String, default: String = ""): String =
    (project.findProperty(name) as String?) ?: local.getProperty(name, default)

fun javaString(value: String): String =
    "\"" + value.replace("\\", "\\\\").replace("\"", "\\\"") + "\""

android {
    namespace = "com.acfl.app"
    compileSdk = 36

    defaultConfig {
        applicationId = "com.acfl.app"
        minSdk = 24
        targetSdk = 36
        versionCode = 1
        versionName = "1.0"
    }

    buildFeatures {
        buildConfig = true
    }

    buildTypes {
        debug {
            // The Colorfly dev chat server (chat-agent). With "adb reverse tcp:5173 tcp:5174" a phone on USB or the
            // emulator reaches it as localhost; over Wi-Fi set colorfly.dev.server=https://<PC network address>:5173.
            buildConfigField("String", "DEV_SERVER", javaString(dev("colorfly.dev.server", "https://localhost:5173")))
            buildConfigField("String", "DEV_TENANT", javaString(dev("colorfly.dev.tenant")))
            buildConfigField("String", "DEV_EMAIL", javaString(dev("colorfly.dev.email")))
            buildConfigField("String", "DEV_PASSWORD", javaString(dev("colorfly.dev.password")))
            // Without a login above, the chat button asks which user to chat as (role picker). The phone on USB
            // reaches the localhost-only web test client with "adb reverse tcp:8300 tcp:8300"; only that route lets a
            // tester choose the user (the LAN dev server on 5173 accepts only a sign-in).
            buildConfigField("String", "DEV_PICKER_SERVER", javaString(dev("colorfly.dev.pickerServer", "http://localhost:8300")))
            // Users the picker offers, "ROLE:USER_CODE,ROLE:USER_CODE"; real client codes, so only in local.properties.
            buildConfigField("String", "DEV_USERS", javaString(dev("colorfly.dev.users")))
        }
        release {
            isMinifyEnabled = false
            buildConfigField("String", "DEV_SERVER", "\"\"")
            buildConfigField("String", "DEV_TENANT", "\"\"")
            buildConfigField("String", "DEV_EMAIL", "\"\"")
            buildConfigField("String", "DEV_PASSWORD", "\"\"")
            buildConfigField("String", "DEV_PICKER_SERVER", "\"\"")
            buildConfigField("String", "DEV_USERS", "\"\"")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

dependencies {
    implementation(project(":colorfly-chat"))
    implementation("androidx.appcompat:appcompat:1.8.0")
    implementation("androidx.core:core-splashscreen:1.0.1")

    testImplementation("junit:junit:4.13.2")
    // The real org.json: the one in android.jar is only stubs on the JVM.
    testImplementation("org.json:json:20240303")
}
