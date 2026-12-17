plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

android {
    namespace = "io.github.ababoshin.proxy"
    compileSdk = 34

    defaultConfig {
        applicationId = "io.github.ababoshin.proxy"
        minSdk = 31
        targetSdk = 34
        versionCode = 3
        versionName = "1.0.2"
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
tasks.named("preBuild").configure { dependsOn(bundleConnectionConfiguration, bundleLicenseNotices) }

dependencies {
    implementation(files("libs/libbox.aar"))
    implementation("com.github.mwiede:jsch:0.2.21")
    implementation("org.bouncycastle:bcprov-jdk18on:1.80")
    add(jschLicense.name, "com.github.mwiede:jsch:0.2.21")
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20240303")
}
