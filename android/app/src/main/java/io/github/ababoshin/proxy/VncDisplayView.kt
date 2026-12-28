package io.github.ababoshin.proxy

import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Rect
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.ScaleGestureDetector
import android.view.View
import kotlin.math.min
import kotlin.math.max

internal class VncDisplayView(context: Context) : View(context), RfbDisplay {
    var session: VncSession? = null
    var panMode = false
    var rightClick = false
    private var bitmap: Bitmap? = null
    private val paint = Paint(Paint.FILTER_BITMAP_FLAG)
    private var scale = 1f
    private var offsetX = 0f
    private var offsetY = 0f
    private var lastX = 0f
    private var lastY = 0f
    private var buttons = 0
    private var touching = false
    private var multitouch = false
    private val pressedKeys = mutableMapOf<Int, Int>()
    private val zoom = ScaleGestureDetector(context, object : ScaleGestureDetector.SimpleOnScaleGestureListener() {
        override fun onScale(detector: ScaleGestureDetector): Boolean {
            changeScale(detector.scaleFactor, detector.focusX, detector.focusY)
            return true
        }
    })

    init {
        setBackgroundColor(Color.DKGRAY)
        isFocusableInTouchMode = true
        contentDescription = "Удалённый экран VNC. Касание — мышь; масштаб — двумя пальцами."
    }

    override fun resize(width: Int, height: Int) {
        releasePointer()
        val next = try { Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888) }
        catch (error: OutOfMemoryError) { throw RfbException("Недостаточно памяти для экрана VNC.") }
        bitmap?.recycle()
        bitmap = next
        fit()
    }

    override fun pixels(x: Int, y: Int, width: Int, height: Int, colors: IntArray) {
        checkNotNull(bitmap).setPixels(colors, 0, width, x, y, width, height)
        invalidate()
    }

    override fun copy(x: Int, y: Int, width: Int, height: Int, sourceX: Int, sourceY: Int) {
        val colors = IntArray(width * height)
        checkNotNull(bitmap).getPixels(colors, 0, width, sourceX, sourceY, width, height)
        pixels(x, y, width, height, colors)
    }

    fun clear() {
        releasePointer()
        pressedKeys.clear()
        bitmap?.recycle()
        bitmap = null
        invalidate()
    }

    fun fit() {
        val image = bitmap ?: return
        if (width <= 0 || height <= 0) return
        scale = min(width.toFloat() / image.width, height.toFloat() / image.height)
        offsetX = (width - image.width * scale) / 2
        offsetY = (height - image.height * scale) / 2
        invalidate()
    }

    fun magnify(factor: Float) = changeScale(factor, width / 2f, height / 2f)

    private fun changeScale(factor: Float, focusX: Float, focusY: Float) {
        val image = bitmap ?: return
        val minimum = min(width.toFloat() / image.width, height.toFloat() / image.height)
        val next = (scale * factor).coerceIn(minimum, max(5f, minimum))
        offsetX = focusX - (focusX - offsetX) * next / scale
        offsetY = focusY - (focusY - offsetY) * next / scale
        scale = next
        invalidate()
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) = fit()

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        bitmap?.let {
            canvas.save()
            canvas.translate(offsetX, offsetY)
            canvas.scale(scale, scale)
            canvas.drawBitmap(it, 0f, 0f, paint)
            canvas.restore()
        }
    }

    override fun onTouchEvent(event: MotionEvent): Boolean {
        if (bitmap == null || session == null) return false
        zoom.onTouchEvent(event)
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                requestFocus()
                touching = true
                multitouch = false
                lastX = event.x
                lastY = event.y
                buttons = if (panMode) 0 else if (rightClick) 4 else 1
                if (!panMode) pointer(event.x, event.y, buttons)
            }
            MotionEvent.ACTION_POINTER_DOWN -> {
                releasePointer()
                multitouch = true
                lastX = event.x
                lastY = event.y
            }
            MotionEvent.ACTION_MOVE -> {
                if (panMode || multitouch) {
                    if (!zoom.isInProgress) {
                        offsetX += event.x - lastX
                        offsetY += event.y - lastY
                        invalidate()
                    }
                } else if (touching) pointer(event.x, event.y, buttons)
                lastX = event.x
                lastY = event.y
            }
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                if (buttons != 0) pointer(event.x, event.y, 0)
                buttons = 0
                touching = false
                if (event.actionMasked == MotionEvent.ACTION_UP) {
                    rightClick = false
                    performClick()
                }
            }
        }
        return true
    }

    override fun performClick(): Boolean { super.performClick(); return true }

    private fun pointer(x: Float, y: Float, mask: Int) {
        val image = bitmap ?: return
        val remoteX = ((x - offsetX) / scale).toInt().coerceIn(0, image.width - 1)
        val remoteY = ((y - offsetY) / scale).toInt().coerceIn(0, image.height - 1)
        session?.send { pointer(remoteX, remoteY, mask) }
    }

    fun scroll(up: Boolean) {
        pointer(width / 2f, height / 2f, if (up) 8 else 16)
        pointer(width / 2f, height / 2f, 0)
    }

    private fun releasePointer() {
        if (buttons != 0) pointer(lastX, lastY, 0)
        buttons = 0
    }

    override fun onKeyDown(keyCode: Int, event: KeyEvent): Boolean = keyboard(event, true) || super.onKeyDown(keyCode, event)
    override fun onKeyUp(keyCode: Int, event: KeyEvent): Boolean = keyboard(event, false) || super.onKeyUp(keyCode, event)

    override fun onFocusChanged(gainFocus: Boolean, direction: Int, previouslyFocusedRect: Rect?) {
        if (!gainFocus) {
            releasePointer()
            pressedKeys.values.forEach { symbol -> session?.send { key(symbol, false) } }
            pressedKeys.clear()
        }
        super.onFocusChanged(gainFocus, direction, previouslyFocusedRect)
    }

    private fun keyboard(event: KeyEvent, down: Boolean): Boolean {
        val target = session ?: return false
        val symbol = pressedKeys[event.keyCode] ?: when (event.keyCode) {
            KeyEvent.KEYCODE_ENTER -> 0xff0d
            KeyEvent.KEYCODE_DEL -> 0xff08
            KeyEvent.KEYCODE_FORWARD_DEL -> 0xffff
            KeyEvent.KEYCODE_TAB -> 0xff09
            KeyEvent.KEYCODE_ESCAPE -> 0xff1b
            KeyEvent.KEYCODE_DPAD_LEFT -> 0xff51
            KeyEvent.KEYCODE_DPAD_UP -> 0xff52
            KeyEvent.KEYCODE_DPAD_RIGHT -> 0xff53
            KeyEvent.KEYCODE_DPAD_DOWN -> 0xff54
            KeyEvent.KEYCODE_CTRL_LEFT -> 0xffe3
            KeyEvent.KEYCODE_CTRL_RIGHT -> 0xffe4
            KeyEvent.KEYCODE_ALT_LEFT -> 0xffe9
            KeyEvent.KEYCODE_ALT_RIGHT -> 0xffea
            KeyEvent.KEYCODE_SHIFT_LEFT -> 0xffe1
            KeyEvent.KEYCODE_SHIFT_RIGHT -> 0xffe2
            else -> {
                val value = event.getUnicodeChar(event.metaState and KeyEvent.META_CTRL_MASK.inv())
                if (value == 0) return false
                if (value <= 255) value else value or 0x01000000
            }
        }
        if (down) pressedKeys[event.keyCode] = symbol else pressedKeys.remove(event.keyCode)
        target.send { key(symbol, down) }
        return true
    }
}
