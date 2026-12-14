package com.syncsamurai.agent

import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RectF
import android.view.View
import android.view.animation.Animation
import android.view.animation.LinearInterpolator
import android.view.animation.RotateAnimation

/** The busy mark: two neon green arrows chasing each other round a circle. */
class ChaseArrows(context: Context) : View(context) {
    private val paint = Paint(Paint.ANTI_ALIAS_FLAG)
    private val oval = RectF(2.5f, 2.5f, 13.5f, 13.5f)
    private val heads = Path().apply {
        moveTo(15.2f, 3.85f); lineTo(14.36f, 8.02f); lineTo(10.34f, 6.65f); close()
        moveTo(0.8f, 12.15f); lineTo(1.64f, 7.98f); lineTo(5.66f, 9.35f); close()
    }

    override fun onDraw(canvas: Canvas) {
        canvas.scale(width / 16f, height / 16f) // drawn on a 16 by 16 grid
        fun arcs(colour: Int, thick: Float) {
            paint.style = Paint.Style.STROKE; paint.color = colour; paint.strokeWidth = thick
            canvas.drawArc(oval, 200f, 130f, false, paint)
            canvas.drawArc(oval, 20f, 130f, false, paint)
        }
        arcs(EDGE, 3.8f)
        arcs(NEON, 2.2f)
        paint.style = Paint.Style.FILL; paint.color = NEON
        canvas.drawPath(heads, paint)
    }

    /** Turns while it is shown. */
    fun show(busy: Boolean) {
        visibility = if (busy) VISIBLE else GONE
        if (!busy) clearAnimation()
        else if (animation == null) startAnimation(RotateAnimation(0f, 360f, Animation.RELATIVE_TO_SELF, 0.5f, Animation.RELATIVE_TO_SELF, 0.5f)
            .apply { duration = 900; repeatCount = Animation.INFINITE; interpolator = LinearInterpolator() })
    }

    private companion object {
        val NEON = Color.parseColor("#39FF14")
        val EDGE = Color.parseColor("#127A00")
    }
}
