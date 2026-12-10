package com.nexus.android.ui.components

import androidx.compose.animation.animateColorAsState
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.OutlinedTextFieldDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.nexus.android.ui.theme.LocalNexusSemanticColors
import com.nexus.android.ui.theme.NexusIcons
import com.nexus.android.ui.theme.NexusMotion
import com.nexus.android.ui.theme.NexusTokens
import com.nexus.android.ui.theme.isReducedMotionActive
import com.nexus.android.ui.theme.nexusPressScale

@Composable
fun NexusCard(
    modifier: Modifier = Modifier,
    containerColor: Color = LocalNexusSemanticColors.current.cardBackground,
    borderColor: Color = LocalNexusSemanticColors.current.cardBorder,
    cornerRadius: Dp = NexusTokens.MainCardCornerRadius,
    contentPadding: Dp = 18.dp,
    content: @Composable ColumnScope.() -> Unit
) {
    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(cornerRadius),
        color = containerColor,
        border = BorderStroke(1.dp, borderColor),
        tonalElevation = 0.dp,
        shadowElevation = 0.dp
    ) {
        Column(
            modifier = Modifier.padding(contentPadding),
            verticalArrangement = Arrangement.spacedBy(10.dp),
            content = content
        )
    }
}

@Composable
fun NexusSecondaryCard(
    modifier: Modifier = Modifier,
    containerColor: Color = LocalNexusSemanticColors.current.secondarySurface,
    contentPadding: Dp = 14.dp,
    content: @Composable ColumnScope.() -> Unit
) {
    NexusCard(
        modifier = modifier,
        containerColor = containerColor,
        borderColor = LocalNexusSemanticColors.current.cardBorder,
        cornerRadius = NexusTokens.SecondaryCardCornerRadius,
        contentPadding = contentPadding,
        content = content
    )
}

@Composable
fun NexusPrimaryButton(
    text: String,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    enabled: Boolean = true,
    icon: ImageVector? = null
) {
    val semantic = LocalNexusSemanticColors.current
    val interactionSource = remember { MutableInteractionSource() }
    Button(
        onClick = onClick,
        enabled = enabled,
        interactionSource = interactionSource,
        modifier = modifier
            .heightIn(min = NexusTokens.ButtonMinHeight)
            .nexusPressScale(interactionSource, enabled = enabled),
        shape = RoundedCornerShape(NexusTokens.ButtonCornerRadius),
        colors = ButtonDefaults.buttonColors(
            containerColor = semantic.accent,
            contentColor = semantic.accentForeground,
            disabledContainerColor = semantic.deviceSurface,
            disabledContentColor = semantic.textMuted
        ),
        contentPadding = PaddingValues(horizontal = 16.dp, vertical = 10.dp)
    ) {
        if (icon != null) {
            Icon(
                imageVector = icon,
                contentDescription = null,
                modifier = Modifier.size(18.dp)
            )
            Spacer(Modifier.width(8.dp))
        }
        Text(
            text = text,
            style = MaterialTheme.typography.labelLarge,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis
        )
    }
}

@Composable
fun NexusSecondaryButton(
    text: String,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    enabled: Boolean = true,
    icon: ImageVector? = null,
    isDanger: Boolean = false
) {
    val semantic = LocalNexusSemanticColors.current
    val interactionSource = remember { MutableInteractionSource() }
    val contentColor = if (isDanger) semantic.danger else semantic.textPrimary
    val borderColor = if (isDanger) semantic.danger.copy(alpha = 0.55f) else semantic.borderStrong
    OutlinedButton(
        onClick = onClick,
        enabled = enabled,
        interactionSource = interactionSource,
        modifier = modifier
            .heightIn(min = NexusTokens.ButtonMinHeight)
            .nexusPressScale(interactionSource, enabled = enabled),
        shape = RoundedCornerShape(NexusTokens.ButtonCornerRadius),
        border = BorderStroke(1.dp, if (enabled) borderColor else semantic.cardBorder),
        colors = ButtonDefaults.outlinedButtonColors(
            containerColor = semantic.deviceSurface,
            contentColor = contentColor,
            disabledContainerColor = semantic.secondarySurface,
            disabledContentColor = semantic.textMuted
        ),
        contentPadding = PaddingValues(horizontal = 16.dp, vertical = 10.dp)
    ) {
        if (icon != null) {
            Icon(
                imageVector = icon,
                contentDescription = null,
                modifier = Modifier.size(18.dp)
            )
            Spacer(Modifier.width(8.dp))
        }
        Text(
            text = text,
            style = MaterialTheme.typography.labelLarge,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis
        )
    }
}

@Composable
fun NexusIconButton(
    icon: ImageVector,
    contentDescription: String,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    enabled: Boolean = true,
    tint: Color = LocalNexusSemanticColors.current.textPrimary,
    containerColor: Color = LocalNexusSemanticColors.current.deviceSurface
) {
    val semantic = LocalNexusSemanticColors.current
    val interactionSource = remember { MutableInteractionSource() }
    Surface(
        modifier = modifier
            .size(NexusTokens.MinTouchTarget)
            .nexusPressScale(interactionSource, enabled = enabled),
        shape = RoundedCornerShape(NexusTokens.ButtonCornerRadius),
        color = containerColor,
        border = BorderStroke(1.dp, semantic.borderStrong)
    ) {
        IconButton(
            onClick = onClick,
            enabled = enabled,
            interactionSource = interactionSource
        ) {
            Icon(
                imageVector = icon,
                contentDescription = contentDescription,
                tint = if (enabled) tint else semantic.textMuted,
                modifier = Modifier.size(NexusTokens.ActionIconSize)
            )
        }
    }
}

/**
 * Plain status text with a small 8 dp status dot and smooth color transition.
 */
@Composable
fun NexusStatusIndicator(
    label: String,
    color: Color,
    modifier: Modifier = Modifier
) {
    val reduced = isReducedMotionActive()
    val animated by animateColorAsState(
        targetValue = color,
        animationSpec = NexusMotion.colorSpec(reduced),
        label = "StatusDotColor"
    )
    Row(
        modifier = modifier.semantics(mergeDescendants = true) {},
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(6.dp)
    ) {
        Box(
            modifier = Modifier
                .size(8.dp)
                .clip(CircleShape)
                .background(animated)
        )
        Text(
            text = label,
            color = animated,
            style = MaterialTheme.typography.labelMedium,
            fontWeight = FontWeight.SemiBold,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis
        )
    }
}

@Composable
fun StatusBadge(
    label: String,
    color: Color,
    modifier: Modifier = Modifier
) {
    NexusStatusIndicator(label = label, color = color, modifier = modifier)
}

@Composable
fun NexusActionTile(
    title: String,
    icon: ImageVector,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    subtitle: String? = null,
    enabled: Boolean = true,
    isPlanned: Boolean = false,
    accentIcon: Boolean = false
) {
    val semantic = LocalNexusSemanticColors.current
    val interactionSource = remember { MutableInteractionSource() }
    val containerColor = if (enabled && !isPlanned) semantic.deviceSurface else semantic.secondarySurface
    val borderColor = if (enabled && !isPlanned) semantic.borderStrong else semantic.cardBorder
    val iconTint = when {
        isPlanned -> semantic.textSecondary
        !enabled -> semantic.textMuted
        accentIcon -> semantic.accent
        else -> semantic.textPrimary
    }

    Surface(
        modifier = modifier
            .heightIn(min = 68.dp)
            .nexusPressScale(interactionSource, enabled = enabled || isPlanned),
        shape = RoundedCornerShape(NexusTokens.SecondaryCardCornerRadius),
        color = containerColor,
        border = BorderStroke(1.dp, borderColor),
        interactionSource = interactionSource,
        onClick = onClick,
        enabled = enabled || isPlanned
    ) {
        Column(
            modifier = Modifier.padding(14.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp)
        ) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Box(
                    modifier = Modifier
                        .size(36.dp)
                        .clip(RoundedCornerShape(NexusTokens.ButtonCornerRadius))
                        .background(
                            if (accentIcon && enabled && !isPlanned) semantic.selectedBackground
                            else semantic.cardBackground
                        ),
                    contentAlignment = Alignment.Center
                ) {
                    Icon(
                        imageVector = icon,
                        contentDescription = null,
                        tint = iconTint,
                        modifier = Modifier.size(18.dp)
                    )
                }
            }
            Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
                Text(
                    text = title,
                    style = MaterialTheme.typography.titleSmall,
                    color = if (isPlanned || !enabled) semantic.textSecondary else semantic.textPrimary,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                if (!subtitle.isNullOrBlank()) {
                    Text(
                        text = subtitle,
                        style = MaterialTheme.typography.bodySmall,
                        color = semantic.textMuted,
                        maxLines = 2,
                        overflow = TextOverflow.Ellipsis
                    )
                }
            }
        }
    }
}

@Composable
fun <T> NexusSegmentedControl(
    options: List<Pair<T, String>>,
    selected: T,
    onSelected: (T) -> Unit,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    val reduced = isReducedMotionActive()
    val haptics = LocalHapticFeedback.current

    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(NexusTokens.SearchCornerRadius),
        color = semantic.secondarySurface,
        border = BorderStroke(1.dp, semantic.cardBorder)
    ) {
        Row(
            modifier = Modifier.padding(4.dp),
            horizontalArrangement = Arrangement.spacedBy(4.dp)
        ) {
            options.forEach { (value, label) ->
                val isSelected = value == selected
                val bgColor by animateColorAsState(
                    targetValue = if (isSelected) semantic.selectedBackground else Color.Transparent,
                    animationSpec = NexusMotion.colorSpec(reduced),
                    label = "SegmentBg"
                )
                val textColor by animateColorAsState(
                    targetValue = if (isSelected) semantic.accent else semantic.textSecondary,
                    animationSpec = NexusMotion.colorSpec(reduced),
                    label = "SegmentText"
                )
                Surface(
                    modifier = Modifier
                        .weight(1f)
                        .heightIn(min = 42.dp),
                    shape = RoundedCornerShape(NexusTokens.ButtonCornerRadius),
                    color = bgColor,
                    border = if (isSelected) BorderStroke(1.dp, semantic.accent.copy(alpha = 0.5f)) else null,
                    onClick = {
                        if (!isSelected) {
                            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                            onSelected(value)
                        }
                    }
                ) {
                    Box(contentAlignment = Alignment.Center, modifier = Modifier.padding(horizontal = 8.dp, vertical = 8.dp)) {
                        Text(
                            text = label,
                            style = MaterialTheme.typography.labelLarge,
                            color = textColor,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )
                    }
                }
            }
        }
    }
}

@Composable
fun NexusSearchField(
    value: String,
    onValueChange: (String) -> Unit,
    placeholder: String,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    OutlinedTextField(
        value = value,
        onValueChange = onValueChange,
        placeholder = { Text(placeholder, color = semantic.textMuted) },
        leadingIcon = {
            Icon(
                imageVector = NexusIcons.Search,
                contentDescription = null,
                tint = semantic.textSecondary,
                modifier = Modifier.size(20.dp)
            )
        },
        trailingIcon = {
            if (value.isNotEmpty()) {
                IconButton(onClick = { onValueChange("") }) {
                    Icon(
                        imageVector = NexusIcons.Close,
                        contentDescription = "Clear search",
                        tint = semantic.textSecondary,
                        modifier = Modifier.size(18.dp)
                    )
                }
            }
        },
        singleLine = true,
        shape = RoundedCornerShape(NexusTokens.SearchCornerRadius),
        keyboardOptions = KeyboardOptions(imeAction = ImeAction.Search),
        keyboardActions = KeyboardActions.Default,
        colors = OutlinedTextFieldDefaults.colors(
            focusedContainerColor = semantic.secondarySurface,
            unfocusedContainerColor = semantic.secondarySurface,
            focusedBorderColor = semantic.accent,
            unfocusedBorderColor = semantic.borderStrong,
            focusedTextColor = semantic.textPrimary,
            unfocusedTextColor = semantic.textPrimary
        ),
        modifier = modifier.fillMaxWidth()
    )
}

@Composable
fun NexusSwitch(
    checked: Boolean,
    onCheckedChange: ((Boolean) -> Unit)?,
    modifier: Modifier = Modifier,
    enabled: Boolean = true
) {
    val semantic = LocalNexusSemanticColors.current
    val haptics = LocalHapticFeedback.current
    Switch(
        checked = checked,
        onCheckedChange = if (onCheckedChange != null) { next ->
            haptics.performHapticFeedback(HapticFeedbackType.TextHandleMove)
            onCheckedChange(next)
        } else null,
        enabled = enabled,
        modifier = modifier,
        colors = SwitchDefaults.colors(
            checkedThumbColor = semantic.accentForeground,
            checkedTrackColor = semantic.accent,
            checkedBorderColor = semantic.accent,
            uncheckedThumbColor = semantic.textPrimary,
            uncheckedTrackColor = semantic.deviceSurface,
            uncheckedBorderColor = semantic.borderStrong,
            disabledCheckedThumbColor = semantic.textMuted,
            disabledCheckedTrackColor = semantic.deviceSurface,
            disabledUncheckedThumbColor = semantic.textMuted,
            disabledUncheckedTrackColor = semantic.secondarySurface
        )
    )
}

@Composable
fun NexusSettingsRow(
    title: String,
    modifier: Modifier = Modifier,
    subtitle: String? = null,
    icon: ImageVector? = null,
    trailingText: String? = null,
    showChevron: Boolean = false,
    onClick: (() -> Unit)? = null,
    trailingContent: (@Composable () -> Unit)? = null
) {
    val semantic = LocalNexusSemanticColors.current
    val interactionSource = remember { MutableInteractionSource() }
    val rowModifier = modifier
        .fillMaxWidth()
        .heightIn(min = 56.dp)
        .then(
            if (onClick != null) {
                Modifier
                    .nexusPressScale(interactionSource, enabled = true, pressedScale = 0.985f)
                    .clickable(
                        interactionSource = interactionSource,
                        indication = null,
                        onClick = onClick
                    )
            } else Modifier
        )
        .padding(vertical = 8.dp)

    Row(
        modifier = rowModifier,
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        if (icon != null) {
            Box(
                modifier = Modifier
                    .size(38.dp)
                    .clip(RoundedCornerShape(NexusTokens.ButtonCornerRadius))
                    .background(semantic.deviceSurface),
                contentAlignment = Alignment.Center
            ) {
                Icon(
                    imageVector = icon,
                    contentDescription = null,
                    tint = semantic.textPrimary,
                    modifier = Modifier.size(20.dp)
                )
            }
        }
        Column(
            modifier = Modifier.weight(1f),
            verticalArrangement = Arrangement.spacedBy(2.dp)
        ) {
            Text(
                text = title,
                style = MaterialTheme.typography.bodyLarge,
                color = semantic.textPrimary
            )
            if (!subtitle.isNullOrBlank()) {
                Text(
                    text = subtitle,
                    style = MaterialTheme.typography.bodySmall,
                    color = semantic.textSecondary
                )
            }
        }
        if (trailingText != null) {
            Text(
                text = trailingText,
                style = MaterialTheme.typography.labelMedium,
                color = semantic.accent
            )
        }
        if (trailingContent != null) {
            trailingContent()
        }
        if (showChevron) {
            Icon(
                imageVector = NexusIcons.ChevronRight,
                contentDescription = null,
                tint = semantic.textSecondary,
                modifier = Modifier.size(18.dp)
            )
        }
    }
}

@Composable
fun NexusProgressBar(
    progress: Float,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    val reduced = isReducedMotionActive()
    val animatedProgress by animateFloatAsState(
        targetValue = progress.coerceIn(0f, 1f),
        animationSpec = NexusMotion.progressSpec(reduced),
        label = "ProgressBar"
    )
    LinearProgressIndicator(
        progress = { animatedProgress },
        modifier = modifier
            .fillMaxWidth()
            .height(6.dp)
            .clip(RoundedCornerShape(999.dp)),
        color = semantic.accent,
        trackColor = semantic.deviceSurface,
        strokeCap = StrokeCap.Round
    )
}

@Composable
fun NexusCapabilityBanner(
    title: String,
    detail: String,
    modifier: Modifier = Modifier,
    isWarning: Boolean = false,
    actionLabel: String? = null,
    onAction: (() -> Unit)? = null
) {
    val semantic = LocalNexusSemanticColors.current
    val bg = if (isWarning) semantic.warningSurface else semantic.secondarySurface
    val border = if (isWarning) semantic.warning.copy(alpha = 0.5f) else semantic.cardBorder
    val tint = if (isWarning) semantic.warning else semantic.info

    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(NexusTokens.SecondaryCardCornerRadius),
        color = bg,
        border = BorderStroke(1.dp, border)
    ) {
        Row(
            modifier = Modifier.padding(14.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            Icon(
                imageVector = NexusIcons.Info,
                contentDescription = null,
                tint = tint,
                modifier = Modifier.size(20.dp)
            )
            Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                Text(title, style = MaterialTheme.typography.titleSmall, color = semantic.textPrimary)
                Text(detail, style = MaterialTheme.typography.bodySmall, color = semantic.textSecondary)
            }
            if (actionLabel != null && onAction != null) {
                TextButton(onClick = onAction) {
                    Text(actionLabel, color = semantic.accent, style = MaterialTheme.typography.labelLarge)
                }
            }
        }
    }
}

@Composable
fun NexusEmptyState(
    icon: ImageVector,
    title: String,
    subtitle: String,
    modifier: Modifier = Modifier,
    actionLabel: String? = null,
    onAction: (() -> Unit)? = null
) {
    val semantic = LocalNexusSemanticColors.current
    NexusCard(modifier = modifier) {
        Column(
            modifier = Modifier.fillMaxWidth().padding(vertical = 8.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
            verticalArrangement = Arrangement.spacedBy(8.dp)
        ) {
            Box(
                modifier = Modifier
                    .size(48.dp)
                    .clip(RoundedCornerShape(NexusTokens.SecondaryCardCornerRadius))
                    .background(semantic.deviceSurface),
                contentAlignment = Alignment.Center
            ) {
                Icon(
                    imageVector = icon,
                    contentDescription = null,
                    tint = semantic.textPrimary,
                    modifier = Modifier.size(24.dp)
                )
            }
            Text(title, style = MaterialTheme.typography.titleMedium, color = semantic.textPrimary)
            Text(subtitle, style = MaterialTheme.typography.bodySmall, color = semantic.textSecondary)
            if (actionLabel != null && onAction != null) {
                Spacer(Modifier.height(4.dp))
                NexusPrimaryButton(text = actionLabel, onClick = onAction)
            }
        }
    }
}

@Composable
fun NexusErrorBanner(
    title: String,
    message: String,
    modifier: Modifier = Modifier
) {
    val semantic = LocalNexusSemanticColors.current
    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(NexusTokens.SecondaryCardCornerRadius),
        color = semantic.dangerSurface,
        border = BorderStroke(1.dp, semantic.danger.copy(alpha = 0.55f))
    ) {
        Column(
            modifier = Modifier.padding(14.dp),
            verticalArrangement = Arrangement.spacedBy(4.dp)
        ) {
            Text(title, style = MaterialTheme.typography.titleSmall, color = semantic.danger)
            Text(message, style = MaterialTheme.typography.bodySmall, color = semantic.textPrimary)
        }
    }
}

@Composable
fun NexusConfirmDialog(
    title: String,
    message: String,
    confirmLabel: String,
    onConfirm: () -> Unit,
    onDismiss: () -> Unit,
    isDestructive: Boolean = false
) {
    val semantic = LocalNexusSemanticColors.current
    val haptics = LocalHapticFeedback.current
    AlertDialog(
        onDismissRequest = onDismiss,
        containerColor = semantic.cardBackground,
        titleContentColor = semantic.textPrimary,
        textContentColor = semantic.textSecondary,
        shape = RoundedCornerShape(NexusTokens.MainCardCornerRadius),
        title = { Text(title, style = MaterialTheme.typography.titleLarge) },
        text = { Text(message, style = MaterialTheme.typography.bodyMedium) },
        confirmButton = {
            TextButton(onClick = {
                if (isDestructive) {
                    haptics.performHapticFeedback(HapticFeedbackType.LongPress)
                }
                onConfirm()
            }) {
                Text(
                    text = confirmLabel,
                    color = if (isDestructive) semantic.danger else semantic.accent,
                    style = MaterialTheme.typography.labelLarge
                )
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) {
                Text("Cancel", color = semantic.textSecondary, style = MaterialTheme.typography.labelLarge)
            }
        }
    )
}
