package com.jamesbreedon.jbtheatretools.ui

import android.content.Context
import android.graphics.BitmapFactory
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.material3.Icon
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.ImageBitmap
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.ui.layout.Layout
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.unit.Constraints
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.foundation.Image

// ── type helpers ────────────────────────────────────────────────────────────

@Composable
fun TitleText(text: String, modifier: Modifier = Modifier, color: Color = House.colors.text, maxLines: Int = 1) =
    Text(
        text, modifier = modifier, color = color, maxLines = maxLines, overflow = TextOverflow.Ellipsis,
        style = TextStyle(fontFamily = HouseType.inter, fontWeight = FontWeight.SemiBold, fontSize = HouseType.titleSize),
    )

@Composable
fun BodyText(text: String, modifier: Modifier = Modifier, color: Color = House.colors.text2, maxLines: Int = 2) =
    Text(
        text, modifier = modifier, color = color, maxLines = maxLines, overflow = TextOverflow.Ellipsis,
        style = TextStyle(fontFamily = HouseType.inter, fontWeight = FontWeight.Normal, fontSize = HouseType.bodySize),
    )

@Composable
fun SmallText(
    text: String,
    modifier: Modifier = Modifier,
    color: Color = House.colors.text2,
    weight: FontWeight = FontWeight.Medium,
    align: TextAlign = TextAlign.Start,
    maxLines: Int = 1,
) = Text(
    text, modifier = modifier, color = color, maxLines = maxLines, overflow = TextOverflow.Ellipsis,
    textAlign = align,
    style = TextStyle(fontFamily = HouseType.inter, fontWeight = weight, fontSize = HouseType.smallSize),
)

@Composable
fun MonoText(
    text: String,
    modifier: Modifier = Modifier,
    color: Color = House.colors.text2,
    size: androidx.compose.ui.unit.TextUnit = HouseType.smallSize,
) = Text(
    text, modifier = modifier, color = color, maxLines = 1, overflow = TextOverflow.Ellipsis,
    style = TextStyle(fontFamily = HouseType.mono, fontWeight = FontWeight.Medium, fontSize = size),
)

@Composable
fun LabelText(text: String, modifier: Modifier = Modifier, color: Color = House.colors.text3) = Text(
    text.uppercase(), modifier = modifier, color = color, maxLines = 1,
    style = TextStyle(
        fontFamily = HouseType.inter, fontWeight = FontWeight.SemiBold,
        fontSize = HouseType.labelSize, letterSpacing = 0.8.sp,
    ),
)

// ── buttons (rule 24: primary / secondary / ghost / danger, 48 high) ────────

@Composable
fun PrimaryButton(text: String, modifier: Modifier = Modifier, enabled: Boolean = true, onClick: () -> Unit) {
    val c = House.colors
    Box(
        modifier
            .height(48.dp)
            .clip(RoundedCornerShape(Radii.control))
            .background(if (enabled) c.accent else c.sunken)
            .clickable(enabled = enabled, onClick = onClick),
        contentAlignment = Alignment.Center,
    ) {
        SmallText(
            text, color = if (enabled) c.onAccent else c.text3,
            weight = FontWeight.SemiBold,
        )
    }
}

@Composable
fun SecondaryButton(text: String, modifier: Modifier = Modifier, enabled: Boolean = true, onClick: () -> Unit) {
    val c = House.colors
    Box(
        modifier
            .height(48.dp)
            .clip(RoundedCornerShape(Radii.control))
            .background(c.raised)
            .border(1.dp, c.lineStrong, RoundedCornerShape(Radii.control))
            .clickable(enabled = enabled, onClick = onClick),
        contentAlignment = Alignment.Center,
    ) {
        SmallText(text, color = if (enabled) c.text else c.text3, weight = FontWeight.SemiBold)
    }
}

@Composable
fun DangerButton(text: String, modifier: Modifier = Modifier, onClick: () -> Unit) {
    val c = House.colors
    Box(
        modifier
            .height(48.dp)
            .clip(RoundedCornerShape(Radii.control))
            .background(c.danger)
            .clickable(onClick = onClick),
        contentAlignment = Alignment.Center,
    ) {
        SmallText(text, color = Color.White, weight = FontWeight.SemiBold)
    }
}

@Composable
fun GhostButton(text: String, modifier: Modifier = Modifier, onClick: () -> Unit) {
    Box(
        modifier.height(48.dp).clip(RoundedCornerShape(Radii.control)).clickable(onClick = onClick),
        contentAlignment = Alignment.Center,
    ) {
        SmallText(text, color = House.colors.text2, weight = FontWeight.SemiBold)
    }
}

@Composable
fun Glyph(icon: ImageVector, size: Dp = 22.dp, tint: Color = House.colors.text2, description: String? = null) {
    Icon(
        imageVector = icon,
        contentDescription = description,
        tint = tint,
        modifier = Modifier.size(size),
    )
}

/** An icon-only control — allowed only for the app bar's gear / back / search (§3), so it carries a label. */
@Composable
fun IconAction(icon: ImageVector, description: String, tint: Color = House.colors.text2, onClick: () -> Unit) {
    Box(
        Modifier
            .size(Metrics.touchTarget)
            .clip(RoundedCornerShape(Radii.control))
            .clickable(onClick = onClick)
            .semantics { contentDescription = description },
        contentAlignment = Alignment.Center,
    ) {
        Glyph(icon, 22.dp, tint)
    }
}

// ── the suite identity tile + per-app tiles ─────────────────────────────────

/** The app bar's identity tile (§7): the suite glyph on the accent, 22.4% radius. */
@Composable
fun IdentityTile(size: Dp = Metrics.identityTile) {
    val c = House.colors
    Box(
        Modifier.size(size).clip(RoundedCornerShape(Radii.tile(size))).background(c.accent),
        contentAlignment = Alignment.Center,
    ) {
        Glyph(HouseIcons.Masks, size * 0.62f, c.onAccent, null)
    }
}

/** Loads `assets/icons/<id>.png` once per id; falls back to an initials tile when an app has no art. */
@Composable
fun AppIconTile(catalogId: String, appName: String, size: Dp) {
    val context = LocalContext.current
    val bitmap = remember(catalogId) { loadIcon(context, catalogId) }
    val c = House.colors
    val shape = RoundedCornerShape(Radii.tile(size))
    if (bitmap != null) {
        Image(
            bitmap = bitmap,
            contentDescription = null,
            contentScale = ContentScale.Fit,
            modifier = Modifier.size(size).clip(shape),
        )
    } else {
        Box(
            Modifier.size(size).clip(shape).background(c.raised).border(1.dp, c.line, shape),
            contentAlignment = Alignment.Center,
        ) {
            SmallText(initials(appName), color = c.text2, weight = FontWeight.SemiBold)
        }
    }
}

private val iconCache = HashMap<String, ImageBitmap?>()

private fun loadIcon(context: Context, catalogId: String): ImageBitmap? =
    iconCache.getOrPut(catalogId) {
        runCatching {
            context.assets.open("icons/$catalogId.png").use {
                BitmapFactory.decodeStream(it)?.asImageBitmap()
            }
        }.getOrNull()
    }

private fun initials(name: String): String =
    name.split(' ').filter { it.isNotBlank() }.take(2).map { it.first().uppercaseChar() }.joinToString("")

// ── panels, rows, progress ──────────────────────────────────────────────────

@Composable
fun Panel(modifier: Modifier = Modifier, content: @Composable () -> Unit) {
    val c = House.colors
    Box(
        modifier
            .clip(RoundedCornerShape(Radii.panel))
            .background(c.surface)
            .border(1.dp, c.line, RoundedCornerShape(Radii.panel))
            .padding(horizontal = 16.dp, vertical = 14.dp),
    ) { content() }
}

@Composable
fun HouseProgress(fraction: Float, modifier: Modifier = Modifier) {
    val c = House.colors
    LinearProgressIndicator(
        progress = { fraction.coerceIn(0f, 1f) },
        modifier = modifier.height(4.dp).clip(RoundedCornerShape(2.dp)),
        color = c.accent,
        trackColor = c.sunken,
        strokeCap = androidx.compose.ui.graphics.StrokeCap.Round,
        gapSize = 0.dp,
        drawStopIndicator = {},
    )
}

/** A status dot — the kit's `.dot`. */
@Composable
fun Dot(color: Color, size: Dp = 7.dp) {
    Box(Modifier.size(size).clip(RoundedCornerShape(size / 2)).background(color))
}

@Composable
fun HouseTextField(
    value: String,
    onValueChange: (String) -> Unit,
    placeholder: String,
    modifier: Modifier = Modifier,
    mask: Boolean = false,
    singleLine: Boolean = true,
) {
    val c = House.colors
    Box(
        modifier
            .height(Metrics.touchTargetPreferred)
            .clip(RoundedCornerShape(Radii.control))
            .background(c.surface)
            .border(1.dp, c.lineStrong, RoundedCornerShape(Radii.control))
            .padding(horizontal = 12.dp),
        contentAlignment = Alignment.CenterStart,
    ) {
        if (value.isEmpty()) SmallText(placeholder, color = c.text3, weight = FontWeight.Normal)
        BasicTextField(
            value = value,
            onValueChange = onValueChange,
            singleLine = singleLine,
            textStyle = TextStyle(
                fontFamily = if (mask) HouseType.mono else HouseType.inter,
                fontSize = HouseType.bodySize,
                color = c.text,
            ),
            cursorBrush = SolidColor(c.accent),
            visualTransformation = if (mask) {
                androidx.compose.ui.text.input.PasswordVisualTransformation()
            } else {
                androidx.compose.ui.text.input.VisualTransformation.None
            },
            modifier = Modifier.fillMaxWidth(),
        )
    }
}

/**
 * A segmented control — the kit's `.seg`. Segments share the width equally when every label fits that way; when they
 * don't (a long label, a large font scale, a narrow phone) each segment takes its label's width plus an even share of
 * what's left, and segments that still don't fit wrap onto another row — a label is never squeezed or cut off.
 * TalkBack hears each segment's role and whether it's selected ([role]: Tab for a filter, RadioButton for a setting).
 */
@Composable
fun Segmented(
    options: List<String>,
    selectedIndex: Int,
    onSelect: (Int) -> Unit,
    modifier: Modifier = Modifier,
    role: Role = Role.RadioButton,
) {
    val c = House.colors
    val segmentShape = RoundedCornerShape(Radii.control - 2.dp)
    Layout(
        modifier = modifier
            .clip(RoundedCornerShape(Radii.control))
            .background(c.sunken)
            .padding(3.dp)
            .selectableGroup(),
        content = {
            options.forEachIndexed { i, label ->
                val active = i == selectedIndex
                Box(
                    Modifier
                        .clip(segmentShape)
                        .background(if (active) c.surface else Color.Transparent)
                        .selectable(selected = active, role = role, onClick = { onSelect(i) })
                        .padding(horizontal = 10.dp),
                    contentAlignment = Alignment.Center,
                ) {
                    SmallText(
                        label,
                        color = if (active) c.text else c.text2,
                        weight = if (active) FontWeight.SemiBold else FontWeight.Medium,
                        align = TextAlign.Center,
                    )
                }
            }
        },
    ) { measurables, constraints ->
        val gap = 3.dp.roundToPx()
        val minRow = (Metrics.touchTarget - 6.dp).roundToPx()          // 38dp inside the 3dp inset: a 44dp control
        val natural = measurables.map { it.maxIntrinsicWidth(minRow) }
        val avail = if (constraints.hasBoundedWidth) constraints.maxWidth
            else natural.sum() + gap * (natural.size - 1).coerceAtLeast(0)
        val n = measurables.size
        // Rows of indices: one row of equal widths when the widest label allows it, else packed greedily.
        val rows = ArrayList<List<Int>>()
        val equal = n > 0 && (natural.maxOrNull() ?: 0) * n + gap * (n - 1) <= avail
        if (equal) rows.add((0 until n).toList())
        else {
            var row = ArrayList<Int>()
            var used = 0
            for (i in 0 until n) {
                val w = natural[i]
                if (row.isNotEmpty() && used + gap + w > avail) { rows.add(row); row = ArrayList(); used = 0 }
                used += (if (row.isEmpty()) 0 else gap) + w
                row.add(i)
            }
            if (row.isNotEmpty()) rows.add(row)
        }
        val widths = IntArray(n)
        for (row in rows) {
            val space = avail - gap * (row.size - 1)
            if (equal) row.forEach { widths[it] = space / row.size }
            else {
                // Each segment: its label's width plus an even share of the leftover (never less than it needs).
                val extra = (space - row.sumOf { natural[it] }).coerceAtLeast(0)
                row.forEachIndexed { k, i -> widths[i] = minOf(space, natural[i] + extra / row.size + if (k < extra % row.size) 1 else 0) }
            }
        }
        val rowHeights = rows.map { row -> maxOf(minRow, row.maxOf { measurables[it].minIntrinsicHeight(widths[it]) }) }
        val placeables = arrayOfNulls<androidx.compose.ui.layout.Placeable>(n)
        rows.forEachIndexed { r, row ->
            row.forEach { i -> placeables[i] = measurables[i].measure(Constraints.fixed(widths[i], rowHeights[r])) }
        }
        val height = rowHeights.sum() + gap * (rows.size - 1).coerceAtLeast(0)
        layout(avail, height) {
            var y = 0
            rows.forEachIndexed { r, row ->
                var x = 0
                row.forEach { i -> placeables[i]!!.placeRelative(x, y); x += widths[i] + gap }
                y += rowHeights[r] + gap
            }
        }
    }
}

@Composable
fun Divider(modifier: Modifier = Modifier) {
    Box(modifier.fillMaxWidth().height(1.dp).background(House.colors.line))
}

@Composable
fun VSpace(height: Dp) = Spacer(Modifier.height(height))

@Composable
fun HSpace(width: Dp) = Spacer(Modifier.width(width))

@Composable
fun SectionHeader(text: String, modifier: Modifier = Modifier) {
    Column(modifier.fillMaxWidth().padding(top = 16.dp, bottom = 8.dp)) {
        LabelText(text)
    }
}

/**
 * A list section's header that folds: tap toggles it (the chevron points down when open), long-press offers the
 * section's actions. The count shows how many apps the section holds — useful when it's folded. While [filtering],
 * every section stays open: a tap does nothing, the chevron is muted, and TalkBack says why (long-press still opens
 * the section's actions, which say the same).
 */
@OptIn(androidx.compose.foundation.ExperimentalFoundationApi::class)
@Composable
fun CollapsibleSectionHeader(
    text: String,
    count: Int,
    collapsed: Boolean,
    onToggle: () -> Unit,
    onLongPress: (() -> Unit)? = null,
    modifier: Modifier = Modifier,
    filtering: Boolean = false,
) {
    val c = House.colors
    Row(
        modifier.fillMaxWidth().padding(top = 8.dp)
            .heightIn(min = Metrics.touchTarget)
            .clip(RoundedCornerShape(Radii.control))
            .combinedClickable(
                onClick = { if (!filtering) onToggle() },
                onClickLabel = if (filtering) null else if (collapsed) "Expand" else "Collapse",
                role = Role.Button,
                onLongClick = onLongPress,
                onLongClickLabel = if (onLongPress != null) "Section actions" else null,
            )
            .semantics {
                contentDescription = "$text, $count app${if (count == 1) "" else "s"}, " + when {
                    filtering -> "open — sections stay open while filtering"
                    collapsed -> "folded"
                    else -> "open"
                }
            },
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Glyph(if (collapsed) HouseIcons.ChevronRight else HouseIcons.ChevronDown, 16.dp,
            if (filtering) c.text3.copy(alpha = 0.45f) else c.text3)
        HSpace(6.dp)
        LabelText(text, Modifier.weight(1f))
        if (collapsed) MonoText("$count", color = c.text3)
    }
}
