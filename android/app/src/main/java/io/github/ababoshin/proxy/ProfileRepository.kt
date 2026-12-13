package io.github.ababoshin.proxy

import android.content.Context
import android.content.pm.PackageManager

internal class ProfileRepository(private val context: Context) {
    private val preferences = context.getSharedPreferences("profiles", Context.MODE_PRIVATE)

    fun load(): List<ConnectionProfile> {
        val packageInfo = context.packageManager.getPackageInfo(context.packageName, PackageManager.PackageInfoFlags.of(0))
        val installation = packageInfo.lastUpdateTime
        val saved = preferences.getString("profiles", null)
        if (saved != null && preferences.getLong("installation", -1) == installation) {
            return ConnectionProfile.readAll(saved)
        }
        val bundled = context.assets.open("connection.json").bufferedReader(Charsets.UTF_8).use { it.readText() }
        val profiles = ConnectionProfile.readAll(bundled)
        check(preferences.edit().putString("profiles", ConnectionProfile.writeAll(profiles))
            .putLong("installation", installation).commit()) { "Не удалось сохранить профили." }
        return profiles
    }

    fun save(profiles: List<ConnectionProfile>) {
        val installation = context.packageManager.getPackageInfo(
            context.packageName, PackageManager.PackageInfoFlags.of(0)
        ).lastUpdateTime
        check(preferences.edit().putString("profiles", ConnectionProfile.writeAll(profiles))
            .putLong("installation", installation).commit()) {
            "Не удалось сохранить профили."
        }
    }
}
