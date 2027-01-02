package com.apmia.phone

import android.Manifest
import android.content.Intent
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.compose.animation.animateContentSize
import androidx.compose.animation.core.*
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.rotate
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions
import kotlinx.coroutines.delay
import kotlin.concurrent.thread

private val Brand = Color(0xFF1B5E9E)
private val Ok = Color(0xFF2E7D32)
private val Warn = Color(0xFFB26A00)
private val Bad = Color(0xFFC62828)

/** The phone app: Home (is it connected, today's counts), Activity (every command sent with its reply), Settings (pairing, SIM, history). */
class MainActivity : ComponentActivity() {
    /** The IMEI a tapped notification asked for; "" when none. */
    private val wanted = mutableStateOf("")
    override fun onNewIntent(intent: Intent) { super.onNewIntent(intent); wanted.value = intent.getStringExtra("imei") ?: "" }

    /** Android may have ended the service without the user pressing Stop: opening the app brings it back (a running one ignores this). */
    override fun onResume() {
        super.onResume()
        val s = Store(this)
        if (s.running && s.paired) startForegroundService(Intent(this, PollService::class.java))
    }
    override fun onCreate(b: Bundle?) {
        super.onCreate(b)
        if (b == null) wanted.value = intent.getStringExtra("imei") ?: ""
        requestPermissions(arrayOf(Manifest.permission.SEND_SMS, Manifest.permission.RECEIVE_SMS, Manifest.permission.POST_NOTIFICATIONS, Manifest.permission.READ_PHONE_STATE), 1)
        setContent {
            MaterialTheme(colorScheme = if (androidx.compose.foundation.isSystemInDarkTheme()) darkColorScheme(primary = Color(0xFF8FC1F0)) else lightColorScheme(primary = Brand)) {
                Surface(Modifier.fillMaxSize()) { App(wanted) }
            }
        }
    }
}

private class Snap(val paired: Boolean, val refused: Boolean, val live: Boolean, val running: Boolean, val status: String, val log: String, val history: List<Entry>)

@Composable private fun App(wanted: MutableState<String>) {
    val ctx = LocalContext.current; val store = remember { Store(ctx) }
    var snap by remember { mutableStateOf(read(ctx, store)) }
    LaunchedEffect(Unit) { while (true) { snap = read(ctx, store); delay(1500) } }
    var tab by remember { mutableIntStateOf(0) }
    var open by remember { mutableStateOf<Long?>(null) }
    var search by remember { mutableStateOf("") }; var openImei by remember { mutableStateOf("") } // kept here so Back from a reply returns to the same place
    LaunchedEffect(wanted.value) { if (wanted.value.isNotEmpty()) { tab = 1; open = null; search = ""; openImei = wanted.value; wanted.value = "" } }
    val entry = open?.let { id -> snap.history.firstOrNull { it.id == id } }
    BackHandler(entry != null) { open = null }
    Scaffold(bottomBar = {
        NavigationBar {
            listOf("Home" to Icons.Default.Home, "Activity" to Icons.Default.List, "Settings" to Icons.Default.Settings).forEachIndexed { i, (t, ic) ->
                NavigationBarItem(selected = tab == i && entry == null, onClick = { tab = i; open = null }, icon = { Icon(ic, t) }, label = { Text(t) })
            }
        }
    }) { pad ->
        Box(Modifier.padding(pad).fillMaxSize()) {
            when {
                entry != null -> Detail(entry) { open = null }
                tab == 0 -> Home(ctx, store, snap)
                tab == 1 -> Activity(snap.history, search, { search = it }, openImei, { openImei = it }) { open = it.id }
                else -> SettingsScreen(ctx, store, snap)
            }
        }
    }
}

private fun read(ctx: android.content.Context, store: Store): Snap {
    val p = ctx.getSharedPreferences("apmia", android.content.Context.MODE_PRIVATE)
    val status = p.getString("status", "") ?: ""
    return Snap(store.paired, status.contains("not paired"), System.currentTimeMillis() - p.getLong("okAt", 0) < 75000, store.running, status, p.getString("log", "") ?: "", History.all(ctx))
}

private fun reducedMotion(ctx: android.content.Context) = android.provider.Settings.Global.getFloat(ctx.contentResolver, android.provider.Settings.Global.ANIMATOR_DURATION_SCALE, 1f) == 0f

@Composable private fun Home(ctx: android.content.Context, store: Store, s: Snap) {
    val today = s.history.filter { it.at > System.currentTimeMillis() - 86400000L }
    val pulse by rememberInfiniteTransition(label = "pulse").animateFloat(1f, if (reducedMotion(ctx)) 1f else 0.25f, infiniteRepeatable(tween(900), RepeatMode.Reverse), label = "a")
    val (color, title, detail) = when {
        !s.paired -> Triple(Warn, "Not paired", "Open Settings and scan the code shown on the PC.")
        s.refused -> Triple(Bad, "The PC does not know this phone", "Scan the code again in Settings.")
        !s.running -> Triple(Color.Gray, "Stopped", "Press Start to receive SMS commands.")
        s.status.startsWith("Server not reachable") -> Triple(Bad, "Server not reachable", s.status)
        !s.live -> Triple(Warn, "Connecting…", "No answer from the PC yet. " + s.status)
        else -> Triple(Ok, "Connected, waiting for jobs", s.status)
    }
    LazyColumn(Modifier.fillMaxSize().padding(16.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
        item { Text("APM IA Phone", style = MaterialTheme.typography.headlineSmall, fontWeight = FontWeight.Bold) }
        item {
            Card(Modifier.fillMaxWidth().animateContentSize()) {
                Row(Modifier.padding(16.dp), verticalAlignment = Alignment.CenterVertically) {
                    Box(Modifier.size(16.dp).clip(CircleShape).background(color).alpha(if (color == Ok) pulse else 1f))
                    Spacer(Modifier.width(12.dp))
                    Column { Text(title, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold); Text(detail, style = MaterialTheme.typography.bodyMedium) }
                }
            }
        }
        item {
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Counter("Sent", today.count { it.state != "failed" }, Brand, Modifier.weight(1f))
                Counter("Replied", today.count { it.state == "replied" }, Ok, Modifier.weight(1f))
                Counter("Failed", today.count { it.state == "failed" }, Bad, Modifier.weight(1f))
            }
        }
        item { Text("Last 24 hours", style = MaterialTheme.typography.labelMedium) }
        item {
            if (s.running) OutlinedButton({ store.running = false; ctx.stopService(Intent(ctx, PollService::class.java)) }, Modifier.fillMaxWidth()) { Text("Stop") }
            else Button({ if (store.paired) { ctx.startForegroundService(Intent(ctx, PollService::class.java)); askBattery(ctx) } }, Modifier.fillMaxWidth(), enabled = store.paired) { Icon(Icons.Default.PlayArrow, null); Spacer(Modifier.width(8.dp)); Text("Start") }
        }
        item {
            OutlinedButton({ askBattery(ctx) }, Modifier.fillMaxWidth()) { Text("Keep running when the screen is off") }
        }
        item { Text("On Xiaomi/Redmi also turn on Autostart for this app in the Security app.", style = MaterialTheme.typography.bodySmall) }
    }
}

/** Without this exemption Android (Xiaomi especially) ends the service when the screen is off. Asks only while it is missing. */
private fun askBattery(ctx: android.content.Context) {
    val pm = ctx.getSystemService(android.os.PowerManager::class.java)
    if (!pm.isIgnoringBatteryOptimizations(ctx.packageName)) ctx.startActivity(Intent(android.provider.Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS, android.net.Uri.parse("package:${ctx.packageName}")))
}

@Composable private fun Counter(label: String, n: Int, c: Color, m: Modifier) {
    Card(m) { Column(Modifier.padding(12.dp), horizontalAlignment = Alignment.CenterHorizontally) { Text("$n", style = MaterialTheme.typography.headlineMedium, color = c, fontWeight = FontWeight.Bold); Text(label, style = MaterialTheme.typography.labelMedium) } }
}

private fun stateInfo(e: Entry): Triple<ImageVector, Color, String> = when (e.state) {
    "replied" -> Triple(Icons.Default.CheckCircle, Ok, "Device replied")
    "sent" -> Triple(Icons.Default.Refresh, Brand, "Sent, waiting for the reply")
    "noreply" -> Triple(Icons.Default.Info, Warn, "Sent, no reply in 30 minutes")
    "failed" -> Triple(Icons.Default.Warning, Bad, "Failed")
    else -> Triple(Icons.Default.Send, Brand, "Sending")
}

@Composable private fun StateIcon(e: Entry, size: Int = 28) {
    val (ic, c, _) = stateInfo(e)
    val spin by rememberInfiniteTransition(label = "spin").animateFloat(0f, 360f, infiniteRepeatable(tween(1400, easing = LinearEasing)), label = "r")
    val waiting = e.state == "sent" || e.state == "sending"
    Icon(ic, stateInfo(e).third, tint = c, modifier = Modifier.size(size.dp).then(if (waiting) Modifier.rotateBy(spin) else Modifier))
}
private fun Modifier.rotateBy(d: Float): Modifier = this.then(Modifier.rotate(d))

private fun time(t: Long) = java.text.DateFormat.getDateTimeInstance(java.text.DateFormat.SHORT, java.text.DateFormat.MEDIUM).format(java.util.Date(t))

@Composable private fun Activity(all: List<Entry>, search: String, onSearch: (String) -> Unit, openImei: String, onImei: (String) -> Unit, onOpen: (Entry) -> Unit) {
    val batch = all.firstOrNull { it.batch.isNotEmpty() }?.batch
    val group = if (batch == null) emptyList() else all.filter { it.batch == batch }
    val devices = byDevice(all, search)
    LazyColumn(Modifier.fillMaxSize().padding(horizontal = 16.dp), verticalArrangement = Arrangement.spacedBy(8.dp), contentPadding = PaddingValues(vertical = 16.dp)) {
        item { Text("Activity", style = MaterialTheme.typography.headlineSmall, fontWeight = FontWeight.Bold) }
        item { OutlinedTextField(search, onSearch, Modifier.fillMaxWidth(), label = { Text("Search IMEI") }, leadingIcon = { Icon(Icons.Default.Search, null) }, singleLine = true, keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number)) }
        if (group.size > 1 && search.isBlank()) item {
            val done = group.count { it.state != "sending" }
            Card(Modifier.fillMaxWidth()) { Column(Modifier.padding(16.dp)) {
                Text("Bulk send: $done of ${group.size} sent", fontWeight = FontWeight.SemiBold)
                Spacer(Modifier.height(8.dp)); LinearProgressIndicator(progress = { done.toFloat() / group.size }, Modifier.fillMaxWidth())
                Text("${group.count { it.state == "replied" }} replied · ${group.count { it.state == "failed" }} failed", style = MaterialTheme.typography.bodySmall)
            } }
        }
        if (all.isEmpty()) item { Text("Nothing sent yet. Jobs from the PC appear here with the device's reply.") }
        else if (devices.isEmpty()) item { Text("No command sent to a device matching “$search”.") }
        devices.forEach { (imei, jobs) ->
            val expanded = imei == openImei
            item(key = "d$imei") {
                val last = jobs.firstOrNull { it.reply.isNotEmpty() }
                Card(Modifier.fillMaxWidth().clickable { onImei(if (expanded) "" else imei) }) {
                    Row(Modifier.padding(12.dp), verticalAlignment = Alignment.CenterVertically) {
                        StateIcon(jobs.first()); Spacer(Modifier.width(12.dp))
                        Column(Modifier.weight(1f)) {
                            Text(imei, fontWeight = FontWeight.Bold)
                            Text("${jobs.size} command${if (jobs.size == 1) "" else "s"} · last ${time(jobs.first().at)}" + jobs.first().who.let { if (it.isEmpty()) "" else " by $it" }, style = MaterialTheme.typography.bodySmall)
                            Text(last?.let { "Last reply: " + it.reply } ?: "No reply yet", style = MaterialTheme.typography.bodyMedium, maxLines = 2)
                        }
                        Icon(if (expanded) Icons.Default.KeyboardArrowUp else Icons.Default.KeyboardArrowDown, if (expanded) "Hide commands" else "Show commands")
                    }
                }
            }
            if (expanded) items(jobs, key = { it.id }) { e ->
                Card(Modifier.fillMaxWidth().padding(start = 16.dp).clickable { onOpen(e) }) {
                    Row(Modifier.padding(12.dp), verticalAlignment = Alignment.CenterVertically) {
                        StateIcon(e); Spacer(Modifier.width(12.dp))
                        Column(Modifier.weight(1f)) {
                            Text(e.command, fontWeight = FontWeight.SemiBold, maxLines = 1)
                            Rules.firmwareFile(e.command).takeIf { it.isNotEmpty() }?.let { Text("File: $it", style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.Bold) }
                            Text("${time(e.at)} · ${e.sim}" + if (e.who.isEmpty()) "" else " · by ${e.who}", style = MaterialTheme.typography.bodySmall)
                            Text(if (e.reply.isNotEmpty()) e.reply else stateInfo(e).third, style = MaterialTheme.typography.bodyMedium, color = stateInfo(e).second)
                        }
                    }
                }
            }
        }
    }
}

@Composable private fun Detail(e: Entry, back: () -> Unit) {
    val clip = LocalClipboardManager.current
    Column(Modifier.fillMaxSize().padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
        Row(verticalAlignment = Alignment.CenterVertically) { IconButton(back) { Icon(Icons.Default.ArrowBack, "Back") }; Text("Command", style = MaterialTheme.typography.headlineSmall, fontWeight = FontWeight.Bold) }
        Card(Modifier.fillMaxWidth()) { Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) { StateIcon(e, 36); Spacer(Modifier.width(12.dp)); Text(stateInfo(e).third, style = MaterialTheme.typography.titleMedium, color = stateInfo(e).second) }
            SelectionContainer { Text(e.command, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.Bold) }
            Rules.firmwareFile(e.command).takeIf { it.isNotEmpty() }?.let { Text("Firmware file: $it", style = MaterialTheme.typography.titleMedium) }
            Text(e.label, style = MaterialTheme.typography.bodyMedium)
            Text("Device ${e.imei}\nNumber ${e.to4}\nSIM used: ${e.sim}\nAsked by: ${e.who.ifEmpty { "-" }}\nAt: ${time(e.at)}", style = MaterialTheme.typography.bodyMedium)
        } }
        Card(Modifier.fillMaxWidth()) { Column(Modifier.padding(16.dp)) {
            Text("Reply from the device", style = MaterialTheme.typography.labelLarge)
            SelectionContainer { Text(e.reply.ifEmpty { "No reply yet." }, style = MaterialTheme.typography.bodyLarge) }
        } }
        if (e.reply.isNotEmpty()) OutlinedButton({ clip.setText(AnnotatedString(e.reply)) }) { Text("Copy reply") }
    }
}

@Composable private fun SettingsScreen(ctx: android.content.Context, store: Store, s: Snap) {
    var address by remember { mutableStateOf(store.address) }; var pin by remember { mutableStateOf(store.pin) }
    var code by remember { mutableStateOf("") }; var name by remember { mutableStateOf("Office phone") }
    var msg by remember { mutableStateOf("") }; var sim by remember { mutableIntStateOf(store.simSub) }
    var confirmClear by remember { mutableStateOf(false) }
    fun pair() { store.address = address.trim(); store.pin = pin.trim(); thread { runCatching { Api(store.address, store.pin).pair(code.trim(), name.trim()) }.onSuccess {
        store.token = it; ctx.getSharedPreferences("apmia", android.content.Context.MODE_PRIVATE).edit().remove("status").apply()
        store.running = true; ctx.startForegroundService(Intent(ctx, PollService::class.java)); msg = "Paired and started." }.onFailure { msg = it.message ?: "Could not pair." } } }
    val scan = rememberLauncherForActivityResult(ScanContract()) { r ->
        val text = r.contents ?: return@rememberLauncherForActivityResult
        val link = parsePairLink(text)
        if (link == null) msg = "That is not the pairing code from the PC." else { address = link.address; pin = link.pin; code = link.code; msg = "Pairing…"; pair() }
    }
    val sims = remember { simOptions(ctx) }
    LazyColumn(Modifier.fillMaxSize().padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
        item { Text("Settings", style = MaterialTheme.typography.headlineSmall, fontWeight = FontWeight.Bold) }
        item { Button({ scan.launch(ScanOptions().setDesiredBarcodeFormats(ScanOptions.QR_CODE).setPrompt("Scan the code shown on the PC").setBeepEnabled(false).setOrientationLocked(true)) }, Modifier.fillMaxWidth()) { Text("Scan the code on the PC") } }
        item { OutlinedTextField(address, { address = it }, Modifier.fillMaxWidth(), label = { Text("Relay address") }, singleLine = true) }
        item { OutlinedTextField(pin, { pin = it }, Modifier.fillMaxWidth(), label = { Text("Certificate fingerprint (SHA-256)") }, singleLine = true) }
        item { OutlinedTextField(code, { code = it }, Modifier.fillMaxWidth(), label = { Text("Pairing code") }, singleLine = true) }
        item { OutlinedTextField(name, { name = it }, Modifier.fillMaxWidth(), label = { Text("Phone name") }, singleLine = true) }
        item { Button({ pair() }, Modifier.fillMaxWidth()) { Text("Pair") } }
        if (msg.isNotEmpty()) item { Text(msg, color = MaterialTheme.colorScheme.primary) }
        item { Text("SIM for SMS", style = MaterialTheme.typography.titleSmall) }
        items(sims) { (label, id) -> Row(Modifier.fillMaxWidth().clickable { store.simSub = id; sim = id }, verticalAlignment = Alignment.CenterVertically) { RadioButton(sim == id, { store.simSub = id; sim = id }); Text(label) } }
        item { Text("The PC chooses the SIM number to send to from each device's own network; this is the SIM of this phone that sends.", style = MaterialTheme.typography.bodySmall) }
        item { Text("Paired: " + (if (!s.paired) "no" else if (s.refused) "NO - the PC does not know this phone" else "yes"), fontWeight = FontWeight.SemiBold) }
        item { OutlinedButton({ confirmClear = true }, Modifier.fillMaxWidth()) { Icon(Icons.Default.Delete, null); Spacer(Modifier.width(8.dp)); Text("Clear history (${s.history.size + s.log.lines().count { it.isNotBlank() }})") } }
        item { Text("What happened (newest first)", style = MaterialTheme.typography.titleSmall) }
        item { SelectionContainer { Text(s.log.ifEmpty { "nothing yet" }, style = MaterialTheme.typography.bodySmall) } }
    }
    if (confirmClear) AlertDialog(onDismissRequest = { confirmClear = false }, title = { Text("Clear the history?") }, text = { Text("Removes the commands list and the What happened log on this phone only. The PC keeps its own record.") },
        confirmButton = { TextButton({ History.clear(ctx); EventLog.clear(ctx); confirmClear = false }) { Text("Clear") } }, dismissButton = { TextButton({ confirmClear = false }) { Text("Cancel") } })
}

/** "Phone's default" plus every active SIM, by slot and carrier name (never the number). Needs the Phone permission. */
private fun simOptions(ctx: android.content.Context): List<Pair<String, Int>> {
    val out = mutableListOf("Phone's default SIM for SMS" to -1)
    try { ctx.getSystemService(android.telephony.SubscriptionManager::class.java).activeSubscriptionInfoList?.sortedBy { it.simSlotIndex }?.forEach { out.add("SIM ${it.simSlotIndex + 1} (${it.carrierName})" to it.subscriptionId) } } catch (e: SecurityException) { }
    return out
}
