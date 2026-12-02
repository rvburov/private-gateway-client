package com.privategateway.client.vpn

/** Только закрытые категории native-журнала: исходная строка не сохраняется и не возвращается вызывающему коду. */
class CoreLogDiagnostic private constructor(
    val level: Level,
    val stage: Stage,
    val reason: Reason,
    val scope: Scope,
) {
    enum class Level { Warning, Error }
    enum class Stage(val code: String) { Inbound("inbound"), Outbound("outbound"), Dns("dns"), Transport("transport"), Unknown("unknown") }
    enum class Reason(val code: String) {
        Timeout("timeout"), Dns("dns"), Tls("tls"), Reality("reality"), ConnectionRefused("refused"),
        ConnectionReset("reset"), ConnectionClosed("closed"), Cancelled("cancelled"), Unknown("unknown"),
    }
    enum class Scope(val code: String) { Request("request"), Unknown("unknown") }

    val message: String get() = "core ${reason.code}  stage=${stage.code} scope=${scope.code}"

    companion object {
        private const val MAX_LINE = 16384
        private const val DATE = """(?:\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}(?:\.\d+)? )?"""
        private val levelPrefix = Regex("""^$DATE\[(Error|Warning)](?:\s|$)""")
        private val record = Regex("""^$DATE\[(?:Error|Warning)] (?:\[\d+] )?([a-z][a-z0-9_/.-]*): (.+)$""")
        private val inbound = setOf("app/proxyman/inbound", "proxy/vless/inbound", "proxy/vmess/inbound")
        private val outbound = setOf("app/proxyman/outbound", "proxy/vless/outbound", "proxy/vmess/outbound", "proxy/freedom")
        private val transport = setOf(
            "transport/internet/tcp", "transport/internet/tls", "transport/internet/reality", "transport/internet/splithttp",
            "transport/internet/websocket", "transport/internet/grpc", "transport/internet/httpupgrade",
        )
        private val request = Regex("""^(?:failed to process outbound traffic|failed to process inbound traffic|connection ends|failed to dial|failed to read (?:request|response)(?: header)?)(?:$|[ >:])""")
        private val timeout = terminal("i/o timeout", "context deadline exceeded", "operation timed out", "connection timed out")
        private val cancelled = terminal("context canceled", "context cancelled", "operation was canceled")
        private val refused = terminal("connection refused")
        private val reset = terminal("connection reset by peer", "connection reset")
        private val closed = terminal("EOF", "unexpected EOF", "broken pipe", "use of closed network connection", "connection closed")
        private val dns = terminal("no such host", "server misbehaving", "no address associated with hostname")
        private val tls = Regex("""(?:^|: | > |\[)(?:remote error: tls:|tls: (?:handshake failure|bad certificate|failed to verify certificate)|x509: (?:certificate signed by unknown authority|certificate has expired or is not yet valid|certificate is valid for))""")
        private val reality = Regex("""(?:^| > |\[)REALITY: (?:processed invalid connection|failed to read client hello|failed to verify)""")

        /** Неизвестный Error/Warning остается неизвестным, а не становится «падением ядра». */
        fun parse(line: String): CoreLogDiagnostic? {
            val prefix = levelPrefix.find(line.take(96)) ?: return null
            val level = if (prefix.groupValues[1] == "Error") Level.Error else Level.Warning
            val unknown = CoreLogDiagnostic(level, Stage.Unknown, Reason.Unknown, Scope.Unknown)
            if (line.length > MAX_LINE || line.any { it.isISOControl() }) return unknown
            val match = record.matchEntire(line) ?: return unknown
            val module = match.groupValues[1]
            val stage = when (module) {
                in inbound -> Stage.Inbound
                in outbound -> Stage.Outbound
                "app/dns", "proxy/dns" -> Stage.Dns
                // Эти пакеты содержат и client.go, и server.go: направление из имени не следует.
                "proxy/trojan", "proxy/socks", "proxy/http" -> Stage.Unknown
                in transport -> Stage.Transport
                else -> return unknown
            }
            val body = match.groupValues[2]
            val scope = if (request.containsMatchIn(body) || module == "app/dns" && body.startsWith("failed to lookup ip for domain ")) Scope.Request else Scope.Unknown
            val reason = when {
                cancelled.containsMatchIn(body) -> Reason.Cancelled
                timeout.containsMatchIn(body) -> Reason.Timeout
                refused.containsMatchIn(body) -> Reason.ConnectionRefused
                reset.containsMatchIn(body) -> Reason.ConnectionReset
                closed.containsMatchIn(body) -> Reason.ConnectionClosed
                tls.containsMatchIn(body) -> Reason.Tls
                reality.containsMatchIn(body) -> Reason.Reality
                dns.containsMatchIn(body) -> Reason.Dns
                else -> Reason.Unknown
            }
            return CoreLogDiagnostic(level, stage, reason, scope)
        }

        private fun terminal(vararg messages: String) = Regex(
            "(?:^|: | > |\\[)(?:" + messages.joinToString("|") { Regex.escape(it) } + ")(?=$|]| > )",
        )
    }
}

/** Время, уровень и ограничение размера остаются общей политикой TunnelJournal. */
fun TunnelJournal.recordCore(diagnostic: CoreLogDiagnostic) = add(
    if (diagnostic.level == CoreLogDiagnostic.Level.Error) JournalLevel.Error else JournalLevel.Warning,
    diagnostic.message,
)
