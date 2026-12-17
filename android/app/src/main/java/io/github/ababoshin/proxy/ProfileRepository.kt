package io.github.ababoshin.proxy

import android.content.Context

internal class ProfileRepository(private val context: Context) {
    private val preferences = context.getSharedPreferences("profiles", Context.MODE_PRIVATE)

    fun load(): List<ConnectionProfile> {
        val installation = installationTime()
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
        val installation = installationTime()
        check(preferences.edit().putString("profiles", ConnectionProfile.writeAll(profiles))
            .putLong("installation", installation).commit()) {
            "Не удалось сохранить профили."
        }
    }

    @Suppress("DEPRECATION")
    private fun installationTime(): Long =
        context.packageManager.getPackageInfo(context.packageName, 0).lastUpdateTime
}
