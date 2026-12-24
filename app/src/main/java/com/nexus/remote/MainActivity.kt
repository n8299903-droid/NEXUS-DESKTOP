package com.nexus.remote

import android.os.Bundle
import android.Manifest
import android.content.pm.PackageManager
import android.net.Uri
import android.graphics.Color
import android.view.Gravity
import android.view.View
import android.widget.*
import androidx.appcompat.app.AlertDialog
import androidx.security.crypto.EncryptedSharedPreferences
import androidx.security.crypto.MasterKey
import androidx.appcompat.app.AppCompatActivity
import androidx.activity.result.contract.ActivityResultContracts
import com.journeyapps.barcodescanner.CaptureActivity
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.MediaType.Companion.toMediaType
import org.json.JSONArray
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL
import java.net.URI
import java.util.concurrent.Executors

class MainActivity : AppCompatActivity() {
    private val worker = Executors.newSingleThreadExecutor()
    private val client = OkHttpClient()
    private val jsonType = "application/json; charset=utf-8".toMediaType()
    private lateinit var root: LinearLayout
    private lateinit var status: TextView
    private lateinit var appsContainer: LinearLayout
    private var baseUrl = ""
    private var token = ""
    private lateinit var scanLauncher: androidx.activity.result.ActivityResultLauncher<ScanOptions>
    private lateinit var cameraPermissionLauncher: androidx.activity.result.ActivityResultLauncher<String>
    private val prefs by lazy {
        val key = MasterKey.Builder(this).setKeyScheme(MasterKey.KeyScheme.AES256_GCM).build()
        EncryptedSharedPreferences.create(this, "nexus_secure", key,
            EncryptedSharedPreferences.PrefKeyEncryptionScheme.AES256_SIV,
            EncryptedSharedPreferences.PrefValueEncryptionScheme.AES256_GCM)
    }

    override fun onDestroy() {
        worker.shutdownNow()
        super.onDestroy()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        cameraPermissionLauncher = registerForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
            if (granted) launchQrScanner()
            else status.text = "Для сканирования QR нужен доступ к камере. Разреши его в настройках приложения."
        }
        scanLauncher = registerForActivityResult(ScanContract()) { result ->
            try {
                val contents = result.contents
                if (!contents.isNullOrBlank()) handleScannedQr(contents)
                else status.text = "Сканирование отменено."
            } catch (e: Exception) {
                status.text = "Ошибка обработки QR: " + (e.message ?: "неизвестная ошибка")
            }
        }
        token = prefs.getString("token", "") ?: ""
        baseUrl = prefs.getString("baseUrl", "") ?: ""
        buildHome()
        if (token.isNotBlank() && baseUrl.isNotBlank()) checkSavedPairing()
    }

    private fun buildHome() {
        root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(24, 36, 24, 24)
            setBackgroundColor(Color.rgb(13, 10, 24))
        }
        val toolbar = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(4, 8, 0, 18)
        }
        val brand = TextView(this).apply {
            text = "NEXUS REMOTE"
            textSize = 21f
            setTextColor(Color.WHITE)
            typeface = android.graphics.Typeface.DEFAULT_BOLD
            gravity = Gravity.CENTER_VERTICAL
            layoutParams = LinearLayout.LayoutParams(0, -2, 1f)
        }
        val menuButton = TextView(this).apply {
            text = "⋮"
            textSize = 30f
            setTextColor(Color.WHITE)
            gravity = Gravity.CENTER
            contentDescription = "Меню приложения"
            setPadding(18, 2, 12, 2)
            setOnClickListener { showAppMenu(this) }
        }
        toolbar.addView(brand)
        toolbar.addView(menuButton)
        status = TextView(this).apply {
            text = "Подключи телефон к NEXUS DESKTOP в той же Wi-Fi сети."
            textSize = 15f
            setTextColor(Color.LTGRAY)
            setPadding(14, 14, 14, 18)
            background = android.graphics.drawable.GradientDrawable().apply {
                setColor(Color.rgb(28, 23, 43))
                cornerRadius = 18f
                setStroke(1, Color.rgb(62, 49, 88))
            }
        }
        root.addView(toolbar)
        root.addView(status)
        root.addView(actionButton("СКАНИРОВАТЬ QR-КОД") { scanQr() })
        root.addView(actionButton("ОТКЛЮЧИТЬ ПРИВЯЗКУ") {
            prefs.edit().remove("token").remove("baseUrl").apply()
            token = ""; baseUrl = ""; status.text = "Локальная привязка удалена. Для нового подключения отсканируй QR и введи PIN."
        })
        setContentView(ScrollView(this).apply { addView(root) })
    }

    private fun showAppMenu(anchor: View) {
        val menu = PopupMenu(this, anchor)
        menu.menu.add(0, 1, 0, "Обновить список приложений")
        menu.menu.add(0, 2, 1, "Сканировать QR заново")
        menu.menu.add(0, 3, 2, "Отвязать телефон")
        menu.menu.add(0, 4, 3, "О приложении")
        menu.setOnMenuItemClickListener { item ->
            when (item.itemId) {
                1 -> {
                    if (token.isNotBlank() && baseUrl.isNotBlank()) loadApps()
                    else status.text = "Сначала подключи телефон к NEXUS DESKTOP."
                    true
                }
                2 -> { scanQr(); true }
                3 -> {
                    AlertDialog.Builder(this)
                        .setTitle("Отвязать телефон?")
                        .setMessage("Сохранённый токен будет удалён. Для следующего подключения понадобится новый QR-код и PIN.")
                        .setNegativeButton("Отмена", null)
                        .setPositiveButton("Отвязать") { _, _ ->
                            prefs.edit().remove("token").remove("baseUrl").apply()
                            token = ""
                            baseUrl = ""
                            buildHome()
                            status.text = "Телефон отвязан. Для подключения отсканируй QR-код на ПК."
                        }.show()
                    true
                }
                4 -> {
                    AlertDialog.Builder(this)
                        .setTitle("NEXUS REMOTE")
                        .setMessage("Пульт управления компьютером. Подключение работает в одной Wi-Fi сети. Привязка хранится на устройстве.")
                        .setPositiveButton("OK", null)
                        .show()
                    true
                }
                else -> false
            }
        }
        menu.show()
    }

    private fun actionButton(label: String, click: () -> Unit) = Button(this).apply {
        text = label; isAllCaps = false; textSize = 15f
        setTextColor(Color.WHITE)
        background = android.graphics.drawable.GradientDrawable().apply {
            setColor(Color.rgb(104, 72, 174))
            cornerRadius = 18f
            setStroke(1, Color.rgb(132, 105, 198))
        }
        elevation = 3f
        setPadding(18, 14, 18, 14)
        setOnClickListener { click() }
        val p = LinearLayout.LayoutParams(-1, -2); p.setMargins(0, 8, 0, 8); layoutParams = p
    }

    private fun scanQr() {
        try {
            if (checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) {
                launchQrScanner()
            } else {
                cameraPermissionLauncher.launch(Manifest.permission.CAMERA)
            }
        } catch (e: Exception) {
            status.text = "Не удалось запросить доступ к камере: " + (e.message ?: "ошибка разрешения")
        }
    }

    private fun launchQrScanner() {
        try {
            val options = ScanOptions().apply {
                setDesiredBarcodeFormats(ScanOptions.QR_CODE)
                setPrompt("Отсканируй QR-код в NEXUS DESKTOP")
                setBeepEnabled(false)
                setOrientationLocked(true)
                setCaptureActivity(CaptureActivity::class.java)
            }
            scanLauncher.launch(options)
        } catch (e: Exception) {
            status.text = "Не удалось открыть сканер: " + (e.message ?: "проверь разрешение камеры")
        }
    }

    private fun handleScannedQr(raw: String) {
        val normalized = parseServerUrl(raw)
        if (normalized == null) {
            status.text = "QR не содержит корректный адрес NEXUS DESKTOP. Открой QR в панели администратора на ПК."
            return
        }
        baseUrl = normalized
        if (token.isNotBlank()) checkSavedPairing() else askPin()
    }

    private fun parseServerUrl(raw: String): String? {
        val scanned = raw.trim()
        if (scanned.isBlank()) return null

        val candidate = try {
            if (scanned.startsWith("{")) {
                val obj = JSONObject(scanned)
                sequenceOf("url", "address", "host")
                    .map { obj.optString(it, "") }
                    .firstOrNull { it.isNotBlank() } ?: ""
            } else scanned
        } catch (_: Exception) {
            ""
        }

        if (candidate.isBlank()) return null
        val withScheme = if (candidate.contains("://")) candidate else "http://$candidate"

        return try {
            val parsed = URI(withScheme.trim())
            if (!parsed.scheme.equals("http", ignoreCase = true)) return null

            val host = parsed.host?.trim()?.takeIf { it.isNotBlank() } ?: return null
            val port = if (parsed.port == -1) 47821 else parsed.port
            if (port !in 1..65535) return null

            // QR codes may contain a full endpoint such as /pair. The app always
            // calls its own /pair and /status endpoints, so store only host:port.
            val safeHost = if (host.contains(":")) "[$host]" else host
            "http://$safeHost:$port"
        } catch (_: Exception) {
            null
        }
    }

    private fun askPin() {
        val field = EditText(this).apply {
            hint = "6-значный PIN"; inputType = android.text.InputType.TYPE_CLASS_NUMBER
        }
        AlertDialog.Builder(this).setTitle("Первое подключение")
            .setMessage("Введи одноразовый PIN из NEXUS DESKTOP.")
            .setView(field)
            .setPositiveButton("Подключить") { _, _ ->
                val pin = field.text.toString().trim()
                if (pin.length != 6) { status.text = "PIN должен содержать 6 цифр."; return@setPositiveButton }
                pair(pin)
            }.setNegativeButton("Отмена", null).show()
    }

    private fun checkSavedPairing() {
        status.text = "Проверяю сохранённую привязку…"
        worker.execute {
            try {
                val response = request("/status", null, token)
                val pc = response.optString("computer", "ПК")
                prefs.edit().putString("baseUrl", baseUrl).apply()
                runOnUiThread { showConnected(pc) }
            } catch (e: Exception) {
                runOnUiThread {
                    if (e.message?.contains("Требуется подключение", true) == true) {
                        prefs.edit().remove("token").apply(); token = ""
                        status.text = "Привязка отозвана на ПК. Введи новый PIN."
                        askPin()
                    } else status.text = "Не удалось связаться с ПК. Проверь, что NEXUS запущен и телефон в той же Wi-Fi сети. Можно повторно отсканировать QR."
                }
            }
        }
    }

    private fun pair(pin: String) {
        status.text = "Подключаюсь к компьютеру…"
        worker.execute {
            try {
                val response = request("/pair", JSONObject().put("pin", pin), "")
                token = response.getString("token")
                prefs.edit().putString("token", token).putString("baseUrl", baseUrl).apply()
                val info = request("/status", null, token)
                runOnUiThread { showConnected(info.optString("computer", "ПК")) }
            } catch (e: Exception) {
                runOnUiThread { status.text = "Не удалось подключиться к $baseUrl: ${e.message ?: "проверь адрес, Wi-Fi и PIN"}. ПК и телефон должны быть в одной локальной сети." }
            }
        }
    }

    private fun request(path: String, body: JSONObject?, auth: String): JSONObject {
        val url = URL(baseUrl.trimEnd('/') + path)
        val conn = (url.openConnection() as HttpURLConnection).apply {
            connectTimeout = 5000; readTimeout = 7000; requestMethod = if (body == null) "GET" else "POST"
            setRequestProperty("Content-Type", "application/json")
            if (auth.isNotBlank()) setRequestProperty("Authorization", "Bearer $auth")
            if (body != null) { doOutput = true; outputStream.use { it.write(body.toString().toByteArray()) } }
        }
        val code = conn.responseCode
        val stream = if (code in 200..299) conn.inputStream else conn.errorStream
        val text = stream.bufferedReader().use { it.readText() }
        conn.disconnect()
        val obj = if (text.isBlank()) JSONObject() else JSONObject(text)
        if (code !in 200..299) throw IllegalStateException(obj.optString("error", "HTTP $code"))
        return obj
    }

    private fun showConnected(pc: String) {
        status.text = "Подключено к $pc. Привязка сохранена на этом телефоне."
        root.removeViews(2, root.childCount - 2)
        root.addView(actionButton("СКАНИРОВАТЬ QR ЗАНОВО") { scanQr() })
        root.addView(actionButton("ОБНОВИТЬ СПИСОК ПРИЛОЖЕНИЙ") { loadApps() })
        appsContainer = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        root.addView(appsContainer)
        root.addView(actionButton("ГРОМКОСТЬ −") { changeVolume(-5) })
        root.addView(actionButton("ГРОМКОСТЬ +") { changeVolume(5) })
        root.addView(actionButton("ЗВУК ВКЛ / ВЫКЛ") { toggleMute() })
        root.addView(actionButton("СПЯЩИЙ РЕЖИМ") { power("sleep") })
        root.addView(actionButton("ПЕРЕЗАГРУЗИТЬ ПК") { confirmPower("restart") })
        root.addView(actionButton("ВЫКЛЮЧИТЬ ПК") { confirmPower("shutdown") })
        loadApps()
    }

    private fun loadApps() {
        status.text = "Загружаю список приложений…"
        worker.execute {
            try {
                val arr = requestArray("/apps", token)
                runOnUiThread {
                    status.text = "Подключено. Доступно программ: ${arr.length()}"
                    appsContainer.removeAllViews()
                    for (i in 0 until arr.length()) {
                        val app = arr.getJSONObject(i)
                        if (!app.optBoolean("available")) continue
                        appsContainer.addView(actionButton("▶  ${app.optString("name")} — запустить") {
                            worker.execute {
                                try {
                                    request("/launch", JSONObject().put("id", app.getString("id")), token)
                                    runOnUiThread { status.text = "Команда запуска отправлена на ПК." }
                                } catch (e: Exception) { runOnUiThread { status.text = e.message ?: "Ошибка запуска" } }
                            }
                        })
                    }
                }
            } catch (e: Exception) { runOnUiThread { status.text = "Ошибка списка: ${e.message}" } }
        }
    }

    private fun requestArray(path: String, auth: String): JSONArray {
        val conn = (URL(baseUrl.trimEnd('/') + path).openConnection() as HttpURLConnection).apply {
            connectTimeout = 5000; readTimeout = 7000; requestMethod = "GET"
            setRequestProperty("Authorization", "Bearer $auth")
        }
        val code = conn.responseCode
        val stream = if (code in 200..299) conn.inputStream else conn.errorStream
        val text = stream.bufferedReader().use { it.readText() }
        conn.disconnect()
        if (code !in 200..299) {
            val error = try { JSONObject(text).optString("error", "HTTP $code") } catch (_: Exception) { "HTTP $code" }
            throw IllegalStateException(error)
        }
        return JSONArray(text)
    }

    private fun changeVolume(delta: Int) {
        worker.execute {
            try {
                val current = request("/volume", null, token).optInt("volume", 50)
                request("/volume", JSONObject().put("volume", (current + delta).coerceIn(0, 100)).put("muted", false), token)
                runOnUiThread { status.text = "Громкость: ${(current + delta).coerceIn(0, 100)}%" }
            } catch (e: Exception) { runOnUiThread { status.text = e.message ?: "Ошибка громкости" } }
        }
    }

    private fun toggleMute() {
        worker.execute {
            try {
                val current = request("/volume", null, token)
                val muted = !current.optBoolean("muted")
                request("/volume", JSONObject().put("volume", current.optInt("volume", 50)).put("muted", muted), token)
                runOnUiThread { status.text = if (muted) "Звук выключен" else "Звук включён" }
            } catch (e: Exception) { runOnUiThread { status.text = e.message ?: "Ошибка звука" } }
        }
    }

    private fun confirmPower(action: String) {
        val title = if (action == "shutdown") "Выключить компьютер?" else "Перезагрузить компьютер?"
        AlertDialog.Builder(this).setTitle(title).setMessage("Несохранённые данные могут быть потеряны.")
            .setPositiveButton("Подтвердить") { _, _ -> power(action) }.setNegativeButton("Отмена", null).show()
    }

    private fun power(action: String) {
        worker.execute {
            try {
                request("/power", JSONObject().put("action", action), token)
                runOnUiThread { status.text = "Команда отправлена компьютеру." }
            } catch (e: Exception) { runOnUiThread { status.text = e.message ?: "Ошибка питания" } }
        }
    }
}
