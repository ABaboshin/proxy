import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

val versionFile = rootProject.file("version.properties")
val savedVersion = Properties().apply { versionFile.inputStream().use { load(it) } }
val versionParts = savedVersion.getProperty("versionName").orEmpty().split('.')
require(versionParts.size == 3 && versionParts.all { (it.toIntOrNull() ?: -1) >= 0 }) {
    "version.properties must contain versionName=major.minor.patch."
}
val patch = versionParts[2].toInt()
require(patch < Int.MAX_VALUE) { "Android patch version is exhausted." }
val previousCode = savedVersion.getProperty("versionCode")?.toIntOrNull()
    ?: error("version.properties must contain an integer versionCode.")
require(previousCode in 1 until 2_100_000_000) { "Android versionCode is outside the supported update range." }
val nextVersionName = "${versionParts[0]}.${versionParts[1]}.${patch + 1}"
val nextVersionCode = previousCode + 1

android {
    namespace = "io.github.ababoshin.proxy"
    compileSdk = 34

    defaultConfig {
        applicationId = "io.github.ababoshin.proxy"
        minSdk = 31
        targetSdk = 34
        versionCode = nextVersionCode
        versionName = nextVersionName
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    kotlinOptions { jvmTarget = "17" }
    packaging.resources.excludes += "META-INF/versions/*/OSGI-INF/MANIFEST.MF"
    sourceSets["main"].assets.srcDir(layout.buildDirectory.dir("generated/privateAssets"))
    sourceSets["main"].assets.srcDir(layout.buildDirectory.dir("generated/licenseAssets"))
}

android.applicationVariants.all {
    outputs.withType<com.android.build.gradle.api.ApkVariantOutput>().configureEach {
        outputFileName = outputFileName.removeSuffix(".apk") + ".$nextVersionName.apk"
    }
}

val incrementVersion by tasks.registering {
    group = "build"
    description = "Reserve the next Android patch version and versionCode."
    doLast {
        versionFile.writeText("versionCode=$nextVersionCode\nversionName=$nextVersionName\n")
        logger.lifecycle("Android version: $nextVersionName (versionCode $nextVersionCode)")
    }
}

val jschLicense by configurations.creating { isTransitive = false }

val bundleConnectionConfiguration by tasks.registering(Copy::class) {
    val configuration = providers.gradleProperty("connectionFile")
        .orElse(rootProject.layout.projectDirectory.file("../packaging/connection.json").asFile.absolutePath)
    from(configuration)
    into(layout.buildDirectory.dir("generated/privateAssets"))
    rename { "connection.json" }
    doFirst {
        require(file(configuration.get()).isFile) { "Connection configuration not found." }
    }
}

val bundleLicenseNotices by tasks.registering(Copy::class) {
    val singBoxLicense = layout.projectDirectory.file("libs/sing-box.LICENSE")
    val gplLicense = layout.projectDirectory.file("libs/GPL-3.0.txt")
    from(rootProject.layout.projectDirectory.file("../LICENSE")) {
        into("licenses")
        rename { "Proxy-MIT.txt" }
    }
    from(singBoxLicense) {
        into("licenses")
        rename { "sing-box-NOTICE.txt" }
    }
    from(gplLicense) { into("licenses") }
    from({ zipTree(jschLicense.singleFile) }) {
        include("META-INF/LICENSE*.txt")
        into("licenses/jsch")
    }
    into(layout.buildDirectory.dir("generated/licenseAssets"))
    doFirst {
        require(singBoxLicense.asFile.isFile && gplLicense.asFile.isFile) {
            "Build libbox with build-libbox.ps1 to provide its licenses."
        }
    }
}
tasks.named("preBuild").configure { dependsOn(incrementVersion, bundleConnectionConfiguration, bundleLicenseNotices) }

dependencies {
    implementation(files("libs/libbox.aar"))
    implementation("com.github.mwiede:jsch:0.2.21")
    implementation("org.bouncycastle:bcprov-jdk18on:1.80")
    add(jschLicense.name, "com.github.mwiede:jsch:0.2.21")
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20240303")
}
