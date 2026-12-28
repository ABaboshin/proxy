package io.github.ababoshin.proxy

import android.Manifest
import android.app.Activity
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Intent
import android.content.pm.PackageManager
import android.net.VpnService
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.text.InputType
import android.view.View
import android.widget.AdapterView
import android.widget.ArrayAdapter
import android.widget.Button
import android.widget.CheckBox
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.Spinner
import android.widget.TextView
import android.widget.Toast
import java.util.UUID

class MainActivity : Activity() {
    private lateinit var repository: ProfileRepository
    private var profiles = mutableListOf<ConnectionProfile>()
    private var editingIndex = -1
    private var updatingProfiles = false
    private var pendingProfile: String? = null
    private val handler = Handler(Looper.getMainLooper())
    private lateinit var status: TextView
    private lateinit var selector: Spinner
    private lateinit var authentication: Spinner
    private lateinit var name: EditText
    private lateinit var host: EditText
    private lateinit var port: EditText
    private lateinit var username: EditText
    private lateinit var fingerprint: EditText
    private lateinit var relayPort: EditText
    private lateinit var relayId: EditText
    private lateinit var password: EditText
    private lateinit var privateKey: EditText
    private lateinit var passphrase: EditText
    private lateinit var ipv4: EditText
    private lateinit var ipv6: EditText
    private lateinit var dns: EditText
    private lateinit var ipv4Only: CheckBox
    private lateinit var connect: Button
    private lateinit var disconnect: Button

    private val refreshStatus = object : Runnable {
        override fun run() {
            val state = ConnectionStatus.state
            status.text = when (state) {
                ConnectionState.DISCONNECTED -> ConnectionStatus.error ?: "Отключено"
                ConnectionState.CONNECTING -> "Подключение…"
                ConnectionState.CONNECTED -> "Подключено: ${ConnectionStatus.profileName}"
                ConnectionState.DISCONNECTING -> "Отключение…"
            }
            connect.isEnabled = state == ConnectionState.DISCONNECTED && profiles.isNotEmpty()
            disconnect.isEnabled = state == ConnectionState.CONNECTED || state == ConnectionState.CONNECTING
            handler.postDelayed(this, 1000)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        repository = ProfileRepository(this)
        val content = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(24, 24, 24, 24)
        }
        val scroll = ScrollView(this).apply { addView(content) }
        setContentView(scroll)
        status = TextView(this).apply { textSize = 19f }
        content.addView(status)
        addLabel(content, "Профиль")
        selector = Spinner(this)
        content.addView(selector)
        connect = addButton(content, "Подключить") { requestConnection() }
        disconnect = addButton(content, "Отключить") {
            startService(Intent(this, ProxyVpnService::class.java).setAction(ProxyVpnService.ACTION_DISCONNECT))
        }
        addButton(content, "Подключиться к VNC…") {
            startActivity(Intent(this, VncActivity::class.java).apply {
                profiles.getOrNull(editingIndex)?.let { putExtra("profile", it.name) }
            })
        }
        addButton(content, "Скопировать журнал") {
            val clipboard = getSystemService(ClipboardManager::class.java)
            clipboard.setPrimaryClip(ClipData.newPlainText("Журнал Proxy", ConnectionLog.text()))
            toast("Журнал скопирован.")
        }
        name = addField(content, "Название")
        host = addField(content, "SSH-сервер")
        port = addField(content, "Порт SSH", numeric = true)
        username = addField(content, "Имя пользователя")
        fingerprint = addField(content, "Отпечаток ключа SSH (SHA256:...)")
        relayPort = addField(content, "Порт ретранслятора", numeric = true)
        relayId = addField(content, "UUID ретранслятора")
        addLabel(content, "Способ входа")
        authentication = Spinner(this).apply {
            adapter = ArrayAdapter(this@MainActivity, android.R.layout.simple_spinner_dropdown_item, listOf("Пароль", "Закрытый SSH-ключ"))
        }
        content.addView(authentication)
        password = addField(content, "Пароль SSH", secret = true)
        privateKey = addField(content, "Содержимое закрытого SSH-ключа", multiline = true)
        passphrase = addField(content, "Пароль ключа", secret = true)
        ipv4 = addField(content, "Адрес TUN IPv4")
        ipv6 = addField(content, "Адрес TUN IPv6")
        dns = addField(content, "DNS-сервер (напрямую)")
        ipv4Only = CheckBox(this).apply { text = "Сайты: только IPv4 (IPv6-сайты без IPv4 недоступны)" }
        content.addView(ipv4Only)
        addButton(content, "Новый профиль") { clearFields() }
        addButton(content, "Сохранить профиль") { saveProfile() }
        addButton(content, "Удалить профиль") { deleteProfile() }
        selector.onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
            override fun onNothingSelected(parent: AdapterView<*>?) {}
            override fun onItemSelected(parent: AdapterView<*>?, view: View?, position: Int, id: Long) {
                if (!updatingProfiles && position in profiles.indices) showProfile(position)
            }
        }
        authentication.onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
            override fun onNothingSelected(parent: AdapterView<*>?) {}
            override fun onItemSelected(parent: AdapterView<*>?, view: View?, position: Int, id: Long) {
                password.isEnabled = position == 0
                privateKey.isEnabled = position == 1
                passphrase.isEnabled = position == 1
            }
        }
        try {
            profiles = repository.load().toMutableList()
            refreshProfiles(if (profiles.isEmpty()) -1 else 0)
        } catch (error: Exception) {
            ConnectionLog.append("Не удалось загрузить профили (${error.javaClass.simpleName}).")
            toast("Не удалось загрузить конфигурацию профилей. Проверьте журнал.")
            clearFields()
        }
    }

    override fun onStart() {
        super.onStart()
        handler.post(refreshStatus)
    }

    override fun onStop() {
        handler.removeCallbacks(refreshStatus)
        super.onStop()
    }

    private fun addLabel(parent: LinearLayout, text: String) {
        parent.addView(TextView(this).apply { this.text = text })
    }

    private fun addField(parent: LinearLayout, label: String, numeric: Boolean = false,
                         secret: Boolean = false, multiline: Boolean = false): EditText {
        addLabel(parent, label)
        val field = EditText(this)
        field.inputType = when {
            numeric -> InputType.TYPE_CLASS_NUMBER
            secret -> InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD
            multiline -> InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_MULTI_LINE or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
            else -> InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
        }
        if (multiline) field.minLines = 3
        parent.addView(field)
        return field
    }

    private fun addButton(parent: LinearLayout, text: String, action: () -> Unit): Button =
        Button(this).also { button ->
            button.text = text
            button.setOnClickListener { action() }
            parent.addView(button)
        }

    private fun clearFields() {
        editingIndex = -1
        selector.setSelection(AdapterView.INVALID_POSITION)
        name.setText("")
        host.setText("")
        port.setText("22")
        username.setText("")
        fingerprint.setText("")
        relayPort.setText("18080")
        relayId.setText("")
        authentication.setSelection(0)
        password.setText("")
        privateKey.setText("")
        passphrase.setText("")
        ipv4.setText("172.29.0.1/30")
        ipv6.setText("fd00:1234::1/126")
        dns.setText("1.1.1.1")
        ipv4Only.isChecked = false
    }

    private fun showProfile(index: Int) {
        val profile = profiles[index]
        editingIndex = index
        name.setText(profile.name)
        host.setText(profile.host)
        port.setText(profile.port.toString())
        username.setText(profile.username)
        fingerprint.setText(profile.hostKeyFingerprint)
        relayPort.setText(profile.relayPort.toString())
        relayId.setText(profile.relayUserId.toString())
        authentication.setSelection(if (profile.authentication == "Password") 0 else 1)
        password.setText(profile.password.orEmpty())
        privateKey.setText(profile.privateKey.orEmpty())
        passphrase.setText(profile.passphrase.orEmpty())
        ipv4.setText(profile.ipv4Address)
        ipv6.setText(profile.ipv6Address)
        dns.setText(profile.dnsServer)
        ipv4Only.isChecked = profile.ipv4Only
    }

    private fun refreshProfiles(index: Int) {
        updatingProfiles = true
        selector.adapter = ArrayAdapter(this, android.R.layout.simple_spinner_dropdown_item, profiles)
        if (index in profiles.indices) selector.setSelection(index)
        updatingProfiles = false
        if (index in profiles.indices) showProfile(index) else clearFields()
    }

    private fun readFields(): ConnectionProfile = ConnectionProfile(
        name.text.toString().trim(), host.text.toString().trim(),
        port.text.toString().toInt(), username.text.toString().trim(), fingerprint.text.toString().trim(),
        relayPort.text.toString().toInt(), UUID.fromString(relayId.text.toString().trim()),
        if (authentication.selectedItemPosition == 0) "Password" else "PrivateKey",
        password.text.toString().ifEmpty { null }, privateKey.text.toString().ifBlank { null },
        passphrase.text.toString().ifEmpty { null }, ipv4.text.toString().trim(), ipv6.text.toString().trim(),
        dns.text.toString().trim(), ipv4Only.isChecked,
    )

    private fun saveProfile() {
        try {
            val profile = readFields()
            profile.validate()
            val updated = profiles.toMutableList()
            val index = if (editingIndex in updated.indices) editingIndex else updated.size
            if (index == updated.size) updated.add(profile) else updated[index] = profile
            repository.save(updated)
            profiles = updated
            refreshProfiles(index)
            toast("Профиль сохранён.")
        } catch (error: Exception) {
            ConnectionLog.append("Не удалось сохранить профиль (${error.javaClass.simpleName}).")
            toast("Не удалось сохранить профиль. Проверьте все поля.")
        }
    }

    private fun deleteProfile() {
        if (editingIndex !in profiles.indices) return
        try {
            val updated = profiles.toMutableList().apply { removeAt(editingIndex) }
            repository.save(updated)
            profiles = updated
            refreshProfiles(if (updated.isEmpty()) -1 else 0)
            toast("Профиль удалён.")
        } catch (error: Exception) {
            ConnectionLog.append("Не удалось удалить профиль (${error.javaClass.simpleName}).")
            toast("Не удалось удалить профиль.")
        }
    }

    private fun requestConnection() {
        if (editingIndex !in profiles.indices) {
            toast("Сначала выберите сохранённый профиль.")
            return
        }
        pendingProfile = profiles[editingIndex].name
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), 1)
        } else {
            requestVpnPermission()
        }
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, results: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, results)
        if (requestCode == 1) {
            if (results.firstOrNull() != PackageManager.PERMISSION_GRANTED) {
                toast("Уведомления отключены в настройках Android.")
            }
            requestVpnPermission()
        }
    }

    private fun requestVpnPermission() {
        val intent = VpnService.prepare(this)
        if (intent == null) startConnection() else startActivityForResult(intent, 2)
    }

    @Deprecated("Android VPN permission uses an activity result")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode != 2) return
        if (resultCode == RESULT_OK) startConnection()
        else {
            pendingProfile = null
            toast("Разрешение VPN не предоставлено.")
        }
    }

    private fun startConnection() {
        val selected = pendingProfile ?: return
        pendingProfile = null
        startForegroundService(Intent(this, ProxyVpnService::class.java)
            .setAction(ProxyVpnService.ACTION_CONNECT)
            .putExtra(ProxyVpnService.EXTRA_PROFILE, selected))
    }

    private fun toast(message: String) = Toast.makeText(this, message, Toast.LENGTH_LONG).show()
}
