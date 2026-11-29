package com.privategateway.client.ui

import android.content.Context
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.privategateway.client.BuildConfig
import com.privategateway.client.R
import com.privategateway.client.core.inspect.PhoneNetwork
import com.privategateway.client.core.inspect.PhoneNetworkKind
import com.privategateway.client.core.settings.DnsChoice
import com.privategateway.client.core.settings.TunnelSettings
import com.privategateway.client.core.text.SecretMasker
import com.privategateway.client.core.vpn.TunnelState
import com.privategateway.client.core.vpn.TunnelStatus
import com.privategateway.client.inspect.CheckUi
import com.privategateway.client.inspect.PhoneHints
import com.privategateway.client.ui.check.CheckReport
import com.privategateway.client.ui.check.DelayRows
import com.privategateway.client.ui.check.JournalText
import com.privategateway.client.ui.check.ReportAnonymizer
import com.privategateway.client.vpn.JournalEntry
import com.privategateway.client.vpn.JournalLevel
import com.privategateway.client.vpn.TunnelJournal
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertTrue
import org.junit.Test
import org.junit.runner.RunWith

/** Обезличенный отчет «Проверки»: метки вместо публичных адресов, без реального IP и секретов, те же строки, что на экране. */
@RunWith(AndroidJUnit4::class)
class CheckReportTest {
    private val context = ApplicationProvider.getApplicationContext<Context>()

    @Test
    fun `anonymizer labels public addresses and keeps the local ones`() {
        val anonymizer = ReportAnonymizer("адрес")
        val line = "v6 2001:db8::23/64 exit 203.0.113.24 then 203.0.113.24 and 198.51.100.7, lan 192.168.1.10, dns 1.1.1.1, " +
            "route 128.0.0.0/1, at 15:42:12, mac 02:00:00:aa:bb:cc, link vless://abc@host:443"
        assertEquals(
            "v6 [адрес-1]/64 exit [адрес-2] then [адрес-2] and [адрес-3], lan 192.168.1.10, dns 1.1.1.1, " +
                "route 128.0.0.0/1, at 15:42:12, mac [MAC], link vless://" + SecretMasker.HIDDEN,
            anonymizer.clean(line),
        )
        // Один адрес — одна метка во всем отчете.
        assertEquals("[адрес-2]", anonymizer.clean("203.0.113.24"))
        assertTrue(ReportAnonymizer.keep(byteArrayOf(10, 0, 0, 1)))
        assertFalse(ReportAnonymizer.keep(byteArrayOf(192.toByte(), 0, 2, 1)))
    }

    @Test
    fun `report has the screen rows without the real ip and secrets`() {
        val ui = MainUi(status = TunnelStatus(), ip = WebIp(direct = "198.51.100.7"))
        val journal = TunnelJournal()
        journal.info("connect  mode=vpn")
        journal.error("core: failed vless://11111111-2222-3333-4444-555555555555@203.0.113.9:443")
        val check = CheckUi(hints = PhoneHints(proxy = "192.168.1.1:3128"), journal = journal.entries.value)
        val wifi = PhoneNetwork(
            PhoneNetworkKind.Wifi, "wlan0", isDefault = true, addresses = listOf("192.168.1.23/24", "2001:db8::23/64"), gateways = listOf("192.168.1.1"),
            dns = listOf("192.168.1.1"), privateDns = null, mtu = 1500, metered = false, validated = true, captive = false,
        )
        val report = CheckReport.build(context, ui, check, listOf(wifi), "26.10.21", TunnelSettings(), "en")
        val lines = report.lines()

        assertEquals(context.getString(R.string.diag_report_title, BuildConfig.VERSION_NAME), lines.first())
        assertTrue(context.getString(R.string.diag_report_checks) in lines)
        assertTrue(
            "  [" + context.getString(R.string.diag_exit_ip_off_chip) + "] " + context.getString(R.string.diag_exit_ip_title) + " — " +
                context.getString(R.string.diag_exit_ip_off, "***") in lines,
            report,
        )
        assertTrue(
            "  [" + context.getString(R.string.diag_hinder_chip_set) + "] " + context.getString(R.string.diag_hinder_system) + " — " +
                context.getString(R.string.diag_hinder_detail, "192.168.1.1:3128", context.getString(R.string.diag_hinder_unknown)) + " " +
                context.getString(R.string.diag_hinder_how_system) in lines,
            report,
        )
        assertTrue(lines.any { it.endsWith("INF  connect  mode=vpn") }, report)
        assertTrue(lines.any { it.contains("192.168.1.23/24") }, "частные адреса остаются: $report")
        assertEquals(context.getString(R.string.diag_report_anonymous), lines.last { it.isNotEmpty() })
        // Реального IP, UUID, ссылки сервера и публичных адресов в отчете нет.
        assertFalse("198.51.100.7" in report, report)
        assertFalse("11111111-2222-3333-4444-555555555555" in report, report)
        assertFalse("203.0.113.9" in report, report)
        assertFalse("2001:db8::23" in report, report)
    }

    /** Решение 750: раздел DNS без адреса своего DNS и ошибки журнала одной строкой с числом повторов, как у десктопа. */
    @Test
    fun `report has the dns section and groups repeated problems`() {
        val journal = TunnelJournal()
        journal.add(JournalLevel.Error, "start: PGC-NET-001 no answer", at = 1_000L)
        journal.add(JournalLevel.Info, "connected", at = 2_000L)
        journal.add(JournalLevel.Warning, "reconnect 1: PGC-SVC-002", at = 3_000L)
        journal.add(JournalLevel.Error, "start: PGC-NET-001 no answer", at = 4_000L)
        val tunnel = TunnelSettings(DnsChoice.Custom, "https://198.51.100.53/dns-query?token=secret-token", fakeDns = true)
        val report = CheckReport.build(context, MainUi(), CheckUi(journal = journal.entries.value), emptyList(), null, tunnel, "en")
        val lines = report.lines()

        assertTrue(context.getString(R.string.diag_report_dns_title) in lines, report)
        assertTrue("  " + context.getString(R.string.diag_report_dns_selected, context.getString(R.string.prot_dns_custom)) in lines, report)
        assertTrue(
            "  " + context.getString(R.string.diag_report_dns_custom, context.getString(R.string.diag_report_dns_custom_doh)) in lines,
            report,
        )
        assertFalse("secret-token" in report, "адреса своего DNS в отчете нет")
        assertTrue("  " + context.getString(R.string.diag_report_dns_fake, context.getString(R.string.diag_report_dns_on)) in lines, report)
        val start = lines.indexOf(context.getString(R.string.diag_report_problems))
        assertTrue(start > 0, report)
        val repeated = context.getString(R.string.diag_report_repeated, "2", JournalText.time(4_000L))
        assertEquals("  " + JournalText.line(JournalEntry(1_000L, JournalLevel.Error, "start: PGC-NET-001 no answer")) + "  " + repeated, lines[start + 1])
        assertEquals("  " + JournalText.line(JournalEntry(3_000L, JournalLevel.Warning, "reconnect 1: PGC-SVC-002")), lines[start + 2])
        assertEquals("", lines[start + 3], "информационные записи в раздел не идут")
    }

    @Test
    fun `file name has the date and time`() {
        val name = CheckReport.fileName(System.currentTimeMillis())
        assertTrue(Regex("""private-gateway-report-\d{8}-\d{4}\.txt""").matches(name), name)
    }

    @Test
    fun `report separates history before grouping equal warnings across the state boundary`() {
        val epoch = 1_700_000_000_000L
        val journal = TunnelJournal()
        journal.add(JournalLevel.Warning, "same warning", at = epoch + 1_000)
        journal.add(JournalLevel.Warning, "same warning", at = epoch + 2_000)
        journal.add(JournalLevel.Info, "connected", at = epoch + 3_000)
        journal.add(JournalLevel.Warning, "same warning", at = epoch + 4_000)
        journal.add(JournalLevel.Error, "current failure", at = epoch + 5_000)
        val report = CheckReport.build(context, MainUi(status = TunnelStatus(TunnelState.Connected, since = 42)),
            CheckUi(journal = journal.entries.value), emptyList(), null, TunnelSettings(), "en",
            now = epoch + 10_000, stateStartedAt = epoch + 4_000)
        val currentTitle = context.getString(R.string.diag_report_currentProblems)
        val previousTitle = context.getString(R.string.diag_report_previousProblems)
        val current = report.substringAfter(currentTitle).substringBefore(previousTitle)
        val previous = report.substringAfter(previousTitle).substringBefore(context.getString(R.string.diag_report_journal))
        assertTrue(currentTitle in report && previousTitle in report, report)
        assertTrue("current failure" in current, report)
        assertFalse("current failure" in previous, report)
        assertTrue(JournalText.time(epoch + 4_000) in current, "точная граница входит в текущее состояние")
        assertFalse(JournalText.time(epoch + 1_000) in current, report)
        assertTrue(context.getString(R.string.diag_report_repeated, "2", JournalText.time(epoch + 2_000)) in previous, report)
        assertFalse(context.getString(R.string.diag_report_repeated, "3", JournalText.time(epoch + 4_000)) in report, "история не смешивается с текущими ошибками")
    }

    @Test
    fun `only earlier warnings stay in history instead of being presented as a current failure`() {
        val journal = TunnelJournal()
        journal.add(JournalLevel.Error, "old download failure", at = 1_000)
        val report = CheckReport.build(context, MainUi(), CheckUi(journal = journal.entries.value), emptyList(), null, TunnelSettings(), "en",
            now = 10_000, stateStartedAt = 5_000)
        assertTrue(context.getString(R.string.diag_report_previousProblems) in report, report)
        assertFalse(context.getString(R.string.diag_report_currentProblems) in report, report)
    }

    @Test
    fun `unknown or future baseline keeps all problems without an invented partition`() {
        val journal = TunnelJournal()
        journal.warning("retained warning")
        for (boundary in listOf(null, 0L, -1L, 10_001L)) {
            val report = CheckReport.build(context, MainUi(), CheckUi(journal = journal.entries.value), emptyList(), null, TunnelSettings(), "en",
                now = 10_000, stateStartedAt = boundary)
            assertTrue(context.getString(R.string.diag_report_problems) in report, report)
            assertFalse(context.getString(R.string.diag_report_previousProblems) in report, report)
            assertFalse(context.getString(R.string.diag_report_currentProblems) in report, report)
        }
    }

    @Test
    fun `mobile through-server text describes the measurement without promising a matching home value`() {
        assertEquals(R.string.diag_delay_through_mobile_text, DelayRows.of(MainUi(), CheckUi())[1].text)
    }

    @Test
    fun `a future journal timestamp keeps the report unpartitioned without hiding any warning`() {
        val journal = TunnelJournal()
        journal.add(JournalLevel.Warning, "earlier warning", at = 1_000)
        journal.add(JournalLevel.Error, "future warning", at = 20_000)
        val report = CheckReport.build(context, MainUi(), CheckUi(journal = journal.entries.value), emptyList(), null, TunnelSettings(), "en",
            now = 10_000, stateStartedAt = 5_000)
        assertTrue(context.getString(R.string.diag_report_problems) in report, report)
        assertFalse(context.getString(R.string.diag_report_previousProblems) in report, report)
        assertFalse(context.getString(R.string.diag_report_currentProblems) in report, report)
        assertTrue("earlier warning" in report && "future warning" in report, report)
    }

    @Test
    fun `journal entries are kept in a ring without secrets`() {
        val journal = TunnelJournal()
        repeat(TunnelJournal.CAPACITY + 5) { journal.add(JournalLevel.Debug, "entry $it", at = it.toLong()) }
        val entries = journal.entries.value
        assertEquals(TunnelJournal.CAPACITY, entries.size)
        assertEquals(JournalEntry(5L, JournalLevel.Debug, "entry 5"), entries.first())

        journal.warning("link vless://11111111-2222-3333-4444-555555555555@example.com:443")
        val masked = journal.entries.value.last().message
        assertFalse("11111111-2222-3333-4444-555555555555" in masked, masked)
        assertTrue(SecretMasker.HIDDEN in masked, masked)
    }
}
