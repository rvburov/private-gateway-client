package com.privategateway.client.ui

import android.content.Context
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.requiredSize
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.semantics.SemanticsProperties
import androidx.compose.ui.test.SemanticsNodeInteraction
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.assertIsFocused
import androidx.compose.ui.test.assertIsNotDisplayed
import androidx.compose.ui.test.assertIsNotFocused
import androidx.compose.ui.test.hasAnyAncestor
import androidx.compose.ui.test.hasScrollAction
import androidx.compose.ui.test.hasTestTag
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollTo
import androidx.compose.ui.test.performSemanticsAction
import androidx.compose.ui.unit.Density
import androidx.compose.ui.unit.dp
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.privategateway.client.R
import com.privategateway.client.core.servers.ProxyProtocol
import com.privategateway.client.core.servers.ServerItem
import com.privategateway.client.core.servers.ServerListQuery
import com.privategateway.client.core.servers.TransportKind
import com.privategateway.client.core.servers.TransportSecurity
import com.privategateway.client.core.settings.TunnelSettings
import com.privategateway.client.core.vpn.TunnelState
import com.privategateway.client.core.vpn.TunnelStatus
import com.privategateway.client.inspect.CheckUi
import com.privategateway.client.inspect.PhoneHints
import com.privategateway.client.ui.check.CheckScreen
import com.privategateway.client.ui.servers.ServersActions
import com.privategateway.client.ui.servers.ServersScreen
import com.privategateway.client.ui.settings.SettingsScreen
import com.privategateway.client.ui.theme.PgBackground
import com.privategateway.client.ui.theme.PgSpace
import com.privategateway.client.ui.theme.PgTheme
import com.privategateway.client.vpn.JournalEntry
import com.privategateway.client.vpn.JournalLevel
import kotlin.test.assertEquals
import kotlin.test.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode

/** Реальные экраны вместе с островком: одной видимости отдельного SettingsScreen недостаточно для проверки перекрытия. */
@RunWith(AndroidJUnit4::class)
@Config(qualifiers = "w384dp-h832dp")
@GraphicsMode(GraphicsMode.Mode.NATIVE)
class IslandContentInsetsTest {
    @get:Rule
    val compose = createComposeRule()

    private val context = ApplicationProvider.getApplicationContext<Context>()
    private val servers = (1..24).map {
        ServerItem("s$it", "Server $it", "NL", ProxyProtocol.Vless, TransportSecurity.Reality, TransportKind.Tcp, 443)
    }
    private val ui = MainUi(
        servers = servers,
        selectedId = "s1",
        status = TunnelStatus(TunnelState.Connected, serverId = "s1", since = 1L),
    )
    private val actions = ServersActions({}, {}, {}, {}, {}, {}, {}, {}, {})
    private val check = CheckUi(
        hints = PhoneHints(),
        journal = (1..12).map { JournalEntry(it.toLong(), JournalLevel.Info, "event $it") },
    )

    private data class Case(val navigationDp: Int, val fontScale: Float, val heightDp: Int = 720)

    @Test
    fun `settings footer stays above the entire island at maximum scroll`() = verify(Tab.Settings)

    @Test
    fun `servers final note stays above the entire island at maximum scroll`() = verify(Tab.Servers)

    @Test
    fun `check journal stays above the entire island at maximum scroll`() = verify(Tab.Check)

    @Test
    fun `filter actions scroll above the shield in a short window`() {
        compose.setContent { ScreenWithIsland(Tab.Servers, Case(48, 1.3f, 320)) }
        val search = compose.onNodeWithTag("servers.search")
        search.performSemanticsAction(SemanticsActions.RequestFocus) { it() }
        search.assertIsFocused()
        compose.onNodeWithTag("servers.filter").performClick()
        search.assertIsNotFocused()
        val done = compose.onNodeWithTag("filter.done")
        done.assertIsNotDisplayed()
        done.performScrollTo().assertIsDisplayed()
        val button = done.fetchSemanticsNode()
        val island = compose.onNodeWithTag("island.integration").fetchSemanticsNode()
        assertEquals(button.size.height.toFloat(), button.boundsInRoot.height, 1f, "Кнопка видна целиком")
        assertTrue(button.boundsInRoot.bottom <= island.boundsInRoot.top - with(compose.density) { PgSpace.L.toPx() } + 1f)
        done.performClick()
        compose.onNodeWithTag("servers.filter.panel").assertDoesNotExist()
    }

    private fun verify(tab: Tab) {
        val cases = listOf(24, 48).flatMap { navigation -> listOf(1f, 1.3f, 1.6f).map { Case(navigation, it) } } +
            if (tab == Tab.Servers) listOf(Case(48, 1f, 320)) else emptyList()
        var current by mutableStateOf(cases.first())
        compose.setContent {
            // Меняются реальные размеры текста и navigation inset, а не только число, которое ожидает assertion.
            key(current) { ScreenWithIsland(tab, current) }
        }

        cases.forEach { case ->
            compose.runOnIdle { current = case }
            compose.waitForIdle()
            val scroll = when (tab) {
                Tab.Settings -> compose.onNodeWithTag("settings")
                Tab.Servers -> compose.onNodeWithTag("servers.list")
                else -> compose.onNode(hasScrollAction() and hasAnyAncestor(hasTestTag("check")))
            }
            scrollToEnd(scroll)

            val terminal = when (tab) {
                Tab.Settings -> compose.onNodeWithTag("settings.footer")
                Tab.Servers -> compose.onNodeWithText(context.getString(R.string.servers_note))
                else -> compose.onNodeWithTag("check.journal")
            }
            terminal.assertIsDisplayed()
            val last = terminal.fetchSemanticsNode()
            val lastBounds = last.boundsInRoot
            if (tab == Tab.Servers) {
                assertEquals(last.size.height.toFloat(), lastBounds.height, 1f, "$case: примечание не должно уходить под шапку")
            }
            val islandBounds = compose.onNodeWithTag("island.integration").fetchSemanticsNode().boundsInRoot
            val powerBounds = compose.onNodeWithTag("power").fetchSemanticsNode().boundsInRoot
            val gap = with(compose.density) { PgSpace.L.toPx() }
            assertTrue(lastBounds.height > 0f, "$tab $case: конечный блок не измерен")
            assertTrue(
                lastBounds.bottom <= islandBounds.top - gap + 1f,
                "$tab $case: конечный блок $lastBounds попал в область островка $islandBounds или его зазор $gap",
            )
            assertTrue(
                lastBounds.bottom <= powerBounds.top - gap + 1f,
                "$tab $case: конечный блок $lastBounds перекрыт кнопкой $powerBounds",
            )
        }
    }

    private fun scrollToEnd(node: SemanticsNodeInteraction) {
        node.performSemanticsAction(SemanticsActions.ScrollBy) { it(0f, 100_000f) }
        compose.waitForIdle()
        val before = node.fetchSemanticsNode().config[SemanticsProperties.VerticalScrollAxisRange].value()
        node.performSemanticsAction(SemanticsActions.ScrollBy) { it(0f, 1_000f) }
        compose.waitForIdle()
        val after = node.fetchSemanticsNode().config[SemanticsProperties.VerticalScrollAxisRange].value()
        assertEquals(before, after, 0.01f, "Проверка должна выполняться после полной прокрутки, а не при первом появлении блока")
    }

    @Composable
    private fun ScreenWithIsland(tab: Tab, case: Case) {
        val density = LocalDensity.current
        CompositionLocalProvider(LocalDensity provides Density(density.density, case.fontScale)) {
            PgTheme {
                val insets = rememberIslandContentInsets()
                CompositionLocalProvider(LocalIslandContentPadding provides insets.bottomPadding) {
                    Box(Modifier.requiredSize(384.dp, case.heightDp.dp)) {
                        PgBackground {
                            when (tab) {
                                Tab.Settings -> SettingsScreen("26.10.21", {}, {}, TunnelSettings(), {})
                                Tab.Servers -> ServersScreen(ui, ServerListQuery(), actions)
                                else -> CheckScreen(ui, "26.10.21", {}, check)
                            }
                            Island(
                                tab,
                                TunnelState.Connected,
                                hasServer = true,
                                onTab = {},
                                onPower = {},
                                modifier = Modifier.align(Alignment.BottomCenter).then(insets.measure).testTag("island.integration"),
                                navigationInsets = WindowInsets(bottom = case.navigationDp.dp),
                            )
                        }
                    }
                }
            }
        }
    }
}
