package com.syncsamurai.agent

import org.junit.Assert.assertEquals
import org.junit.Test

class ActiveRunTest {
    private fun file(job: String, folder: String, name: String, state: Int = ActiveRun.WAITING) =
        ActiveRun.Item(job, folder, name).also { it.state = state }

    private val files = listOf(
        file("A", "", "root"), file("A", "x", "x1", ActiveRun.DONE), file("A", "x/deep/er", "d1", ActiveRun.DONE),
        file("B", "y", "y1", ActiveRun.DONE), file("B", "y", "y2", ActiveRun.COPYING), file("B", "y", "y3"), file("B", "z", "z1"),
    )

    private fun draw(current: ActiveRun.Item? = null, vararg closed: String) =
        ActiveRun.build(files, closed.toSet(), current).joinToString(" ") { if (it.file != null) it.name else if (it.open) "[${it.name}]" else "(${it.name})" }

    @Test fun foldersSitInsideOneAnother() = assertEquals("[A] root [x] [deep] [er] d1 x1 [B] [y] y1 y2 y3 [z] z1", draw())

    @Test fun aClosedFolderOrJobHidesWhatIsInIt() = assertEquals("[A] root [x] (deep) x1 (B)", draw(null, "A\nx/deep", "B"))

    @Test fun theFileBeingCopiedIsBroughtToTheTop() = assertEquals("[B] [y] y2 y3 y1 [z] z1 [A] root [x] [deep] [er] d1 x1", draw(files[4]))
}
