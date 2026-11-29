package com.privategateway.client.core.updates

import com.privategateway.client.core.account.AccountApi
import com.privategateway.client.core.links.JsonTree
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URI
import java.net.URISyntaxException
import java.security.MessageDigest

/** Итог загрузки APK обновления. */
sealed interface DownloadResult {
    /** Файл скачан: размер и SHA-256 — как в подписанном манифесте. */
    data object Done : DownloadResult

    /** Скачалось не то: размер или SHA-256 не сходятся с манифестом — файл удален. [reason] — для журнала. */
    data class BadFile(val reason: String) : DownloadResult

    /** Билет на файл истек (403 ticket_expired): взять ленту заново — в ней новый билет — и повторить. */
    data object Expired : DownloadResult

    /**
     * Не скачалось: сеть, ответ не 200 (403 invalid_ticket или forbidden — устройство отозвано, 404 — файла нет), диск — файл
     * сохранен только для повторяемого сетевого отказа. [reason] — для журнала, без адреса.
     */
    data class Failed(val reason: String, val retryable: Boolean = false) : DownloadResult
}

/**
 * Загрузка APK обновления по ссылке-билету сайта (без токена: билет сам — право на файл): только https (http — только 127.0.0.1
 * для тестов, как у [AccountApi]), без перенаправлений и не длиннее размера из подписанного манифеста. Размер и SHA-256
 * сверяются по ходу — заголовкам сайта (длина, X-Checksum-SHA256) не верим на слово: не сошлись — [DownloadResult.BadFile],
 * оборвалось — [DownloadResult.Failed], билет истек — [DownloadResult.Expired]. Частичный файл привязан к размеру и SHA-256
 * подписанного манифеста и остается при временном отказе. Из ошибки 403 читается только код сайта. При обрыве до шести
 * попыток с паузами и Range; ответ 200 начинает файл заново. Сеть блокирующая: вызывать не в главном потоке.
 */
class ApkDownload(
    private val openConnection: (URI) -> HttpURLConnection = { it.toURL().openConnection() as HttpURLConnection },
    private val timeoutMs: Int = 60_000,
    private val userAgent: String = AccountApi.USER_AGENT,
    private val pause: (Long) -> Unit = Thread::sleep,
) {
    /** Скачать [url] в [target]; [sha256] (строчными) и [size] — из подписанного манифеста. */
    fun fetch(
        url: String,
        target: File,
        sha256: String,
        size: Long,
        maxAttempts: Int = RETRY_DELAYS.size + 1,
        retryOffset: Int = 0,
        attempting: (attempt: Int) -> Unit = {},
        waiting: (attempt: Int, received: Long, total: Long) -> Unit = { _, _, _ -> },
        verifying: () -> Unit = {},
        progress: (received: Long, total: Long) -> Unit = { _, _ -> },
    ): DownloadResult {
        if (!SHA256.matches(sha256) || size <= 0) return DownloadResult.Failed("identity")
        if (maxAttempts !in 1..RETRY_DELAYS.size + 1 || retryOffset !in 0..RETRY_DELAYS.size) return DownloadResult.Failed("attempts")
        var result: DownloadResult = DownloadResult.Failed("network")
        try {
            prepare(target, sha256, size)
            if (target.isFile && target.length() == size) {
                progress(size, size)
                verifying()
                if (verified(target, sha256, size)) {
                    return DownloadResult.Done
                }
                target.delete()
            }
        } catch (e: IOException) {
            return DownloadResult.Failed("storage " + e.javaClass.simpleName)
        } catch (e: SecurityException) {
            return DownloadResult.Failed("storage " + e.javaClass.simpleName)
        }
        for (attempt in 0 until maxAttempts.coerceIn(1, RETRY_DELAYS.size + 1)) {
            if (Thread.currentThread().isInterrupted) return DownloadResult.Failed("cancelled", retryable = true)
            attempting(attempt + 1)
            val retryable = try {
                result = load(url, target, sha256, size, verifying, progress)
                (result as? DownloadResult.Failed)?.retryable == true
            } catch (e: StorageFailure) {
                result = DownloadResult.Failed(e.message.orEmpty())
                false
            } catch (e: IOException) {
                result = DownloadResult.Failed(e.javaClass.simpleName, retryable = true)
                true
            } catch (e: SecurityException) {
                result = DownloadResult.Failed(e.javaClass.simpleName)
                false
            } catch (e: IllegalArgumentException) {
                result = DownloadResult.Failed(e.javaClass.simpleName)
                false
            }
            if (!retryable || Thread.currentThread().isInterrupted) break
            if (attempt < minOf(maxAttempts - 1, RETRY_DELAYS.size)) {
                waiting(attempt + retryOffset + 1, retainedBytes(target, sha256, size), size)
                try {
                    pause(RETRY_DELAYS[minOf(attempt + retryOffset, RETRY_DELAYS.lastIndex)])
                } catch (_: InterruptedException) {
                    Thread.currentThread().interrupt()
                    result = DownloadResult.Failed("cancelled", retryable = true)
                    break
                }
            }
        }

        if (result is DownloadResult.BadFile || result is DownloadResult.Failed && !result.retryable) {
            discard(target)
        }

        return result
    }

    /** Часть принадлежит именно этому подписанному файлу; билет в состоянии загрузки не хранится. */
    fun retainedBytes(target: File, sha256: String, size: Long): Long {
        val identity = File(target.path + ".identity")
        if (!identity.isFile || identity.length() > IDENTITY_MAX || identity.readText() != "$size\n$sha256\n") return 0
        return target.takeIf { it.isFile }?.length()?.takeIf { it in 0..size } ?: 0
    }

    /** Полный файл проверяется заново, в том числе после холодного запуска. */
    fun verified(target: File, sha256: String, size: Long): Boolean = target.isFile && target.length() == size &&
        target.inputStream().use { input ->
            val digest = MessageDigest.getInstance("SHA-256")
            val buffer = ByteArray(BUFFER)
            while (true) {
                val read = input.read(buffer)
                if (read < 0) break
                digest.update(buffer, 0, read)
            }
            hex(digest.digest()) == sha256
        }

    fun discard(target: File) {
        target.delete()
        File(target.path + ".identity").delete()
    }

    private fun prepare(target: File, sha256: String, size: Long) {
        val identity = File(target.path + ".identity")
        if (identity.isFile && (identity.length() > IDENTITY_MAX || identity.readText() != "$size\n$sha256\n")) discard(target)
        val count = retainedBytes(target, sha256, size)
        if (target.exists() && count == 0L) discard(target)
        target.parentFile?.mkdirs()
        if (!identity.isFile) {
            val temporary = File(identity.path + ".tmp")
            temporary.writeText("$size\n$sha256\n")
            if (!temporary.renameTo(identity)) throw IOException("identity write failed")
        }
    }

    private fun load(url: String, target: File, sha256: String, size: Long, verifying: () -> Unit, progress: (Long, Long) -> Unit): DownloadResult {
        val uri = try {
            URI(url)
        } catch (_: URISyntaxException) {
            return DownloadResult.Failed("address")
        }

        if (!AccountApi.secure(uri) || size <= 0) {
            return DownloadResult.Failed("address")
        }

        var offset = target.takeIf { it.exists() }?.length() ?: 0L
        val connection = openConnection(uri)
        try {
            connection.connectTimeout = timeoutMs
            connection.readTimeout = timeoutMs
            connection.instanceFollowRedirects = false
            connection.useCaches = false
            connection.setRequestProperty("User-Agent", userAgent)
            connection.setRequestProperty("Accept", "application/vnd.android.package-archive, application/octet-stream")
            if (offset > 0) {
                connection.setRequestProperty("Range", "bytes=$offset-")
                connection.setRequestProperty("If-Range", "\"$sha256\"")
            }
            connection.setRequestProperty("Accept-Encoding", "identity")
            val code = connection.responseCode
            if (code != HttpURLConnection.HTTP_OK && code != HttpURLConnection.HTTP_PARTIAL) {
                val error = if (code == HttpURLConnection.HTTP_FORBIDDEN) errorCode(connection) else null
                return if (error == TICKET_EXPIRED) DownloadResult.Expired else DownloadResult.Failed(
                    "HTTP $code" + (error?.let { " $it" } ?: ""), retryable = code == 408 || code == 429 || code in 500..599,
                )
            }

            if (code == HttpURLConnection.HTTP_PARTIAL) {
                val expected = "bytes $offset-${size - 1}/$size"
                if (offset <= 0 || connection.getHeaderField("Content-Range") != expected) {
                    return DownloadResult.BadFile("range")
                }
            } else {
                // Сервер не поддерживает Range: ответ 200 целиком заменяет частичный файл.
                offset = 0
            }

            // Сайт объявил другой размер — это другой файл: не качать.
            val length = connection.contentLengthLong
            if (length >= 0 && length != size - offset) {
                return DownloadResult.BadFile("length")
            }

            target.parentFile?.mkdirs()
            val digest = MessageDigest.getInstance("SHA-256")
            if (offset > 0) storage {
                target.inputStream().use { input ->
                    val buffer = ByteArray(BUFFER)
                    while (true) {
                        val read = input.read(buffer)
                        if (read < 0) break
                        digest.update(buffer, 0, read)
                    }
                }
            }
            val step = MIN_STEP
            var received = offset
            var reported = offset
            progress(offset, size)
            connection.inputStream.use { input ->
                val output = storage { FileOutputStream(target, offset > 0) }
                try {
                    val buffer = ByteArray(BUFFER)
                    while (true) {
                        if (Thread.currentThread().isInterrupted) return DownloadResult.Failed("cancelled", retryable = true)
                        val read = input.read(buffer)
                        if (read < 0) {
                            break
                        }

                        if (received + read > size) {
                            return DownloadResult.BadFile("size")
                        }

                        digest.update(buffer, 0, read)
                        storage { output.write(buffer, 0, read) }
                        received += read
                        if (received - reported >= step || received == size) {
                            reported = received
                            progress(received, size)
                        }
                    }
                } finally {
                    storage { output.close() }
                }
            }

            // Короче манифеста — оборвалось на середине (сеть), а не другой файл.
            if (received < size) {
                return DownloadResult.Failed("short", retryable = true)
            }

            verifying()
            return if (hex(digest.digest()) == sha256) DownloadResult.Done else DownloadResult.BadFile("sha256")
        } finally {
            connection.disconnect()
        }
    }

    /** Ошибка локального файла не является потерей сети и не запускает сетевые повторы. */
    private class StorageFailure(cause: Exception) : IOException("storage " + cause.javaClass.simpleName, cause)

    private inline fun <T> storage(action: () -> T): T = try {
        action()
    } catch (e: IOException) {
        throw StorageFailure(e)
    } catch (e: SecurityException) {
        throw StorageFailure(e)
    }

    /** Код ошибки сайта из короткого тела ответа; нет, длиннее [ERROR_MAX] или не тот вид — null. */
    private fun errorCode(connection: HttpURLConnection): String? {
        val text = try {
            connection.errorStream?.use { stream ->
                val out = ByteArrayOutputStream()
                val buffer = ByteArray(1024)
                while (out.size() < ERROR_MAX) {
                    val read = stream.read(buffer, 0, minOf(buffer.size, ERROR_MAX - out.size()))
                    if (read < 0) {
                        break
                    }

                    out.write(buffer, 0, read)
                }
                out.toString(Charsets.UTF_8.name())
            }
        } catch (_: IOException) {
            null
        } ?: return null

        val root = try {
            JsonTree.parse(text).value as? Map<*, *>
        } catch (_: JsonTree.SyntaxError) {
            null
        }
        return ((root?.get("error") as? Map<*, *>)?.get("code") as? String)?.takeIf { ERROR_CODE.matches(it) }
    }

    private companion object {
        const val BUFFER = 64 * 1024

        /** Ошибка сайта — несколько десятков байт; длиннее — не читать. */
        const val ERROR_MAX = 4 * 1024

        /** Код ошибки сайта у 403: билет истек — повторить с новым билетом. */
        const val TICKET_EXPIRED = "ticket_expired"

        /** Код ошибки сайта в журнал — только такой: строчные латинские и «_». */
        val ERROR_CODE = Regex("[a-z_]{1,40}")

        /** Чаще, чем раз в 256 КБ, ход не сообщается: окну хватает процентов. */
        const val MIN_STEP = 256 * 1024L
        const val IDENTITY_MAX = 128
        val SHA256 = Regex("[0-9a-f]{64}")
        val RETRY_DELAYS = listOf(5_000L, 15_000L, 30_000L, 60_000L, 60_000L)

        fun hex(bytes: ByteArray): String = bytes.joinToString("") { (it.toInt() and 0xff).toString(16).padStart(2, '0') }
    }
}
