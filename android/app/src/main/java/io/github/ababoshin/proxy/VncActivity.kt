package io.github.ababoshin.proxy

import android.app.Activity
import android.content.ClipData
import android.content.ClipboardManager
import android.os.Bundle
import android.text.InputType
import android.view.View
import android.view.WindowManager
import android.view.inputmethod.InputMethodManager
import android.widget.ArrayAdapter
import android.widget.Button
import android.widget.EditText
import android.widget.HorizontalScrollView
import android.widget.LinearLayout
import android.widget.Spinner
import android.widget.TextView
import android.widget.Toast
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference

class VncActivity : Activity() {
    private lateinit var screen: VncDisplayView
    private lateinit var profiles: Spinner
    private lateinit var port: EditText
    private lateinit var connect: Button
    private lateinit var status: TextView
    private lateinit var text: EditText
    private lateinit var inputRow: LinearLayout
    private var items: List<ConnectionProfile> = emptyList()
    private var session: VncSession? = null
    private var lastError: String? = null
    private val inputControls = mutableListOf<View>()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_SECURE)
        val root = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(12, 12, 12, 12) }
        setContentView(root)
        status = TextView(this).apply { text = "VNC без включения VPN. Выберите SSH-профиль и обратный VNC-порт." }
        root.addView(status)
        profiles = Spinner(this)
        root.addView(profiles)
        port = EditText(this).apply {
            hint = "Обратный VNC-порт клиентского ПК"
            inputType = InputType.TYPE_CLASS_NUMBER
            setText(savedInstanceState?.getString("port").orEmpty())
        }
        root.addView(port)
        val actions = LinearLayout(this)
        root.addView(actions)
        connect = button(actions, "Подключить VNC") { if (session == null) start() else stop() }
        button(actions, "Журнал") {
            getSystemService(ClipboardManager::class.java).setPrimaryClip(ClipData.newPlainText("Журнал Proxy", ConnectionLog.text()))
            Toast.makeText(this, "Журнал скопирован.", Toast.LENGTH_SHORT).show()
        }
        val controls = LinearLayout(this)
        root.addView(HorizontalScrollView(this).apply { addView(controls) })
        fun control(label: String, action: () -> Unit) { inputControls.add(button(controls, label, action)) }
        control("Вписать") { screen.fit() }
        control("+") { screen.magnify(1.3f) }
        control("-") { screen.magnify(1 / 1.3f) }
        control("Перемещение") {
            screen.panMode = !screen.panMode
            status.text = if (screen.panMode) "Перемещение экрана: касания не передаются мыши." else "Касания управляют мышью."
        }
        control("Правая кнопка") {
            screen.rightClick = true
            screen.panMode = false
            status.text = "Следующее касание — правая кнопка мыши."
        }
        control("Вверх") { screen.scroll(true) }
        control("Вниз") { screen.scroll(false) }
        control("Клавиатура") {
            val keyboard = getSystemService(InputMethodManager::class.java)
            if (inputRow.visibility == View.GONE) {
                inputRow.visibility = View.VISIBLE
                text.requestFocus()
                keyboard.showSoftInput(text, InputMethodManager.SHOW_IMPLICIT)
            } else {
                keyboard.hideSoftInputFromWindow(text.windowToken, 0)
                inputRow.visibility = View.GONE
                screen.requestFocus()
            }
        }
        control("Enter") { press(0xff0d) }
        control("Tab") { press(0xff09) }
        control("Удалить") { press(0xff08) }
        control("Esc") { press(0xff1b) }
        control("Ctrl+Alt+Del") {
            session?.send {
                key(0xffe3, true); key(0xffe9, true); key(0xffff, true)
                key(0xffff, false); key(0xffe9, false); key(0xffe3, false)
            }
        }
        screen = VncDisplayView(this)
        root.addView(screen, LinearLayout.LayoutParams(-1, 0, 1f))
        inputRow = LinearLayout(this).apply { visibility = View.GONE }
        text = EditText(this).apply {
            hint = "Текст для удалённого ПК"
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
            importantForAutofill = View.IMPORTANT_FOR_AUTOFILL_NO
        }
        inputRow.addView(text, LinearLayout.LayoutParams(0, -2, 1f))
        button(inputRow, "Ввести") {
            val value = text.text.toString()
            if (value.length > 4096) {
                Toast.makeText(this, "За один раз можно ввести до 4096 символов.", Toast.LENGTH_SHORT).show()
            } else {
                session?.send { text(value) }
                text.text.clear()
            }
        }
        root.addView(inputRow)
        setInputEnabled(false)
        try {
            items = ProfileRepository(this).load()
            profiles.adapter = ArrayAdapter(this, android.R.layout.simple_spinner_dropdown_item, items)
            val chosen = savedInstanceState?.getString("profile") ?: intent.getStringExtra("profile")
            items.indexOfFirst { it.name == chosen }.takeIf { it >= 0 }?.let(profiles::setSelection)
            connect.isEnabled = items.isNotEmpty()
            if (items.isEmpty()) status.text = "Сначала добавьте SSH-профиль на основном экране Proxy."
        } catch (error: Exception) {
            connect.isEnabled = false
            status.text = "Не удалось загрузить SSH-профили. Проверьте журнал."
            ConnectionLog.append("VNC: ошибка загрузки профилей (${error.javaClass.simpleName}).")
        }
    }

    private fun button(parent: LinearLayout, label: String, action: () -> Unit): Button =
        Button(this).also { it.text = label; it.setOnClickListener { action() }; parent.addView(it) }

    private fun press(symbol: Int) { session?.send { key(symbol, true); key(symbol, false) } }

    private fun setInputEnabled(enabled: Boolean) {
        inputControls.forEach { it.isEnabled = enabled }
        inputRow.isEnabled = enabled
        if (!enabled) inputRow.visibility = View.GONE
    }

    private fun start() {
        val profile = items.getOrNull(profiles.selectedItemPosition) ?: return
        val remotePort = port.text.toString().toIntOrNull()
        if (remotePort == null || remotePort !in 1..65535) {
            Toast.makeText(this, "Укажите обратный VNC-порт от 1 до 65535.", Toast.LENGTH_SHORT).show()
            return
        }
        val current = VncSession()
        session = current
        lastError = null
        connect.text = "Отключить VNC"
        profiles.isEnabled = false
        port.isEnabled = false
        status.text = "Подключение SSH и VNC…"
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        val display = object : RfbDisplay {
            override fun resize(width: Int, height: Int) = render(current) { screen.resize(width, height) }
            override fun pixels(x: Int, y: Int, width: Int, height: Int, colors: IntArray) =
                render(current) { screen.pixels(x, y, width, height, colors) }
            override fun copy(x: Int, y: Int, width: Int, height: Int, sourceX: Int, sourceY: Int) =
                render(current) { screen.copy(x, y, width, height, sourceX, sourceY) }
        }
        Thread({
            try {
                current.run(profile, remotePort, display, {
                    runOnUiThread {
                        if (session === current && !current.isClosed) {
                            screen.session = current
                            profiles.visibility = View.GONE
                            port.visibility = View.GONE
                            setInputEnabled(true)
                            status.text = "VNC подключён: ${profile.name}. VPN не включался."
                        }
                    }
                }, { message ->
                    runOnUiThread { if (session === current) { lastError = message; status.text = message } }
                })
            } finally {
                runOnUiThread { if (session === current) stop() }
            }
        }, "Proxy-VNC").start()
    }

    private fun render(current: VncSession, action: () -> Unit) {
        val done = CountDownLatch(1)
        val failure = AtomicReference<Exception?>()
        runOnUiThread {
            try {
                if (session === current && !current.isClosed) action()
            } catch (error: OutOfMemoryError) {
                failure.set(RfbException("Недостаточно памяти для экрана VNC."))
            } catch (error: Exception) { failure.set(error) }
            finally { done.countDown() }
        }
        while (!done.await(100, TimeUnit.MILLISECONDS)) {
            if (current.isClosed) throw java.util.concurrent.CancellationException()
        }
        failure.get()?.let { throw it }
    }

    private fun stop() {
        val current = session
        session = null
        screen.session = null
        current?.close()
        screen.clear()
        text.text.clear()
        setInputEnabled(false)
        connect.text = "Подключить VNC"
        profiles.isEnabled = true
        port.isEnabled = true
        profiles.visibility = View.VISIBLE
        port.visibility = View.VISIBLE
        status.text = lastError ?: "VNC отключён."
        window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
    }

    override fun onSaveInstanceState(outState: Bundle) {
        outState.putString("port", port.text.toString())
        outState.putString("profile", items.getOrNull(profiles.selectedItemPosition)?.name)
        super.onSaveInstanceState(outState)
    }

    override fun onStop() {
        stop()
        super.onStop()
    }
}
