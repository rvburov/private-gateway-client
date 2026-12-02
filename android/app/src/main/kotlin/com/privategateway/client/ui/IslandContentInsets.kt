package com.privategateway.client.ui

import androidx.compose.runtime.Composable
import androidx.compose.runtime.Stable
import androidx.compose.runtime.compositionLocalOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.unit.Dp
import com.privategateway.client.ui.theme.PgLayout
import com.privategateway.client.ui.theme.PgSpace

/** Нижний резерв прокрутки: выступ островка, его поля, системная навигация и зазор до содержимого. */
internal val LocalIslandContentPadding = compositionLocalOf { PgLayout.ScrollBottomPadding }

/** Размер внешнего контейнера Island уже включает navigationBars inset; второй раз его не прибавляем. */
@Stable
internal class IslandContentInsets {
    private var heightPx by mutableIntStateOf(0)

    val bottomPadding: Dp
        @Composable get() = maxOf(PgLayout.ScrollBottomPadding, with(LocalDensity.current) { heightPx.toDp() } + PgSpace.L)

    val measure: Modifier = Modifier.onSizeChanged { heightPx = it.height }
}

@Composable
internal fun rememberIslandContentInsets(): IslandContentInsets {
    return remember { IslandContentInsets() }
}
