package io.github.ababoshin.proxy

import org.junit.Assert.*
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.util.zip.Deflater

class RfbClientTest {
    private class Display : RfbDisplay {
        var width = 0
        var height = 0
        var colors = IntArray(0)
        override fun resize(width: Int, height: Int) {
            this.width = width; this.height = height
            colors = IntArray(width * height)
        }
        override fun pixels(x: Int, y: Int, width: Int, height: Int, colors: IntArray) {
            repeat(height) { row -> colors.copyInto(this.colors, (y + row) * this.width + x, row * width, (row + 1) * width) }
        }
        override fun copy(x: Int, y: Int, width: Int, height: Int, sourceX: Int, sourceY: Int) {
            val pixels = IntArray(width * height) { colors[(sourceY + it / width) * this.width + sourceX + it % width] }
            pixels(x, y, width, height, pixels)
        }
    }

    private fun server(width: Int = 2, height: Int = 1, frames: DataOutputStream.() -> Unit = {}): ByteArray =
        ByteArrayOutputStream().also { bytes ->
            DataOutputStream(bytes).apply {
                write("RFB 003.008\n".toByteArray())
                writeByte(1); writeByte(1); writeInt(0)
                writeShort(width); writeShort(height); write(ByteArray(16)); writeInt(0)
                frames()
            }
        }.toByteArray()

    private fun DataOutputStream.rectangle(x: Int, y: Int, width: Int, height: Int, encoding: Int) {
        writeByte(0); writeByte(0); writeShort(1)
        writeShort(x); writeShort(y); writeShort(width); writeShort(height); writeInt(encoding)
    }

    @Test
    fun negotiatesWindowsProxyAndDecodesRawAndOverlappingCopyRect() {
        val input = server {
            rectangle(0, 0, 2, 1, 0)
            write(byteArrayOf(0, 0, -1, 0, 0, -1, 0, 0))
            rectangle(1, 0, 1, 1, 1); writeShort(0); writeShort(0)
        }
        val output = ByteArrayOutputStream()
        val display = Display()
        RfbClient(ByteArrayInputStream(input), output, display).use { client ->
            client.handshake()
            client.readMessage()
            assertArrayEquals(intArrayOf(0xffff0000.toInt(), 0xff00ff00.toInt()), display.colors)
            client.readMessage()
            assertArrayEquals(intArrayOf(0xffff0000.toInt(), 0xffff0000.toInt()), display.colors)
        }
        val sent = DataInputStream(ByteArrayInputStream(output.toByteArray()))
        assertEquals("RFB 003.008\n", String(ByteArray(12).also(sent::readFully)))
        assertEquals(1, sent.readUnsignedByte())
        assertEquals(1, sent.readUnsignedByte())
        assertEquals(0, sent.readUnsignedByte()); sent.skipBytes(3)
        assertEquals(32, sent.readUnsignedByte()); assertEquals(24, sent.readUnsignedByte())
        assertEquals(0, sent.readUnsignedByte()); assertEquals(1, sent.readUnsignedByte())
        repeat(3) { assertEquals(255, sent.readUnsignedShort()) }
        assertEquals(16, sent.readUnsignedByte()); assertEquals(8, sent.readUnsignedByte()); assertEquals(0, sent.readUnsignedByte())
    }

    @Test
    fun decodesZlibAcrossPersistentCompressedRectangles() {
        val compressor = Deflater()
        try {
            fun compressed(bytes: ByteArray): ByteArray {
                compressor.setInput(bytes)
                val output = ByteArray(128)
                val count = compressor.deflate(output, 0, output.size, Deflater.SYNC_FLUSH)
                return output.copyOf(count)
            }
            val first = compressed(byteArrayOf(0, 0, -1, 0))
            val second = compressed(byteArrayOf(-1, 0, 0, 0))
            val input = server(1) {
                rectangle(0, 0, 1, 1, 6); writeInt(first.size); write(first)
                rectangle(0, 0, 1, 1, 6); writeInt(second.size); write(second)
            }
            val display = Display()
            RfbClient(ByteArrayInputStream(input), ByteArrayOutputStream(), display).use {
                it.handshake(); it.readMessage()
                assertEquals(0xffff0000.toInt(), display.colors.single())
                it.readMessage()
                assertEquals(0xff0000ff.toInt(), display.colors.single())
            }
        } finally { compressor.end() }
    }

    @Test
    fun handlesDesktopResizeAndSendsAFullRefreshAndClampsQueuedPointerInput() {
        val display = Display()
        val output = ByteArrayOutputStream()
        RfbClient(ByteArrayInputStream(server { rectangle(0, 0, 1, 1, -223) }), output, display).use {
            it.handshake()
            output.reset()
            it.readMessage()
            assertEquals(1, display.width)
            val request = DataInputStream(ByteArrayInputStream(output.toByteArray()))
            assertEquals(3, request.readUnsignedByte())
            assertEquals(0, request.readUnsignedByte())
            output.reset()
            it.pointer(500, 300, 1)
            val pointer = DataInputStream(ByteArrayInputStream(output.toByteArray()))
            assertEquals(5, pointer.readUnsignedByte()); assertEquals(1, pointer.readUnsignedByte())
            assertEquals(0, pointer.readUnsignedShort()); assertEquals(0, pointer.readUnsignedShort())
        }
    }

    @Test
    fun encodesCyrillicKeyboardAndEnterWithoutLosingUnicode() {
        val output = ByteArrayOutputStream()
        RfbClient(ByteArrayInputStream(server()), output, Display()).use {
            it.handshake(); output.reset()
            it.text("Я\n")
            val input = DataInputStream(ByteArrayInputStream(output.toByteArray()))
            for (symbol in listOf(0x0100042f, 0xff0d)) {
                for (down in listOf(1, 0)) {
                    assertEquals(4, input.readUnsignedByte()); assertEquals(down, input.readUnsignedByte())
                    assertEquals(0, input.readUnsignedShort()); assertEquals(symbol, input.readInt())
                }
            }
        }
    }

    @Test
    fun rejectsAdditionalAuthenticationInsteadOfPretendingToConnect() {
        val wire = "RFB 003.008\n".toByteArray() + byteArrayOf(1, 2)
        RfbClient(ByteArrayInputStream(wire), ByteArrayOutputStream(), Display()).use {
            assertThrows(RfbException::class.java) { it.handshake() }
        }
    }

    @Test
    fun boundsFramebufferAllocationsAndRejectsOutOfBoundsRectangles() {
        RfbClient(ByteArrayInputStream(server(65535, 65535)), ByteArrayOutputStream(), Display()).use {
            assertThrows(RfbException::class.java) { it.handshake() }
        }
        RfbClient(ByteArrayInputStream(server { rectangle(1, 0, 2, 1, 0) }), ByteArrayOutputStream(), Display()).use {
            it.handshake()
            assertThrows(RfbException::class.java) { it.readMessage() }
        }
        RfbClient(ByteArrayInputStream(server { rectangle(0, 0, 1, 1, 6); writeInt(Int.MAX_VALUE) }),
            ByteArrayOutputStream(), Display()).use {
            it.handshake()
            assertThrows(RfbException::class.java) { it.readMessage() }
        }
    }
}
