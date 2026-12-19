package com.nexus.android.calls

import android.Manifest
import android.app.role.RoleManager
import android.bluetooth.BluetoothManager
import android.content.ContentResolver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.database.ContentObserver
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.CallLog
import android.provider.ContactsContract
import android.telecom.PhoneAccountHandle
import android.telecom.TelecomManager
import android.telephony.PhoneStateListener
import android.telephony.SubscriptionManager
import android.telephony.TelephonyCallback
import android.telephony.TelephonyManager
import androidx.core.content.ContextCompat
import com.nexus.android.protocol.CallEntryDto
import com.nexus.android.protocol.CallEntryTypes
import com.nexus.android.protocol.CallSimAccountDto
import com.nexus.android.protocol.CallsAckStatuses
import com.nexus.android.protocol.CallsActions
import com.nexus.android.protocol.CallsCommandAckPayload
import com.nexus.android.protocol.CallsCommandPayload
import com.nexus.android.protocol.CallsLiveStatePayload
import com.nexus.android.protocol.CallsLiveStates
import com.nexus.android.protocol.CallsPeer
import com.nexus.android.protocol.CallsProtocolBounds
import com.nexus.android.protocol.CallsProtocolValidator
import com.nexus.android.protocol.CallsProviders
import com.nexus.android.protocol.CallsRequestPayload
import com.nexus.android.protocol.CallsSnapshotKinds
import com.nexus.android.protocol.CallsSnapshotPayload
import com.nexus.android.protocol.CallsStatusPayload
import com.nexus.android.protocol.ContactEntryDto
import com.nexus.android.protocol.MessageTypes
import com.nexus.android.protocol.ProtocolEnvelope
import com.nexus.android.protocol.ProtocolJson
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import java.time.Instant
import java.util.UUID
import java.util.concurrent.Executors

data class CallsPermissionSnapshot(
    val hasCallLog: Boolean = false,
    val hasContacts: Boolean = false,
    val hasCallPhone: Boolean = false,
    val hasPhoneState: Boolean = false,
    val hasAnswerCalls: Boolean = false,
    val hasTelephony: Boolean = false,
    val hasBluetoothConnect: Boolean = false,
    val hasCallScreeningRole: Boolean = false
)

data class CallsUiState(
    val isConnected: Boolean = false,
    val enabledForActiveHost: Boolean = false,
    val permissions: CallsPermissionSnapshot = CallsPermissionSnapshot(),
    val recentCount: Int = 0,
    val contactCount: Int = 0,
    val liveCallState: String = CallsLiveStates.IDLE,
    val activeCallerLabel: String? = null,
    val statusMessage: String = "Off by default"
)

data class CallActionResult(
    val status: String,
    val detail: String? = null
)

interface CallsPlatformGateway {
    fun checkPermissions(): CallsPermissionSnapshot
    fun queryRecentCalls(limit: Int = CallsProtocolBounds.MAX_RECENT_ITEMS): List<CallEntryDto>
    fun queryContacts(limit: Int = CallsProtocolBounds.MAX_CONTACT_ITEMS): List<ContactEntryDto>
    fun querySimAccounts(): List<CallSimAccountDto> = emptyList()
    fun queryBluetoothDeviceName(): String? = null
    fun hasWhatsAppInstalled(): Boolean = false
    fun lookupContactName(phoneNumber: String): String?
    fun currentCallState(): Pair<String, String?>
    fun placeCall(sanitizedNumber: String, provider: String = CallsProviders.SIM, simId: String? = null): CallActionResult
    fun openSms(sanitizedNumber: String, provider: String = CallsProviders.SIM): CallActionResult =
        CallActionResult(CallsAckStatuses.UNSUPPORTED, "SMS unavailable")
    fun answerCall(): CallActionResult
    fun endCall(): CallActionResult
    fun startObservers(
        observePhoneState: Boolean,
        observeCallLog: Boolean,
        onPhoneStateChanged: (callState: String, incomingNumber: String?) -> Unit,
        onCallLogChanged: () -> Unit
    )
    fun stopObservers()
}

class AndroidCallsPlatformGateway(private val context: Context) : CallsPlatformGateway {
    private val observerLock = Any()
    private var telephonyCallback: Any? = null
    @Suppress("DEPRECATION")
    private var legacyPhoneListener: PhoneStateListener? = null
    private var callLogObserver: ContentObserver? = null

    override fun checkPermissions(): CallsPermissionSnapshot {
        fun granted(perm: String) =
            ContextCompat.checkSelfPermission(context, perm) == PackageManager.PERMISSION_GRANTED
        val hasTelephony = context.packageManager.hasSystemFeature(PackageManager.FEATURE_TELEPHONY)
        val hasBtConnect = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            granted(Manifest.permission.BLUETOOTH_CONNECT)
        } else {
            true
        }
        val hasScreening = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            runCatching {
                val rm = context.getSystemService(RoleManager::class.java)
                rm?.isRoleHeld(RoleManager.ROLE_CALL_SCREENING) == true
            }.getOrDefault(false)
        } else {
            false
        }
        return CallsPermissionSnapshot(
            hasCallLog = granted(Manifest.permission.READ_CALL_LOG),
            hasContacts = granted(Manifest.permission.READ_CONTACTS),
            hasCallPhone = granted(Manifest.permission.CALL_PHONE),
            hasPhoneState = granted(Manifest.permission.READ_PHONE_STATE),
            hasAnswerCalls = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                granted(Manifest.permission.ANSWER_PHONE_CALLS)
            } else {
                false
            },
            hasTelephony = hasTelephony,
            hasBluetoothConnect = hasBtConnect,
            hasCallScreeningRole = hasScreening
        )
    }

    override fun queryRecentCalls(limit: Int): List<CallEntryDto> {
        val perms = checkPermissions()
        if (!perms.hasCallLog) return emptyList()
        val results = ArrayList<CallEntryDto>(limit.coerceAtMost(CallsProtocolBounds.MAX_RECENT_ITEMS))
        val resolver: ContentResolver = context.contentResolver
        val projection = arrayOf(
            CallLog.Calls._ID,
            CallLog.Calls.NUMBER,
            CallLog.Calls.CACHED_NAME,
            CallLog.Calls.TYPE,
            CallLog.Calls.DATE,
            CallLog.Calls.DURATION
        )
        runCatching {
            resolver.query(
                CallLog.Calls.CONTENT_URI,
                projection,
                null,
                null,
                "${CallLog.Calls.DATE} DESC"
            )?.use { cursor ->
                val idIdx = cursor.getColumnIndex(CallLog.Calls._ID)
                val numIdx = cursor.getColumnIndex(CallLog.Calls.NUMBER)
                val nameIdx = cursor.getColumnIndex(CallLog.Calls.CACHED_NAME)
                val typeIdx = cursor.getColumnIndex(CallLog.Calls.TYPE)
                val dateIdx = cursor.getColumnIndex(CallLog.Calls.DATE)
                val durIdx = cursor.getColumnIndex(CallLog.Calls.DURATION)
                while (cursor.moveToNext() && results.size < limit) {
                    val id = if (idIdx >= 0) cursor.getString(idIdx) ?: "${results.size}" else "${results.size}"
                    val rawNumber = if (numIdx >= 0) cursor.getString(numIdx).orEmpty().trim() else ""
                    val number = rawNumber.take(CallsProtocolBounds.MAX_PHONE_NUMBER_LENGTH)
                    val cachedName = if (nameIdx >= 0) cursor.getString(nameIdx).orEmpty().trim() else ""
                    val displayName = cachedName.ifBlank { number.ifBlank { "Private number" } }
                        .take(CallsProtocolBounds.MAX_DISPLAY_NAME_LENGTH)
                    val rawType = if (typeIdx >= 0) cursor.getInt(typeIdx) else 0
                    val callType = mapCallType(rawType)
                    val dateMs = if (dateIdx >= 0) cursor.getLong(dateIdx) else 0L
                    val durSec = if (durIdx >= 0) cursor.getLong(durIdx).coerceAtLeast(0L) else 0L
                    val ts = runCatching { Instant.ofEpochMilli(dateMs.coerceAtLeast(0L)).toString() }
                        .getOrElse { Instant.EPOCH.toString() }
                    results.add(
                        CallEntryDto(
                            id = id.take(CallsProtocolBounds.MAX_ID_LENGTH),
                            number = number,
                            displayName = displayName,
                            callType = callType,
                            timestampUtc = ts,
                            durationSeconds = durSec
                        )
                    )
                }
            }
        }
        return results
    }

    override fun queryContacts(limit: Int): List<ContactEntryDto> {
        val perms = checkPermissions()
        if (!perms.hasContacts) return emptyList()
        val results = ArrayList<ContactEntryDto>(limit.coerceAtMost(CallsProtocolBounds.MAX_CONTACT_ITEMS))
        val seenKeys = HashSet<String>()
        val resolver = context.contentResolver
        val projection = arrayOf(
            ContactsContract.CommonDataKinds.Phone.CONTACT_ID,
            ContactsContract.CommonDataKinds.Phone.DISPLAY_NAME_PRIMARY,
            ContactsContract.CommonDataKinds.Phone.NUMBER,
            ContactsContract.CommonDataKinds.Phone.NORMALIZED_NUMBER,
            ContactsContract.CommonDataKinds.Phone.TYPE
        )
        runCatching {
            resolver.query(
                ContactsContract.CommonDataKinds.Phone.CONTENT_URI,
                projection,
                null,
                null,
                "${ContactsContract.CommonDataKinds.Phone.DISPLAY_NAME_PRIMARY} ASC"
            )?.use { cursor ->
                val cidIdx = cursor.getColumnIndex(ContactsContract.CommonDataKinds.Phone.CONTACT_ID)
                val nameIdx = cursor.getColumnIndex(ContactsContract.CommonDataKinds.Phone.DISPLAY_NAME_PRIMARY)
                val numIdx = cursor.getColumnIndex(ContactsContract.CommonDataKinds.Phone.NUMBER)
                val normIdx = cursor.getColumnIndex(ContactsContract.CommonDataKinds.Phone.NORMALIZED_NUMBER)
                val typeIdx = cursor.getColumnIndex(ContactsContract.CommonDataKinds.Phone.TYPE)
                while (cursor.moveToNext() && results.size < limit) {
                    val number = (if (numIdx >= 0) cursor.getString(numIdx) else null).orEmpty().trim()
                        .take(CallsProtocolBounds.MAX_PHONE_NUMBER_LENGTH)
                    if (number.isBlank()) continue
                    val norm = (if (normIdx >= 0) cursor.getString(normIdx) else null).orEmpty().ifBlank { number }
                    val name = (if (nameIdx >= 0) cursor.getString(nameIdx) else null).orEmpty().trim()
                        .ifBlank { number }
                        .take(CallsProtocolBounds.MAX_DISPLAY_NAME_LENGTH)
                    val cid = if (cidIdx >= 0) cursor.getString(cidIdx).orEmpty() else "${results.size}"
                    val dedupKey = "$name|$norm"
                    if (!seenKeys.add(dedupKey)) continue
                    val rawType = if (typeIdx >= 0) cursor.getInt(typeIdx) else ContactsContract.CommonDataKinds.Phone.TYPE_OTHER
                    val label = mapNumberType(rawType)
                    results.add(
                        ContactEntryDto(
                            id = "${cid}_${results.size}".take(CallsProtocolBounds.MAX_ID_LENGTH),
                            displayName = name,
                            number = number,
                            numberType = label
                        )
                    )
                }
            }
        }
        return results
    }

    override fun lookupContactName(phoneNumber: String): String? {
        if (!checkPermissions().hasContacts || phoneNumber.isBlank()) return null
        return runCatching {
            val uri = Uri.withAppendedPath(ContactsContract.PhoneLookup.CONTENT_FILTER_URI, Uri.encode(phoneNumber))
            context.contentResolver.query(
                uri,
                arrayOf(ContactsContract.PhoneLookup.DISPLAY_NAME),
                null,
                null,
                null
            )?.use { cursor ->
                if (cursor.moveToFirst()) {
                    cursor.getString(0)?.takeIf { it.isNotBlank() }?.take(CallsProtocolBounds.MAX_DISPLAY_NAME_LENGTH)
                } else null
            }
        }.getOrNull()
    }

    @Suppress("DEPRECATION")
    override fun currentCallState(): Pair<String, String?> {
        val perms = checkPermissions()
        if (!perms.hasPhoneState) return CallsLiveStates.IDLE to null
        val tm = context.getSystemService(TelephonyManager::class.java) ?: return CallsLiveStates.IDLE to null
        val stateInt = runCatching { tm.callState }.getOrDefault(TelephonyManager.CALL_STATE_IDLE)
        return mapTelephonyState(stateInt) to null
    }

    override fun querySimAccounts(): List<CallSimAccountDto> {
        val perms = checkPermissions()
        if (!perms.hasPhoneState || !perms.hasTelephony) return emptyList()
        val sm = context.getSystemService(SubscriptionManager::class.java) ?: return emptyList()
        return runCatching {
            @Suppress("MissingPermission")
            val active = sm.activeSubscriptionInfoList.orEmpty()
            active.sortedBy { it.simSlotIndex }
                .map { info ->
                    val slotNum = info.simSlotIndex + 1
                    val carrier = info.carrierName?.toString()?.trim().takeUnless { it.isNullOrBlank() }
                        ?: info.displayName?.toString()?.trim().orEmpty()
                    val label = if (carrier.isNotEmpty()) "SIM $slotNum · $carrier" else "SIM $slotNum"
                    CallSimAccountDto(
                        id = info.subscriptionId.toString(),
                        label = label.take(CallsProtocolBounds.MAX_DISPLAY_NAME_LENGTH),
                        carrierName = carrier.take(64),
                        slotIndex = info.simSlotIndex
                    )
                }
        }.getOrDefault(emptyList())
    }

    override fun hasWhatsAppInstalled(): Boolean {
        val pm = context.packageManager
        return runCatching { pm.getPackageInfo("com.whatsapp", 0); true }.getOrDefault(false) ||
            runCatching { pm.getPackageInfo("com.whatsapp.w4b", 0); true }.getOrDefault(false)
    }

    @Suppress("MissingPermission")
    override fun queryBluetoothDeviceName(): String? {
        if (!checkPermissions().hasBluetoothConnect) return null
        return runCatching {
            val bm = context.getSystemService(BluetoothManager::class.java)
            bm?.adapter?.name?.trim()?.takeIf { it.isNotEmpty() }?.take(CallsProtocolBounds.MAX_DISPLAY_NAME_LENGTH)
        }.getOrNull()
    }

    override fun placeCall(sanitizedNumber: String, provider: String, simId: String?): CallActionResult {
        if (provider == CallsProviders.WHATSAPP) {
            return openWhatsAppChatOrCall(sanitizedNumber, forCall = true)
        }
        val perms = checkPermissions()
        if (!perms.hasTelephony) {
            return CallActionResult(CallsAckStatuses.UNSUPPORTED, "This Android device has no cellular calling radio.")
        }
        if (!perms.hasCallPhone) {
            return CallActionResult(
                CallsAckStatuses.PERMISSION_REQUIRED,
                "Allow Phone (CALL_PHONE) permission in Nexus Settings > Permissions on your phone."
            )
        }
        val tm = context.getSystemService(TelecomManager::class.java)
            ?: return CallActionResult(CallsAckStatuses.UNSUPPORTED, "Telecom service unavailable.")
        return try {
            val uri = Uri.fromParts("tel", sanitizedNumber, null)
            val extras = Bundle()
            if (!simId.isNullOrBlank()) {
                findPhoneAccountHandle(tm, simId)?.let { handle ->
                    extras.putParcelable(TelecomManager.EXTRA_PHONE_ACCOUNT_HANDLE, handle)
                }
            }
            tm.placeCall(uri, extras)
            CallActionResult(CallsAckStatuses.EXECUTED, "Placing call on phone...")
        } catch (_: SecurityException) {
            CallActionResult(CallsAckStatuses.PERMISSION_REQUIRED, "Phone permission denied by Android.")
        } catch (_: Exception) {
            CallActionResult(CallsAckStatuses.FAILED, "Unable to place call.")
        }
    }

    override fun openSms(sanitizedNumber: String, provider: String): CallActionResult {
        if (provider == CallsProviders.WHATSAPP) {
            return openWhatsAppChatOrCall(sanitizedNumber, forCall = false)
        }
        return try {
            val intent = Intent(Intent.ACTION_SENDTO, Uri.parse("smsto:${Uri.encode(sanitizedNumber)}")).apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            context.startActivity(intent)
            CallActionResult(CallsAckStatuses.DIALER_OPENED, "Opened SMS app on phone.")
        } catch (_: Exception) {
            CallActionResult(CallsAckStatuses.FAILED, "Unable to open SMS app.")
        }
    }

    private fun openWhatsAppChatOrCall(sanitizedNumber: String, forCall: Boolean): CallActionResult {
        val pkg = when {
            runCatching { context.packageManager.getPackageInfo("com.whatsapp", 0) }.isSuccess -> "com.whatsapp"
            runCatching { context.packageManager.getPackageInfo("com.whatsapp.w4b", 0) }.isSuccess -> "com.whatsapp.w4b"
            else -> return CallActionResult(CallsAckStatuses.UNSUPPORTED, "WhatsApp is not installed on your phone.")
        }
        val digitsOnly = sanitizedNumber.filter { it.isDigit() }
        if (digitsOnly.isEmpty()) {
            return CallActionResult(CallsAckStatuses.INVALID_PARAMETER, "WhatsApp requires a numeric phone number.")
        }
        return try {
            val intent = Intent(Intent.ACTION_VIEW, Uri.parse("https://wa.me/$digitsOnly")).apply {
                setPackage(pkg)
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            context.startActivity(intent)
            CallActionResult(
                CallsAckStatuses.DIALER_OPENED,
                if (forCall) "Opened WhatsApp on phone — tap Call."
                else "Opened WhatsApp chat on phone."
            )
        } catch (_: Exception) {
            CallActionResult(CallsAckStatuses.FAILED, "Unable to open WhatsApp.")
        }
    }

    @Suppress("MissingPermission", "DEPRECATION")
    private fun findPhoneAccountHandle(tm: TelecomManager, simId: String): PhoneAccountHandle? {
        val subIdInt = simId.toIntOrNull() ?: return null
        val telephony = context.getSystemService(TelephonyManager::class.java)
        val handles = runCatching { tm.callCapablePhoneAccounts }.getOrDefault(emptyList())
        for (handle in handles) {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R && telephony != null) {
                val mappedSubId = runCatching {
                    telephony.createForPhoneAccountHandle(handle)?.subscriptionId
                }.getOrNull()
                if (mappedSubId == subIdInt) return handle
            }
            if (handle.id.contains(simId)) return handle
        }
        return null
    }

    @Suppress("DEPRECATION")
    override fun answerCall(): CallActionResult {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.P) {
            return CallActionResult(CallsAckStatuses.UNSUPPORTED, "Remote answer requires Android 9 or newer.")
        }
        val perms = checkPermissions()
        if (!perms.hasAnswerCalls) {
            return CallActionResult(CallsAckStatuses.PERMISSION_REQUIRED, "Allow Answer Phone Calls permission on Android.")
        }
        val tm = context.getSystemService(TelecomManager::class.java)
            ?: return CallActionResult(CallsAckStatuses.UNSUPPORTED, "Telecom service unavailable.")
        return try {
            tm.acceptRingingCall()
            CallActionResult(CallsAckStatuses.EXECUTED, "Answered call on phone.")
        } catch (_: SecurityException) {
            CallActionResult(CallsAckStatuses.PERMISSION_REQUIRED, "Answer Phone Calls permission denied.")
        } catch (ex: Exception) {
            CallActionResult(CallsAckStatuses.FAILED, ex.message ?: "Failed to answer call.")
        }
    }

    @Suppress("DEPRECATION")
    override fun endCall(): CallActionResult {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.P) {
            return CallActionResult(CallsAckStatuses.UNSUPPORTED, "Remote hangup requires Android 9 or newer.")
        }
        val perms = checkPermissions()
        if (!perms.hasAnswerCalls) {
            return CallActionResult(CallsAckStatuses.PERMISSION_REQUIRED, "Allow Answer Phone Calls permission on Android.")
        }
        val tm = context.getSystemService(TelecomManager::class.java)
            ?: return CallActionResult(CallsAckStatuses.UNSUPPORTED, "Telecom service unavailable.")
        return try {
            val ended = tm.endCall()
            if (ended) CallActionResult(CallsAckStatuses.EXECUTED, "Call ended.")
            else CallActionResult(CallsAckStatuses.FAILED, "No active call to end.")
        } catch (_: SecurityException) {
            CallActionResult(CallsAckStatuses.PERMISSION_REQUIRED, "Answer Phone Calls permission denied.")
        } catch (ex: Exception) {
            CallActionResult(CallsAckStatuses.FAILED, ex.message ?: "Failed to end call.")
        }
    }

    @Suppress("DEPRECATION")
    override fun startObservers(
        observePhoneState: Boolean,
        observeCallLog: Boolean,
        onPhoneStateChanged: (String, String?) -> Unit,
        onCallLogChanged: () -> Unit
    ) {
        stopObservers()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
            NexusCallScreeningService.setIncomingNumberCallback { number ->
                onPhoneStateChanged(CallsLiveStates.RINGING, number)
            }
        }
        synchronized(observerLock) {
            if (observePhoneState) {
                val tm = context.getSystemService(TelephonyManager::class.java)
                if (tm != null) {
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                        val cb = object : TelephonyCallback(), TelephonyCallback.CallStateListener {
                            override fun onCallStateChanged(state: Int) {
                                onPhoneStateChanged(mapTelephonyState(state), null)
                            }
                        }
                        runCatching {
                            tm.registerTelephonyCallback(context.mainExecutor, cb)
                            telephonyCallback = cb
                        }
                    } else {
                        val listener = object : PhoneStateListener() {
                            @Deprecated("Deprecated in Java")
                            override fun onCallStateChanged(state: Int, phoneNumber: String?) {
                                onPhoneStateChanged(mapTelephonyState(state), phoneNumber?.takeIf { it.isNotBlank() })
                            }
                        }
                        runCatching {
                            tm.listen(listener, PhoneStateListener.LISTEN_CALL_STATE)
                            legacyPhoneListener = listener
                        }
                    }
                }
            }
            if (observeCallLog) {
                val obs = object : ContentObserver(Handler(Looper.getMainLooper())) {
                    override fun onChange(selfChange: Boolean) {
                        onCallLogChanged()
                    }
                }
                runCatching {
                    context.contentResolver.registerContentObserver(CallLog.Calls.CONTENT_URI, true, obs)
                    callLogObserver = obs
                }
            }
        }
    }

    @Suppress("DEPRECATION")
    override fun stopObservers() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
            NexusCallScreeningService.setIncomingNumberCallback(null)
        }
        synchronized(observerLock) {
            val tm = context.getSystemService(TelephonyManager::class.java)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                (telephonyCallback as? TelephonyCallback)?.let { cb ->
                    runCatching { tm?.unregisterTelephonyCallback(cb) }
                }
            }
            telephonyCallback = null
            legacyPhoneListener?.let { listener ->
                runCatching { tm?.listen(listener, PhoneStateListener.LISTEN_NONE) }
            }
            legacyPhoneListener = null
            callLogObserver?.let { obs ->
                runCatching { context.contentResolver.unregisterContentObserver(obs) }
            }
            callLogObserver = null
        }
    }

    private fun mapCallType(type: Int): String = when (type) {
        CallLog.Calls.INCOMING_TYPE -> CallEntryTypes.INCOMING
        CallLog.Calls.OUTGOING_TYPE -> CallEntryTypes.OUTGOING
        CallLog.Calls.MISSED_TYPE -> CallEntryTypes.MISSED
        CallLog.Calls.REJECTED_TYPE -> CallEntryTypes.REJECTED
        CallLog.Calls.BLOCKED_TYPE -> CallEntryTypes.BLOCKED
        CallLog.Calls.VOICEMAIL_TYPE -> CallEntryTypes.VOICEMAIL
        else -> CallEntryTypes.UNKNOWN
    }

    private fun mapNumberType(type: Int): String = when (type) {
        ContactsContract.CommonDataKinds.Phone.TYPE_MOBILE -> "Mobile"
        ContactsContract.CommonDataKinds.Phone.TYPE_HOME -> "Home"
        ContactsContract.CommonDataKinds.Phone.TYPE_WORK -> "Work"
        ContactsContract.CommonDataKinds.Phone.TYPE_MAIN -> "Main"
        else -> "Phone"
    }

    private fun mapTelephonyState(state: Int): String = when (state) {
        TelephonyManager.CALL_STATE_RINGING -> CallsLiveStates.RINGING
        TelephonyManager.CALL_STATE_OFFHOOK -> CallsLiveStates.OFFHOOK
        else -> CallsLiveStates.IDLE
    }
}

class CallsManager(
    private val gateway: CallsPlatformGateway,
    private val activePeer: () -> CallsPeer?,
    private val sendSerializedEnvelope: (CallsPeer, String) -> Boolean,
    private val isEnabledForHost: (String) -> Boolean,
    private val onDiagnosticLog: (String) -> Unit = {}
) {
    private val executor = Executors.newSingleThreadExecutor { r ->
        Thread(r, "nexus-calls-manager").apply { isDaemon = true }
    }
    private val _uiState = MutableStateFlow(CallsUiState())
    val uiState: StateFlow<CallsUiState> = _uiState.asStateFlow()

    private var currentPeer: CallsPeer? = null
    private var seqCounter: Long = 0L
    private var activeCallStartUtc: String? = null
    private var activeCallLastNumber: String? = null

    fun onSessionChanged(peer: CallsPeer?) {
        executor.execute {
            val prev = currentPeer
            currentPeer = peer
            if (peer == null) {
                seqCounter = 0L
                activeCallStartUtc = null
                activeCallLastNumber = null
                gateway.stopObservers()
                val perms = gateway.checkPermissions()
                _uiState.value = CallsUiState(
                    isConnected = false,
                    enabledForActiveHost = false,
                    permissions = perms,
                    statusMessage = "Connect to Windows PC"
                )
                return@execute
            }

            if (prev?.id != peer.id || prev.session != peer.session) {
                seqCounter = 0L
                activeCallStartUtc = null
                activeCallLastNumber = null
            }

            syncEverything(peer, reason = "session_start", sendData = true)
        }
    }

    fun refreshEnvironmentAndSettings(forceSync: Boolean = true) {
        executor.execute {
            val peer = currentPeer ?: activePeer()
            if (peer == null) {
                _uiState.value = _uiState.value.copy(permissions = gateway.checkPermissions())
                return@execute
            }
            syncEverything(peer, reason = if (forceSync) "refresh" else "settings_changed", sendData = forceSync)
        }
    }

    fun handleIncomingControlMessage(
        peer: CallsPeer,
        type: String,
        envelopeId: String,
        payload: JsonElement?
    ) {
        executor.execute {
            val livePeer = currentPeer ?: activePeer() ?: return@execute
            if (livePeer.id != peer.id || livePeer.session != peer.session || !livePeer.supported) return@execute

            when (type) {
                MessageTypes.CALLS_REQUEST -> {
                    val req = payload?.let {
                        runCatching { ProtocolJson.json.decodeFromJsonElement<CallsRequestPayload>(it) }.getOrNull()
                    } ?: CallsRequestPayload()
                    if (!CallsProtocolValidator.validateRequest(req).isValid) return@execute
                    syncEverything(livePeer, reason = req.reason, sendData = true)
                }

                MessageTypes.CALLS_COMMAND -> {
                    val cmd = payload?.let {
                        runCatching { ProtocolJson.json.decodeFromJsonElement<CallsCommandPayload>(it) }.getOrNull()
                    }
                    val validation = CallsProtocolValidator.validateCommand(cmd)
                    if (!validation.isValid || cmd == null) {
                        sendAck(
                            livePeer,
                            envelopeId,
                            CallsCommandAckPayload(
                                commandId = cmd?.commandId ?: envelopeId,
                                action = cmd?.action ?: CallsActions.REFRESH,
                                status = CallsAckStatuses.INVALID_PARAMETER,
                                detail = validation.errorMessage
                            )
                        )
                        return@execute
                    }

                    if (!isEnabledForHost(livePeer.id)) {
                        sendAck(
                            livePeer,
                            envelopeId,
                            CallsCommandAckPayload(
                                commandId = cmd.commandId,
                                action = cmd.action,
                                status = CallsAckStatuses.DISABLED,
                                detail = "Enable Phone Calls & Contacts in Nexus Permissions on Android."
                            )
                        )
                        return@execute
                    }

                    val outcome = when (cmd.action) {
                        CallsActions.DIAL -> {
                            val sanitized = CallsProtocolValidator.sanitizeDialableNumber(cmd.phoneNumber)
                            if (sanitized == null) {
                                CallActionResult(CallsAckStatuses.INVALID_PARAMETER, "Invalid phone number.")
                            } else {
                                activeCallLastNumber = sanitized
                                gateway.placeCall(
                                    sanitized,
                                    cmd.provider ?: CallsProviders.SIM,
                                    cmd.simId
                                )
                            }
                        }
                        CallsActions.OPEN_SMS -> {
                            val sanitized = CallsProtocolValidator.sanitizeDialableNumber(cmd.phoneNumber)
                            if (sanitized == null) {
                                CallActionResult(CallsAckStatuses.INVALID_PARAMETER, "Invalid phone number.")
                            } else {
                                gateway.openSms(sanitized, cmd.provider ?: CallsProviders.SIM)
                            }
                        }
                        CallsActions.ANSWER -> gateway.answerCall()
                        CallsActions.END -> gateway.endCall()
                        CallsActions.REFRESH -> {
                            syncEverything(livePeer, reason = "command_refresh", sendData = true)
                            CallActionResult(CallsAckStatuses.EXECUTED, "Calls & contacts refreshed.")
                        }
                        else -> CallActionResult(CallsAckStatuses.UNSUPPORTED, "Unsupported call action.")
                    }

                    sendAck(
                        livePeer,
                        envelopeId,
                        CallsCommandAckPayload(
                            commandId = cmd.commandId,
                            action = cmd.action,
                            status = outcome.status,
                            detail = outcome.detail
                        )
                    )
                }
            }
        }
    }

    private fun syncEverything(peer: CallsPeer, reason: String, sendData: Boolean) {
        val perms = gateway.checkPermissions()
        val enabled = isEnabledForHost(peer.id)
        val sims = gateway.querySimAccounts()
        val hasWa = gateway.hasWhatsAppInstalled()
        val btName = gateway.queryBluetoothDeviceName()

        if (peer.supported) {
            sendEnvelope(
                peer,
                MessageTypes.CALLS_STATUS,
                null,
                ProtocolJson.json.encodeToJsonElement(
                    CallsStatusPayload(
                        sequenceNumber = ++seqCounter,
                        capturedAtUtc = Instant.now().toString(),
                        enabledForHost = enabled,
                        hasCallLogPermission = perms.hasCallLog,
                        hasContactsPermission = perms.hasContacts,
                        hasCallPhonePermission = perms.hasCallPhone,
                        hasPhoneStatePermission = perms.hasPhoneState,
                        hasAnswerCallsPermission = perms.hasAnswerCalls,
                        hasTelephony = perms.hasTelephony,
                        reason = reason,
                        simAccounts = sims,
                        hasWhatsApp = hasWa,
                        hasBluetoothConnectPermission = perms.hasBluetoothConnect,
                        hasCallScreeningRole = perms.hasCallScreeningRole,
                        bluetoothDeviceName = btName
                    )
                )
            )
        }

        if (!enabled || !peer.supported) {
            gateway.stopObservers()
            _uiState.value = CallsUiState(
                isConnected = true,
                enabledForActiveHost = false,
                permissions = perms,
                statusMessage = if (!peer.supported) "Update Windows app to use Calls" else "Off for this PC"
            )
            return
        }

        gateway.startObservers(
            observePhoneState = perms.hasPhoneState,
            observeCallLog = perms.hasCallLog,
            onPhoneStateChanged = { stateStr, num ->
                executor.execute {
                    val p = currentPeer ?: return@execute
                    if (isEnabledForHost(p.id) && p.supported) {
                        publishLiveCallState(p, gateway.checkPermissions(), stateStr, num)
                    }
                }
            },
            onCallLogChanged = {
                executor.execute {
                    val p = currentPeer ?: return@execute
                    if (isEnabledForHost(p.id) && p.supported) {
                        val recents = gateway.queryRecentCalls()
                        sendRecentsChunks(p, recents)
                    }
                }
            }
        )

        var recentsCount = _uiState.value.recentCount
        var contactsCount = _uiState.value.contactCount
        if (sendData) {
            val recents = if (perms.hasCallLog) gateway.queryRecentCalls() else emptyList()
            val contacts = if (perms.hasContacts) gateway.queryContacts() else emptyList()
            recentsCount = recents.size
            contactsCount = contacts.size
            sendRecentsChunks(peer, recents)
            sendContactsChunks(peer, contacts)
        }

        val (liveState, liveNum) = gateway.currentCallState()
        publishLiveCallState(peer, perms, liveState, liveNum)

        val missing = mutableListOf<String>()
        if (!perms.hasCallLog) missing.add("Call logs")
        if (!perms.hasContacts) missing.add("Contacts")
        if (!perms.hasCallPhone) missing.add("Phone call")
        if (!perms.hasPhoneState) missing.add("Call status")
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P && !perms.hasAnswerCalls) missing.add("Answer/End")
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S && !perms.hasBluetoothConnect) missing.add("Bluetooth")

        _uiState.value = _uiState.value.copy(
            isConnected = true,
            enabledForActiveHost = true,
            permissions = perms,
            recentCount = recentsCount,
            contactCount = contactsCount,
            statusMessage = if (missing.isEmpty()) {
                "Ready ($recentsCount recent, $contactsCount contacts)"
            } else {
                "Grant ${missing.joinToString(", ")} permission"
            }
        )
    }

    private fun publishLiveCallState(
        peer: CallsPeer,
        perms: CallsPermissionSnapshot,
        callState: String,
        incomingNumber: String?
    ) {
        if (callState == CallsLiveStates.IDLE) {
            activeCallStartUtc = null
            activeCallLastNumber = null
        } else {
            if (activeCallStartUtc == null) {
                activeCallStartUtc = Instant.now().toString()
            }
            if (!incomingNumber.isNullOrBlank()) {
                activeCallLastNumber = incomingNumber.trim().take(CallsProtocolBounds.MAX_PHONE_NUMBER_LENGTH)
            }
        }

        val number = incomingNumber?.takeIf { it.isNotBlank() }?.take(CallsProtocolBounds.MAX_PHONE_NUMBER_LENGTH)
            ?: if (callState != CallsLiveStates.IDLE) activeCallLastNumber else null
        val displayName = number?.let { gateway.lookupContactName(it) ?: it }
        val payload = CallsLiveStatePayload(
            sequenceNumber = ++seqCounter,
            capturedAtUtc = Instant.now().toString(),
            callState = callState,
            phoneNumber = number,
            displayName = displayName,
            startedAtUtc = activeCallStartUtc,
            canAnswer = callState == CallsLiveStates.RINGING && perms.hasAnswerCalls && Build.VERSION.SDK_INT >= Build.VERSION_CODES.P,
            canEnd = callState != CallsLiveStates.IDLE && perms.hasAnswerCalls && Build.VERSION.SDK_INT >= Build.VERSION_CODES.P
        )
        sendEnvelope(peer, MessageTypes.CALLS_LIVE_STATE, null, ProtocolJson.json.encodeToJsonElement(payload))

        _uiState.value = _uiState.value.copy(
            liveCallState = callState,
            activeCallerLabel = displayName ?: number
        )
    }

    private fun sendRecentsChunks(peer: CallsPeer, recents: List<CallEntryDto>) {
        val syncId = UUID.randomUUID().toString()
        val chunks = partitionByEnvelopeBudget(recents, CallsProtocolBounds.MAX_CHUNK_SIZE_RECENTS) { idx, total, slice ->
            CallsSnapshotPayload(
                sequenceNumber = seqCounter + 1L,
                syncId = syncId,
                kind = CallsSnapshotKinds.RECENTS,
                chunkIndex = idx,
                totalChunks = total,
                totalItems = recents.size,
                recents = slice
            )
        }
        for ((idx, chunk) in chunks.withIndex()) {
            val payload = CallsSnapshotPayload(
                sequenceNumber = ++seqCounter,
                syncId = syncId,
                kind = CallsSnapshotKinds.RECENTS,
                chunkIndex = idx,
                totalChunks = chunks.size,
                totalItems = recents.size,
                recents = chunk
            )
            if (!sendEnvelope(peer, MessageTypes.CALLS_SNAPSHOT, null, ProtocolJson.json.encodeToJsonElement(payload))) {
                onDiagnosticLog("[Calls] Failed to send recents chunk ${idx + 1}/${chunks.size}.")
                break
            }
        }
    }

    private fun sendContactsChunks(peer: CallsPeer, contacts: List<ContactEntryDto>) {
        val syncId = UUID.randomUUID().toString()
        val chunks = partitionByEnvelopeBudget(contacts, CallsProtocolBounds.MAX_CHUNK_SIZE_CONTACTS) { idx, total, slice ->
            CallsSnapshotPayload(
                sequenceNumber = seqCounter + 1L,
                syncId = syncId,
                kind = CallsSnapshotKinds.CONTACTS,
                chunkIndex = idx,
                totalChunks = total,
                totalItems = contacts.size,
                contacts = slice
            )
        }
        for ((idx, chunk) in chunks.withIndex()) {
            val payload = CallsSnapshotPayload(
                sequenceNumber = ++seqCounter,
                syncId = syncId,
                kind = CallsSnapshotKinds.CONTACTS,
                chunkIndex = idx,
                totalChunks = chunks.size,
                totalItems = contacts.size,
                contacts = chunk
            )
            if (!sendEnvelope(peer, MessageTypes.CALLS_SNAPSHOT, null, ProtocolJson.json.encodeToJsonElement(payload))) {
                onDiagnosticLog("[Calls] Failed to send contacts chunk ${idx + 1}/${chunks.size}.")
                break
            }
        }
    }

    private fun <T> partitionByEnvelopeBudget(
        items: List<T>,
        maxChunkCount: Int,
        buildTestPayload: (idx: Int, total: Int, slice: List<T>) -> CallsSnapshotPayload
    ): List<List<T>> {
        if (items.isEmpty()) return listOf(emptyList())
        val out = ArrayList<List<T>>()
        var cur = ArrayList<T>()
        for (item in items) {
            val candidate = cur + item
            val testPayload = buildTestPayload(out.size, 32, candidate)
            val env = ProtocolEnvelope(
                v = 1,
                type = MessageTypes.CALLS_SNAPSHOT,
                id = UUID.randomUUID().toString(),
                timestampUtc = Instant.now().toString(),
                payload = ProtocolJson.json.encodeToJsonElement(testPayload)
            )
            val utf8Bytes = ProtocolJson.json.encodeToString(env).toByteArray(Charsets.UTF_8).size
            if (cur.isNotEmpty() && (candidate.size > maxChunkCount || utf8Bytes > CallsProtocolBounds.SAFE_CHUNK_BUDGET_BYTES)) {
                out.add(cur)
                cur = ArrayList()
            }
            cur.add(item)
        }
        if (cur.isNotEmpty()) out.add(cur)
        return out
    }

    private fun sendAck(peer: CallsPeer, replyTo: String, ack: CallsCommandAckPayload) {
        sendEnvelope(
            peer,
            MessageTypes.CALLS_COMMAND_ACK,
            replyTo,
            ProtocolJson.json.encodeToJsonElement(ack)
        )
    }

    private fun sendEnvelope(peer: CallsPeer, type: String, replyTo: String?, payload: JsonElement): Boolean {
        val env = ProtocolEnvelope(
            v = 1,
            type = type,
            id = UUID.randomUUID().toString(),
            timestampUtc = Instant.now().toString(),
            replyTo = replyTo,
            payload = payload
        )
        val raw = ProtocolJson.json.encodeToString(env)
        if (raw.toByteArray(Charsets.UTF_8).size > CallsProtocolBounds.MAX_ENVELOPE_BYTES) return false
        return sendSerializedEnvelope(peer, raw)
    }
}
