package com.nexus.android.ui.screens

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.net.Uri
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.OutlinedTextFieldDefaults
import androidx.compose.material3.Switch
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.nexus.android.protocol.ConnectionState
import com.nexus.android.ui.components.NexusCard
import com.nexus.android.ui.components.NexusPrimaryButton
import com.nexus.android.ui.components.NexusSecondaryButton
import com.nexus.android.ui.components.NexusSegmentedControl
import com.nexus.android.ui.state.NexusUiState
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusIcons
import com.nexus.android.ui.theme.NexusTokens
import org.json.JSONArray
import org.json.JSONObject
import java.text.DateFormat
import java.util.Date
import java.util.UUID

enum class ProductivityTab(val routeArg: String, val label: String) {
    CONTINUITY("continuity", "Continuity"),
    WORKSPACE("workspace", "Workspace"),
    AUTOMATION("automation", "Automation");

    companion object {
        fun fromRouteArg(raw: String?): ProductivityTab =
            entries.firstOrNull { it.routeArg.equals(raw, ignoreCase = true) } ?: CONTINUITY
    }
}

data class PinnedWorkspaceItem(
    val id: String,
    val title: String,
    val content: String,
    val isLink: Boolean,
    val createdAtMs: Long
)

enum class AndroidAutomationTrigger(val label: String) {
    PC_CONNECTED("PC connects"),
    PC_DISCONNECTED("PC disconnects"),
    BATTERY_LOW("Battery ≤ 20%"),
    CHARGING_STARTED("Charging started")
}

enum class AndroidAutomationAction(val label: String) {
    SHOW_ALERT("Show status alert"),
    PING_PC("Ping PC"),
    REFRESH_STATUS("Refresh status")
}

data class AndroidAutomationRule(
    val id: String,
    val name: String,
    val trigger: AndroidAutomationTrigger,
    val action: AndroidAutomationAction,
    val isEnabled: Boolean,
    val lastRunMs: Long?,
    val lastResult: String
)

private object ProductivityStore {
    private const val PREFS_NAME = "nexus_productivity_prefs"
    private const val KEY_WORKSPACE_ITEMS = "workspace_items"
    private const val KEY_AUTOMATION_RULES = "automation_rules"

    fun loadWorkspaceItems(context: Context): List<PinnedWorkspaceItem> = runCatching {
        val raw = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .getString(KEY_WORKSPACE_ITEMS, "[]") ?: "[]"
        val arr = JSONArray(raw)
        buildList(arr.length()) {
            for (i in 0 until arr.length()) {
                val obj = arr.getJSONObject(i)
                add(
                    PinnedWorkspaceItem(
                        id = obj.getString("id"),
                        title = obj.getString("title"),
                        content = obj.getString("content"),
                        isLink = obj.optBoolean("isLink", false),
                        createdAtMs = obj.optLong("createdAtMs", System.currentTimeMillis())
                    )
                )
            }
        }
    }.getOrDefault(emptyList())

    fun saveWorkspaceItems(context: Context, items: List<PinnedWorkspaceItem>) {
        val arr = JSONArray()
        items.forEach { item ->
            arr.put(
                JSONObject()
                    .put("id", item.id)
                    .put("title", item.title)
                    .put("content", item.content)
                    .put("isLink", item.isLink)
                    .put("createdAtMs", item.createdAtMs)
            )
        }
        context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .edit()
            .putString(KEY_WORKSPACE_ITEMS, arr.toString())
            .apply()
    }

    fun loadRules(context: Context): List<AndroidAutomationRule> = runCatching {
        val raw = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .getString(KEY_AUTOMATION_RULES, "[]") ?: "[]"
        val arr = JSONArray(raw)
        buildList(arr.length()) {
            for (i in 0 until arr.length()) {
                val obj = arr.getJSONObject(i)
                val trigger = AndroidAutomationTrigger.entries.firstOrNull {
                    it.name == obj.optString("trigger")
                } ?: AndroidAutomationTrigger.PC_CONNECTED
                val action = AndroidAutomationAction.entries.firstOrNull {
                    it.name == obj.optString("action")
                } ?: AndroidAutomationAction.SHOW_ALERT
                add(
                    AndroidAutomationRule(
                        id = obj.getString("id"),
                        name = obj.getString("name"),
                        trigger = trigger,
                        action = action,
                        isEnabled = obj.optBoolean("isEnabled", true),
                        lastRunMs = if (obj.has("lastRunMs") && !obj.isNull("lastRunMs")) obj.getLong("lastRunMs") else null,
                        lastResult = obj.optString("lastResult", "Ready")
                    )
                )
            }
        }
    }.getOrDefault(emptyList())

    fun saveRules(context: Context, rules: List<AndroidAutomationRule>) {
        val arr = JSONArray()
        rules.forEach { r ->
            val obj = JSONObject()
                .put("id", r.id)
                .put("name", r.name)
                .put("trigger", r.trigger.name)
                .put("action", r.action.name)
                .put("isEnabled", r.isEnabled)
                .put("lastResult", r.lastResult)
            if (r.lastRunMs != null) obj.put("lastRunMs", r.lastRunMs)
            arr.put(obj)
        }
        context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
            .edit()
            .putString(KEY_AUTOMATION_RULES, arr.toString())
            .apply()
    }
}

private fun isValidHttpUrl(raw: String): Boolean = runCatching {
    val uri = Uri.parse(raw.trim())
    val scheme = uri.scheme?.lowercase()
    (scheme == "http" || scheme == "https") && !uri.host.isNullOrBlank()
}.getOrDefault(false)

private fun copyToAndroidClipboard(context: Context, label: String, text: String) {
    val cm = context.getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager ?: return
    cm.setPrimaryClip(ClipData.newPlainText(label, text))
}

private fun formatShortTime(epochMs: Long): String =
    DateFormat.getDateTimeInstance(DateFormat.SHORT, DateFormat.SHORT).format(Date(epochMs))

@Composable
fun ProductivityScreen(
    state: NexusUiState,
    initialTab: ProductivityTab = ProductivityTab.CONTINUITY,
    onSendClipboard: () -> Unit = {},
    onSendPing: () -> Unit = {},
    onOpenFiles: () -> Unit = {},
    onOpenScreenMirror: () -> Unit = {},
    onOpenPcDisplay: () -> Unit = {},
    onOpenWebcam: () -> Unit = {},
    onNavigateBack: () -> Unit = {},
    modifier: Modifier = Modifier
) {
    val context = LocalContext.current
    val semantic = LocalNexusSemanticColors.current
    val isConnected = state.connectionState == ConnectionState.PairedReady

    var selectedTab by rememberSaveable { mutableStateOf(initialTab) }
    var handoffText by remember { mutableStateOf("") }
    var handoffStatus by remember { mutableStateOf<String?>(null) }

    var workspaceItems by remember { mutableStateOf(ProductivityStore.loadWorkspaceItems(context)) }
    var newItemTitle by remember { mutableStateOf("") }
    var newItemContent by remember { mutableStateOf("") }
    var workspaceStatus by remember { mutableStateOf<String?>(null) }

    var automationRules by remember { mutableStateOf(ProductivityStore.loadRules(context)) }
    var newRuleName by remember { mutableStateOf("") }
    var newRuleTrigger by remember { mutableStateOf(AndroidAutomationTrigger.PC_CONNECTED) }
    var newRuleAction by remember { mutableStateOf(AndroidAutomationAction.SHOW_ALERT) }
    var automationStatus by remember { mutableStateOf<String?>(null) }

    val textFieldColors = OutlinedTextFieldDefaults.colors(
        focusedContainerColor = semantic.secondarySurface,
        unfocusedContainerColor = semantic.secondarySurface,
        focusedBorderColor = semantic.accent,
        unfocusedBorderColor = semantic.cardBorder,
        focusedTextColor = semantic.textPrimary,
        unfocusedTextColor = semantic.textPrimary
    )

    LazyColumn(
        modifier = modifier
            .fillMaxSize()
            .padding(horizontal = NexusTokens.ScreenHorizontalPadding, vertical = 12.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        // Header Row
        item {
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                IconButton(onClick = onNavigateBack) {
                    Icon(
                        imageVector = Icons.AutoMirrored.Filled.ArrowBack,
                        contentDescription = "Back",
                        tint = semantic.textPrimary
                    )
                }
                Column(modifier = Modifier.weight(1f)) {
                    Text(
                        text = "Productivity",
                        style = MaterialTheme.typography.headlineSmall,
                        color = semantic.textPrimary
                    )
                    Text(
                        text = if (isConnected) "Connected to ${state.activeHostName ?: "PC"}" else "PC offline · local features ready",
                        style = MaterialTheme.typography.bodySmall,
                        color = if (isConnected) semantic.accent else semantic.textSecondary
                    )
                }
                ProductivityBadge(
                    text = if (isConnected) "Live" else "Local",
                    highlighted = isConnected
                )
            }
        }

        // Segmented Tabs
        item {
            NexusSegmentedControl(
                options = ProductivityTab.entries.map { it to it.label },
                selected = selectedTab,
                onSelected = { selectedTab = it },
                modifier = Modifier.fillMaxWidth()
            )
        }

        when (selectedTab) {
            ProductivityTab.CONTINUITY -> {
                item {
                    NexusCard {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Text(
                                text = "Quick handoff to PC",
                                style = MaterialTheme.typography.titleMedium,
                                color = semantic.textPrimary
                            )
                            ProductivityBadge(text = "Clipboard", highlighted = isConnected)
                        }
                        Text(
                            text = "Paste a link or note to copy locally and push directly to your Windows PC clipboard.",
                            style = MaterialTheme.typography.bodySmall,
                            color = semantic.textSecondary
                        )
                        OutlinedTextField(
                            value = handoffText,
                            onValueChange = { handoffText = it },
                            label = { Text("Link or note") },
                            shape = RoundedCornerShape(NexusTokens.SearchCornerRadius),
                            colors = textFieldColors,
                            modifier = Modifier.fillMaxWidth(),
                            minLines = 2,
                            maxLines = 4
                        )
                        NexusPrimaryButton(
                            text = if (isConnected) "Copy & send to PC" else "Copy locally",
                            onClick = {
                                val text = handoffText.trim()
                                if (text.isEmpty()) {
                                    handoffStatus = "Enter a link or note first."
                                } else {
                                    copyToAndroidClipboard(context, "Nexus Handoff", text)
                                    if (isConnected) {
                                        onSendClipboard()
                                        handoffStatus = "Copied and sent to ${state.activeHostName ?: "PC"} clipboard."
                                    } else {
                                        handoffStatus = "Copied locally. Connect to PC to send."
                                    }
                                    handoffText = ""
                                }
                            },
                            modifier = Modifier.fillMaxWidth()
                        )
                        handoffStatus?.let { msg ->
                            Text(
                                text = msg,
                                style = MaterialTheme.typography.bodySmall,
                                color = semantic.accent
                            )
                        }
                    }
                }

                // Quick Jump Grid
                item {
                    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        Text(
                            text = "Quick jump",
                            style = MaterialTheme.typography.titleMedium,
                            color = semantic.textPrimary
                        )
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            QuickJumpChip("Files", Modifier.weight(1f), onOpenFiles)
                            QuickJumpChip("Mirror", Modifier.weight(1f), onOpenScreenMirror)
                        }
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            QuickJumpChip("2nd screen", Modifier.weight(1f), onOpenPcDisplay)
                            QuickJumpChip("Webcam", Modifier.weight(1f), onOpenWebcam)
                        }
                    }
                }

                // Live Activity
                item {
                    NexusCard {
                        Text(
                            text = "Recent activity",
                            style = MaterialTheme.typography.titleMedium,
                            color = semantic.textPrimary
                        )
                        val recentTransfers = state.transferHistory.take(4)
                        val recentClips = state.clipboardHistoryEntries.take(3)
                        if (recentTransfers.isEmpty() && recentClips.isEmpty()) {
                            Text(
                                text = "Recent file transfers and clipboard sync items will appear here automatically.",
                                style = MaterialTheme.typography.bodySmall,
                                color = semantic.textSecondary
                            )
                        } else {
                            recentTransfers.forEach { entry ->
                                ActivityRow(
                                    badge = "File",
                                    title = entry.fileName,
                                    subtitle = "${entry.finalStatus} · ${entry.peerDeviceName}"
                                )
                            }
                            recentClips.forEach { clip ->
                                val preview = clip.text.replace('\n', ' ').take(60)
                                ActivityRow(
                                    badge = "Clip",
                                    title = preview.ifBlank { "Clipboard item" },
                                    subtitle = clip.direction
                                )
                            }
                        }
                    }
                }
            }

            ProductivityTab.WORKSPACE -> {
                item {
                    NexusCard {
                        Text(
                            text = "Pin a note or link",
                            style = MaterialTheme.typography.titleMedium,
                            color = semantic.textPrimary
                        )
                        Text(
                            text = "Saved privately on your phone for quick copy, open, or handoff to PC.",
                            style = MaterialTheme.typography.bodySmall,
                            color = semantic.textSecondary
                        )
                        OutlinedTextField(
                            value = newItemTitle,
                            onValueChange = { newItemTitle = it },
                            label = { Text("Title (optional)") },
                            shape = RoundedCornerShape(NexusTokens.SearchCornerRadius),
                            colors = textFieldColors,
                            singleLine = true,
                            modifier = Modifier.fillMaxWidth()
                        )
                        OutlinedTextField(
                            value = newItemContent,
                            onValueChange = { newItemContent = it },
                            label = { Text("Note or URL") },
                            shape = RoundedCornerShape(NexusTokens.SearchCornerRadius),
                            colors = textFieldColors,
                            minLines = 2,
                            maxLines = 4,
                            modifier = Modifier.fillMaxWidth()
                        )
                        NexusPrimaryButton(
                            text = "Pin item",
                            enabled = newItemContent.isNotBlank(),
                            onClick = {
                                val content = newItemContent.trim()
                                val isLink = isValidHttpUrl(content)
                                val title = newItemTitle.trim().ifBlank {
                                    if (isLink) Uri.parse(content).host ?: "Link" else content.take(36)
                                }
                                val next = listOf(
                                    PinnedWorkspaceItem(
                                        id = UUID.randomUUID().toString(),
                                        title = title,
                                        content = content,
                                        isLink = isLink,
                                        createdAtMs = System.currentTimeMillis()
                                    )
                                ) + workspaceItems
                                workspaceItems = next
                                ProductivityStore.saveWorkspaceItems(context, next)
                                newItemTitle = ""
                                newItemContent = ""
                                workspaceStatus = if (isLink) "Pinned link." else "Pinned note."
                            },
                            modifier = Modifier.fillMaxWidth()
                        )
                        workspaceStatus?.let {
                            Text(text = it, style = MaterialTheme.typography.bodySmall, color = semantic.accent)
                        }
                    }
                }

                if (workspaceItems.isEmpty()) {
                    item {
                        NexusCard {
                            Text(
                                text = "No pinned items yet",
                                style = MaterialTheme.typography.titleSmall,
                                color = semantic.textPrimary
                            )
                            Text(
                                text = "Pin a link or note above to keep it ready anytime.",
                                style = MaterialTheme.typography.bodySmall,
                                color = semantic.textSecondary
                            )
                        }
                    }
                } else {
                    items(workspaceItems, key = { it.id }) { item ->
                        NexusCard {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Text(
                                    text = item.title,
                                    style = MaterialTheme.typography.titleSmall,
                                    color = semantic.textPrimary,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                    modifier = Modifier.weight(1f)
                                )
                                Spacer(Modifier.width(8.dp))
                                ProductivityBadge(text = if (item.isLink) "Link" else "Note", highlighted = item.isLink)
                            }
                            Text(
                                text = item.content,
                                style = MaterialTheme.typography.bodySmall,
                                color = semantic.textSecondary,
                                maxLines = 2,
                                overflow = TextOverflow.Ellipsis
                            )
                            Text(
                                text = formatShortTime(item.createdAtMs),
                                style = MaterialTheme.typography.labelSmall,
                                color = semantic.textMuted
                            )
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(6.dp)
                            ) {
                                if (item.isLink) {
                                    TextButton(onClick = {
                                        runCatching {
                                            context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(item.content)))
                                        }
                                    }) { Text("Open", color = semantic.accent) }
                                }
                                TextButton(onClick = {
                                    copyToAndroidClipboard(context, item.title, item.content)
                                    workspaceStatus = "Copied \"${item.title}\"."
                                }) { Text("Copy", color = semantic.textPrimary) }
                                TextButton(onClick = {
                                    copyToAndroidClipboard(context, item.title, item.content)
                                    if (isConnected) {
                                        onSendClipboard()
                                        workspaceStatus = "Sent \"${item.title}\" to PC."
                                    } else {
                                        workspaceStatus = "Copied locally (PC offline)."
                                    }
                                }) { Text("Send", color = semantic.accent) }
                                Spacer(Modifier.weight(1f))
                                TextButton(onClick = {
                                    val next = workspaceItems.filterNot { it.id == item.id }
                                    workspaceItems = next
                                    ProductivityStore.saveWorkspaceItems(context, next)
                                }) { Text("Delete", color = MaterialTheme.colorScheme.error) }
                            }
                        }
                    }
                }
            }

            ProductivityTab.AUTOMATION -> {
                item {
                    NexusCard {
                        Text(
                            text = "Create automation rule",
                            style = MaterialTheme.typography.titleMedium,
                            color = semantic.textPrimary
                        )
                        Text(
                            text = "Save quick trigger-based actions and test them anytime.",
                            style = MaterialTheme.typography.bodySmall,
                            color = semantic.textSecondary
                        )
                        OutlinedTextField(
                            value = newRuleName,
                            onValueChange = { newRuleName = it },
                            label = { Text("Rule name (optional)") },
                            shape = RoundedCornerShape(NexusTokens.SearchCornerRadius),
                            colors = textFieldColors,
                            singleLine = true,
                            modifier = Modifier.fillMaxWidth()
                        )
                        Text("When", style = MaterialTheme.typography.labelMedium, color = semantic.textSecondary)
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .horizontalScroll(rememberScrollState()),
                            horizontalArrangement = Arrangement.spacedBy(6.dp)
                        ) {
                            AndroidAutomationTrigger.entries.forEach { trigger ->
                                SelectableChip(
                                    label = trigger.label,
                                    selected = newRuleTrigger == trigger,
                                    onClick = { newRuleTrigger = trigger }
                                )
                            }
                        }
                        Text("Then", style = MaterialTheme.typography.labelMedium, color = semantic.textSecondary)
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .horizontalScroll(rememberScrollState()),
                            horizontalArrangement = Arrangement.spacedBy(6.dp)
                        ) {
                            AndroidAutomationAction.entries.forEach { action ->
                                SelectableChip(
                                    label = action.label,
                                    selected = newRuleAction == action,
                                    onClick = { newRuleAction = action }
                                )
                            }
                        }
                        NexusPrimaryButton(
                            text = "Add rule",
                            onClick = {
                                val name = newRuleName.trim().ifBlank {
                                    "${newRuleTrigger.label} → ${newRuleAction.label}"
                                }
                                val next = listOf(
                                    AndroidAutomationRule(
                                        id = UUID.randomUUID().toString(),
                                        name = name,
                                        trigger = newRuleTrigger,
                                        action = newRuleAction,
                                        isEnabled = true,
                                        lastRunMs = null,
                                        lastResult = "Ready"
                                    )
                                ) + automationRules
                                automationRules = next
                                ProductivityStore.saveRules(context, next)
                                newRuleName = ""
                                automationStatus = "Added rule \"$name\"."
                            },
                            modifier = Modifier.fillMaxWidth()
                        )
                        automationStatus?.let {
                            Text(text = it, style = MaterialTheme.typography.bodySmall, color = semantic.accent)
                        }
                    }
                }

                if (automationRules.isEmpty()) {
                    item {
                        NexusCard {
                            Text(
                                text = "No automation rules yet",
                                style = MaterialTheme.typography.titleSmall,
                                color = semantic.textPrimary
                            )
                            Text(
                                text = "Add a rule above to keep quick actions one tap away.",
                                style = MaterialTheme.typography.bodySmall,
                                color = semantic.textSecondary
                            )
                        }
                    }
                } else {
                    items(automationRules, key = { it.id }) { rule ->
                        NexusCard {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.SpaceBetween,
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Text(
                                    text = rule.name,
                                    style = MaterialTheme.typography.titleSmall,
                                    color = semantic.textPrimary,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                    modifier = Modifier.weight(1f)
                                )
                                Switch(
                                    checked = rule.isEnabled,
                                    onCheckedChange = { checked ->
                                        val next = automationRules.map {
                                            if (it.id == rule.id) it.copy(isEnabled = checked) else it
                                        }
                                        automationRules = next
                                        ProductivityStore.saveRules(context, next)
                                    },
                                    colors = SwitchDefaults.colors(
                                        checkedThumbColor = MaterialTheme.colorScheme.onPrimary,
                                        checkedTrackColor = semantic.accent
                                    )
                                )
                            }
                            Row(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalAlignment = Alignment.CenterVertically) {
                                ProductivityBadge(text = rule.trigger.label, highlighted = false)
                                Text("→", color = semantic.textMuted, fontSize = 12.sp)
                                ProductivityBadge(text = rule.action.label, highlighted = true)
                            }
                            Text(
                                text = "${rule.lastRunMs?.let { "Last run ${formatShortTime(it)}" } ?: "Not run yet"} · ${rule.lastResult}",
                                style = MaterialTheme.typography.labelSmall,
                                color = semantic.textMuted
                            )
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(8.dp)
                            ) {
                                NexusSecondaryButton(
                                    text = "Run now",
                                    onClick = {
                                        val result = when (rule.action) {
                                            AndroidAutomationAction.SHOW_ALERT -> "Status alert triggered"
                                            AndroidAutomationAction.PING_PC -> if (isConnected) {
                                                onSendPing(); "Ping sent to PC"
                                            } else "Skipped (PC offline)"
                                            AndroidAutomationAction.REFRESH_STATUS -> if (isConnected) {
                                                onSendPing(); "Status refreshed"
                                            } else "Skipped (PC offline)"
                                        }
                                        val next = automationRules.map {
                                            if (it.id == rule.id) it.copy(lastRunMs = System.currentTimeMillis(), lastResult = result) else it
                                        }
                                        automationRules = next
                                        ProductivityStore.saveRules(context, next)
                                        automationStatus = "Ran \"${rule.name}\": $result."
                                    },
                                    modifier = Modifier.weight(1f)
                                )
                                TextButton(onClick = {
                                    val next = automationRules.filterNot { it.id == rule.id }
                                    automationRules = next
                                    ProductivityStore.saveRules(context, next)
                                }) {
                                    Text("Delete", color = MaterialTheme.colorScheme.error)
                                }
                            }
                        }
                    }
                }
            }
        }

        item { Spacer(Modifier.height(16.dp)) }
    }
}

@Composable
private fun ProductivityBadge(text: String, highlighted: Boolean) {
    val semantic = LocalNexusSemanticColors.current
    Box(
        modifier = Modifier
            .clip(RoundedCornerShape(6.dp))
            .background(if (highlighted) semantic.selectedBackground else semantic.secondarySurface)
            .border(1.dp, if (highlighted) semantic.accent.copy(alpha = 0.45f) else semantic.cardBorder, RoundedCornerShape(6.dp))
            .padding(horizontal = 8.dp, vertical = 3.dp)
    ) {
        Text(
            text = text,
            fontSize = 10.sp,
            fontWeight = FontWeight.SemiBold,
            color = if (highlighted) semantic.accent else semantic.textSecondary
        )
    }
}

@Composable
private fun SelectableChip(label: String, selected: Boolean, onClick: () -> Unit) {
    val semantic = LocalNexusSemanticColors.current
    Box(
        modifier = Modifier
            .clip(RoundedCornerShape(8.dp))
            .background(if (selected) semantic.selectedBackground else semantic.secondarySurface)
            .border(1.dp, if (selected) semantic.accent else semantic.cardBorder, RoundedCornerShape(8.dp))
            .clickable(onClick = onClick)
            .padding(horizontal = 10.dp, vertical = 7.dp)
    ) {
        Text(
            text = label,
            fontSize = 12.sp,
            fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Normal,
            color = if (selected) semantic.accent else semantic.textSecondary
        )
    }
}

@Composable
private fun QuickJumpChip(title: String, modifier: Modifier = Modifier, onClick: () -> Unit) {
    val semantic = LocalNexusSemanticColors.current
    Box(
        modifier = modifier
            .clip(RoundedCornerShape(10.dp))
            .background(semantic.secondarySurface)
            .border(1.dp, semantic.cardBorder, RoundedCornerShape(10.dp))
            .clickable(onClick = onClick)
            .padding(horizontal = 12.dp, vertical = 12.dp),
        contentAlignment = Alignment.CenterStart
    ) {
        Text(
            text = title,
            style = MaterialTheme.typography.labelLarge,
            color = semantic.textPrimary
        )
    }
}

@Composable
private fun ActivityRow(badge: String, title: String, subtitle: String) {
    val semantic = LocalNexusSemanticColors.current
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(10.dp))
            .background(semantic.secondarySurface)
            .border(1.dp, semantic.cardBorder, RoundedCornerShape(10.dp))
            .padding(horizontal = 10.dp, vertical = 8.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(10.dp)
    ) {
        ProductivityBadge(text = badge, highlighted = true)
        Column(modifier = Modifier.weight(1f)) {
            Text(
                text = title,
                style = MaterialTheme.typography.bodySmall,
                fontWeight = FontWeight.SemiBold,
                color = semantic.textPrimary,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
            Text(
                text = subtitle,
                style = MaterialTheme.typography.labelSmall,
                color = semantic.textSecondary,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
        }
    }
}
