package io.github.ababoshin.proxy

import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.util.zip.Inflater

internal class RfbException(message: String) : IOException(message)

internal interface RfbDisplay {
    fun resize(width: Int, height: Int)
    fun pixels(x: Int, y: Int, width: Int, height: Int, colors: IntArray)
    fun copy(x: Int, y: Int, width: Int, height: Int, sourceX: Int, sourceY: Int)
}

internal class RfbClient(input: InputStream, output: OutputStream, private val display: RfbDisplay) : AutoCloseable {
    private val input = DataInputStream(input)
    private val output = DataOutputStream(output)
    private val outputLock = Any()
    private val inflater = Inflater()
    @Volatile private var width = 0
    @Volatile private var height = 0

    fun handshake() {
        val version = ByteArray(12).also(input::readFully)
        if (!version.contentEquals("RFB 003.008\n".toByteArray(Charsets.US_ASCII)))
            throw RfbException("Требуется VNC RFB 3.8. Укажите обратный VNC-порт Proxy.")
        write { write(version) }
        val count = input.readUnsignedByte()
        if (count == 0) throw RfbException("Сервер отклонил VNC-подключение.")
        val methods = ByteArray(count).also(input::readFully)
        if (1.toByte() !in methods)
            throw RfbException("Этот VNC-порт требует дополнительного входа. Укажите обратный VNC-порт Proxy.")
        write { writeByte(1) }
        if (input.readInt() != 0) throw RfbException("Сервер отклонил вход VNC.")
        write { writeByte(1) } // Shared desktop: do not disconnect other viewers.
        val w = input.readUnsignedShort()
        val h = input.readUnsignedShort()
        input.readFully(ByteArray(16))
        discard(input.readInt(), 65536)
        resize(w, h)
        write {
            writeByte(0); write(ByteArray(3))
            writeByte(32); writeByte(24); writeByte(0); writeByte(1)
            repeat(3) { writeShort(255) }
            writeByte(16); writeByte(8); writeByte(0); write(ByteArray(3))
            writeByte(2); writeByte(0); writeShort(4)
            writeInt(1); writeInt(6); writeInt(0); writeInt(-223)
        }
        request(false)
    }

    fun readMessage() {
        when (input.readUnsignedByte()) {
            0 -> {
                input.readUnsignedByte()
                val count = input.readUnsignedShort()
                if (count > 4096) throw RfbException("Слишком много прямоугольников VNC.")
                var resized = false
                repeat(count) {
                    val x = input.readUnsignedShort()
                    val y = input.readUnsignedShort()
                    val w = input.readUnsignedShort()
                    val h = input.readUnsignedShort()
                    when (val encoding = input.readInt()) {
                        -223 -> {
                            if (x != 0 || y != 0) throw RfbException("Некорректное изменение размера VNC.")
                            resize(w, h)
                            resized = true
                        }
                        0, 6 -> {
                            rectangle(x, y, w, h)
                            val bytes = ByteArray(w * h * 4)
                            if (encoding == 0) input.readFully(bytes) else inflate(bytes)
                            val colors = IntArray(w * h) { index ->
                                val offset = index * 4
                                (0xff shl 24) or ((bytes[offset + 2].toInt() and 255) shl 16) or
                                    ((bytes[offset + 1].toInt() and 255) shl 8) or (bytes[offset].toInt() and 255)
                            }
                            display.pixels(x, y, w, h, colors)
                        }
                        1 -> {
                            rectangle(x, y, w, h)
                            val sourceX = input.readUnsignedShort()
                            val sourceY = input.readUnsignedShort()
                            rectangle(sourceX, sourceY, w, h)
                            display.copy(x, y, w, h, sourceX, sourceY)
                        }
                        else -> throw RfbException("Сервер выбрал неподдерживаемое кодирование VNC ($encoding).")
                    }
                }
                request(!resized)
            }
            2 -> Unit // Bell does not carry a payload.
            3 -> {
                input.readFully(ByteArray(3))
                discard(input.readInt(), 1024 * 1024)
            }
            else -> throw RfbException("Получено неподдерживаемое сообщение VNC.")
        }
    }

    fun pointer(x: Int, y: Int, buttons: Int) = write {
        require(x >= 0 && y >= 0 && buttons in 0..255)
        writeByte(5); writeByte(buttons)
        writeShort(x.coerceAtMost(width - 1)); writeShort(y.coerceAtMost(height - 1))
    }

    fun key(keysym: Int, down: Boolean) = write {
        writeByte(4); writeByte(if (down) 1 else 0); writeShort(0); writeInt(keysym)
    }

    fun text(text: String) {
        text.codePoints().forEach { value ->
            val keysym = when (value) {
                10, 13 -> 0xff0d
                9 -> 0xff09
                8 -> 0xff08
                in 32..126, in 160..255 -> value
                else -> value or 0x01000000
            }
            key(keysym, true)
            key(keysym, false)
        }
    }

    private fun resize(w: Int, h: Int) {
        if (w !in 1..4096 || h !in 1..4096 || w.toLong() * h > 8_388_608)
            throw RfbException("Экран VNC слишком велик: предел 4096 по стороне и 8 мегапикселей.")
        width = w
        height = h
        display.resize(w, h)
    }

    private fun rectangle(x: Int, y: Int, w: Int, h: Int) {
        if (w <= 0 || h <= 0 || x + w > width || y + h > height)
            throw RfbException("Прямоугольник VNC выходит за границы экрана.")
    }

    private fun inflate(bytes: ByteArray) {
        val length = input.readInt()
        if (length !in 1..33_558_528) throw RfbException("Некорректный размер сжатого блока VNC.")
        if (!inflater.needsInput()) throw RfbException("Незавершённый сжатый блок VNC.")
        if (inflater.finished()) inflater.reset()
        inflater.setInput(ByteArray(length).also(input::readFully))
        var offset = 0
        while (offset < bytes.size) {
            val count = inflater.inflate(bytes, offset, bytes.size - offset)
            if (count == 0) throw RfbException("Неполный сжатый кадр VNC.")
            offset += count
        }
        val extra = ByteArray(1)
        if (inflater.inflate(extra) != 0 || !inflater.needsInput())
            throw RfbException("Размер сжатого кадра VNC не совпадает с прямоугольником.")
    }

    private fun discard(length: Int, maximum: Int) {
        if (length !in 0..maximum) throw RfbException("Слишком длинное сообщение VNC.")
        val buffer = ByteArray(minOf(length, 4096))
        var remaining = length
        while (remaining > 0) {
            val count = minOf(remaining, buffer.size)
            input.readFully(buffer, 0, count)
            remaining -= count
        }
    }

    private fun request(incremental: Boolean) = write {
        writeByte(3); writeByte(if (incremental) 1 else 0)
        writeShort(0); writeShort(0); writeShort(width); writeShort(height)
    }

    private fun write(action: DataOutputStream.() -> Unit) = synchronized(outputLock) {
        output.action()
        output.flush()
    }

    override fun close() { inflater.end() }
}
