package com.nexus.android.ui.theme

import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.graphics.vector.PathParser
import androidx.compose.ui.unit.dp

/**
 * Centralized outline icon set matching Nexus Windows (Icons.xaml) 24x24 stroke geometry.
 */
object NexusIcons {
    private fun outlineIcon(name: String, pathData: String, strokeWidth: Float = 1.75f): ImageVector {
        val nodes = PathParser().parsePathString(pathData).toNodes()
        return ImageVector.Builder(
            name = name,
            defaultWidth = 24.dp,
            defaultHeight = 24.dp,
            viewportWidth = 24f,
            viewportHeight = 24f
        ).addPath(
            pathData = nodes,
            stroke = SolidColor(Color.Black),
            strokeLineWidth = strokeWidth,
            strokeLineCap = StrokeCap.Round,
            strokeLineJoin = StrokeJoin.Round
        ).build()
    }

    // Navigation & Shell
    val Home by lazy {
        outlineIcon("Home", "M3,10.5 L12,3 L21,10.5 M5,9.5 V19.5 A1.5,1.5 0 0,0 6.5,21 H17.5 A1.5,1.5 0 0,0 19,19.5 V9.5 M9.5,21 V15 A2.5,2.5 0 0,1 14.5,15 V21")
    }
    val Files by lazy {
        outlineIcon("Files", "M3,7 A2,2 0 0,1 5,5 H9.2 L11.2,7.2 H19 A2,2 0 0,1 21,9.2 V18 A2,2 0 0,1 19,20 H5 A2,2 0 0,1 3,18 Z")
    }
    val Clipboard by lazy {
        outlineIcon("Clipboard", "M9,3.5 H15 A1.5,1.5 0 0,1 16.5,5 V6.5 H7.5 V5 A1.5,1.5 0 0,1 9,3.5 Z M7.5,5 H5.5 A2,2 0 0,0 3.5,7 V19.5 A2,2 0 0,0 5.5,21.5 H18.5 A2,2 0 0,0 20.5,19.5 V7 A2,2 0 0,0 18.5,5 H16.5 M8.5,12 H15.5 M8.5,16 H13")
    }
    val Tools by lazy {
        outlineIcon("Tools", "M4,4 H10 A1.5,1.5 0 0,1 11.5,5.5 V10 A1.5,1.5 0 0,1 10,11.5 H4 A1.5,1.5 0 0,1 2.5,10 V5.5 A1.5,1.5 0 0,1 4,4 Z M14,4 H20 A1.5,1.5 0 0,1 21.5,5.5 V10 A1.5,1.5 0 0,1 20,11.5 H14 A1.5,1.5 0 0,1 12.5,10 V5.5 A1.5,1.5 0 0,1 14,4 Z M4,14 H10 A1.5,1.5 0 0,1 11.5,15.5 V20 A1.5,1.5 0 0,1 10,21.5 H4 A1.5,1.5 0 0,1 2.5,20 V15.5 A1.5,1.5 0 0,1 4,14 Z M14,14 H20 A1.5,1.5 0 0,1 21.5,15.5 V20 A1.5,1.5 0 0,1 20,21.5 H14 A1.5,1.5 0 0,1 12.5,20 V15.5 A1.5,1.5 0 0,1 14,14 Z")
    }
    val Settings by lazy {
        outlineIcon("Settings", "M12,15 A3,3 0 1,0 12,9 A3,3 0 1,0 12,15 Z M19.4,15 A1.65,1.65 0 0,0 19.73,16.82 L19.79,16.88 A2,2 0 1,1 16.96,19.71 L16.9,19.65 A1.65,1.65 0 0,0 15.08,19.32 A1.65,1.65 0 0,0 14,20.83 V21 A2,2 0 1,1 10,21 V20.91 A1.65,1.65 0 0,0 8.92,19.4 A1.65,1.65 0 0,0 7.1,19.73 L7.04,19.79 A2,2 0 1,1 4.21,16.96 L4.27,16.9 A1.65,1.65 0 0,0 4.6,15.08 A1.65,1.65 0 0,0 3.09,14 H3 A2,2 0 1,1 3,10 H3.09 A1.65,1.65 0 0,0 4.6,8.92 A1.65,1.65 0 0,0 4.27,7.1 L4.21,7.04 A2,2 0 1,1 7.04,4.21 L7.1,4.27 A1.65,1.65 0 0,0 8.92,4.6 H9 A1.65,1.65 0 0,0 10,3.09 V3 A2,2 0 1,1 14,3 V3.09 A1.65,1.65 0 0,0 15.08,4.6 A1.65,1.65 0 0,0 16.9,4.27 L16.96,4.21 A2,2 0 1,1 19.79,7.04 L19.73,7.1 A1.65,1.65 0 0,0 19.4,8.92 V9 A1.65,1.65 0 0,0 20.91,10 H21 A2,2 0 1,1 21,14 H20.91 A1.65,1.65 0 0,0 19.4,15 Z")
    }

    // Common UI
    val ChevronRight by lazy { outlineIcon("ChevronRight", "M9,6 L15,12 L9,18") }
    val ChevronLeft by lazy { outlineIcon("ChevronLeft", "M15,6 L9,12 L15,18") }
    val ChevronDown by lazy { outlineIcon("ChevronDown", "M6,9 L12,15 L18,9") }
    val More by lazy { outlineIcon("More", "M6,12 A1.5,1.5 0 1,1 3,12 A1.5,1.5 0 1,1 6,12 Z M13.5,12 A1.5,1.5 0 1,1 10.5,12 A1.5,1.5 0 1,1 13.5,12 Z M21,12 A1.5,1.5 0 1,1 18,12 A1.5,1.5 0 1,1 21,12 Z") }
    val Close by lazy { outlineIcon("Close", "M6,6 L18,18 M18,6 L6,18") }
    val Plus by lazy { outlineIcon("Plus", "M12,5 V19 M5,12 H19") }
    val Search by lazy { outlineIcon("Search", "M11,19 A8,8 0 1,0 11,3 A8,8 0 0,0 11,19 Z M21,21 L16.65,16.65") }
    val Check by lazy { outlineIcon("Check", "M20,6 L9,17 L4,12") }
    val Refresh by lazy { outlineIcon("Refresh", "M23,4 V10 H17 M1,20 V14 H7 M3.51,9 A9,9 0 0,1 18.36,5.64 L23,10 M1,14 L5.64,18.36 A9,9 0 0,0 20.49,15") }

    // Actions, Files, Devices
    val Upload by lazy { outlineIcon("Upload", "M12,16 V4 M7,9 L12,4 L17,9 M4,17 V19 C4,19.55 4.45,20 5,20 H19 C19.55,20 20,19.55 20,19 V17") }
    val Download by lazy { outlineIcon("Download", "M12,4 V16 M7,11 L12,16 L17,11 M4,17 V19 C4,19.55 4.45,20 5,20 H19 C19.55,20 20,19.55 20,19 V17") }
    val OpenExternal by lazy { outlineIcon("OpenExternal", "M14,4 H20 V10 M10,14 L20,4 M19,14 V19 C19,19.55 18.55,20 18,20 H5 C4.45,20 4,19.55 4,19 V6 C4,5.45 4.45,5 5,5 H10") }
    val FolderOpen by lazy { outlineIcon("FolderOpen", "M3,7 C3,5.9 3.9,5 5,5 H9.5 L11.5,7 H19 C20.1,7 21,7.9 21,9 V17 C21,18.1 20.1,19 19,19 H5 C3.9,19 3,18.1 3,17 Z") }
    val FileGeneric by lazy { outlineIcon("FileGeneric", "M6,2 H14 L19,7 V20 C19,21.1 18.1,22 17,22 H6 C4.9,22 4,21.1 4,20 V4 C4,2.9 4.9,2 6,2 Z M13,3 V8 H18") }
    val Send by lazy { outlineIcon("Send", "M3,12 L21,4 L14,20 L11.5,13.5 L3,12 Z") }
    val Trash by lazy { outlineIcon("Trash", "M3,6 H21 M8,6 V4 C8,3.45 8.45,3 9,3 H15 C15.55,3 16,3.45 16,4 V6 M19,6 V20 C19,20.55 18.55,21 18,21 H6 C5.45,21 5,20.55 5,20 V6") }

    // Media, Tools & Devices
    val Play by lazy { outlineIcon("Play", "M7,5 L19,12 L7,19 Z") }
    val Pause by lazy { outlineIcon("Pause", "M7,5 H10 V19 H7 Z M14,5 H17 V19 H14 Z") }
    val PrevTrack by lazy { outlineIcon("PrevTrack", "M19,20 L9,12 L19,4 V20 Z M5,19 V5") }
    val NextTrack by lazy { outlineIcon("NextTrack", "M5,4 L15,12 L5,20 V4 Z M19,5 V19") }
    val Volume by lazy { outlineIcon("Volume", "M11,5 L6,9 H2 V15 H6 L11,19 V5 Z M15.54,8.46 A5,5 0 0,1 15.54,15.54 M19.07,4.93 A10,10 0 0,1 19.07,19.07") }
    val VolumeMute by lazy { outlineIcon("VolumeMute", "M11,5 L6,9 H2 V15 H6 L11,19 V5 Z M23,9 L17,15 M17,9 L23,15") }
    val Bell by lazy { outlineIcon("Bell", "M6,8.5 A6,6 0 0,1 18,8.5 C18,14.5 20.5,16.5 20.5,16.5 H3.5 C3.5,16.5 6,14.5 6,8.5 Z M10.3,20 A1.8,1.8 0 0,0 13.7,20") }
    val Monitor by lazy { outlineIcon("Monitor", "M3,4 H21 A2,2 0 0,1 23,6 V15 A2,2 0 0,1 21,17 H3 A2,2 0 0,1 1,15 V6 A2,2 0 0,1 3,4 Z M8,21 H16 M12,17 V21") }
    val Laptop by lazy { outlineIcon("Laptop", "M4,6 H20 A1,1 0 0,1 21,7 V16 H3 V7 A1,1 0 0,1 4,6 Z M2,18 H22") }
    val Smartphone by lazy { outlineIcon("Smartphone", "M7,2 H17 A2,2 0 0,1 19,4 V20 A2,2 0 0,1 17,22 H7 A2,2 0 0,1 5,20 V4 A2,2 0 0,1 7,2 Z M11,18 H13") }
    val Camera by lazy { outlineIcon("Camera", "M23,7 L16,12 L23,17 V7 Z M3,5 H14 A2,2 0 0,1 16,7 V17 A2,2 0 0,1 14,19 H3 A2,2 0 0,1 1,17 V7 A2,2 0 0,1 3,5 Z") }
    val Cast by lazy { outlineIcon("Cast", "M2,16.1 A5,5 0 0,1 5.9,20 M2,12.05 A9,9 0 0,1 9.95,20 M2,8 V6 A2,2 0 0,1 4,4 H20 A2,2 0 0,1 22,6 V18 A2,2 0 0,1 20,20 H14 M2,20 H2.01") }
    val Keyboard by lazy { outlineIcon("Keyboard", "M3,6 H21 A2,2 0 0,1 23,8 V16 A2,2 0 0,1 21,18 H3 A2,2 0 0,1 1,16 V8 A2,2 0 0,1 3,6 Z M6,10 H6.01 M10,10 H10.01 M14,10 H14.01 M18,10 H18.01 M7,14 H17") }
    val Trackpad by lazy { outlineIcon("Trackpad", "M4,5 H20 A2,2 0 0,1 22,7 V17 A2,2 0 0,1 20,19 H4 A2,2 0 0,1 2,17 V7 A2,2 0 0,1 4,5 Z M2,14 H22 M12,14 V19") }
    val Presentation by lazy { outlineIcon("Presentation", "M3,4 H21 V15 H3 Z M12,15 V20 M8,20 H16 M9,8 L14,10 L9,12 Z") }
    val Locate by lazy { outlineIcon("Locate", "M12,21 C12,21 18,14.7 18,10 A6,6 0 1,0 6,10 C6,14.7 12,21 12,21 Z M12,12 A2,2 0 1,0 12,8 A2,2 0 0,0 12,12 Z") }
    val Shield by lazy { outlineIcon("Shield", "M12,22 C12,22 20,18 20,12 V5 L12,2 L4,5 V12 C4,18 12,22 12,22 Z") }
    val Lock by lazy { outlineIcon("Lock", "M6,11 H18 V20 H6 Z M8,11 V8 A4,4 0 0,1 16,8 V11") }
    val Power by lazy { outlineIcon("Power", "M12,3 V11 M17.66,6.34 A8,8 0 1,1 6.34,6.34") }
    val Moon by lazy { outlineIcon("Moon", "M21,12.79 A9,9 0 1,1 11.21,3 A7,7 0 0,0 21,12.79 Z") }
    val Hibernate by lazy {
        outlineIcon(
            "Hibernate",
            "M12,3 V12 M8,7.5 L12,11.5 L16,7.5 M5,16 H19 A2,2 0 0,1 21,18 V19 A2,2 0 0,1 19,21 H5 A2,2 0 0,1 3,19 V18 A2,2 0 0,1 5,16 Z M16.5,18.5 H16.51"
        )
    }
    val Stop by lazy { outlineIcon("Stop", "M7,7 H17 V17 H7 Z") }
    val Wifi by lazy { outlineIcon("Wifi", "M5,12.55 A11,11 0 0,1 19.08,12.55 M1.42,9 A16,16 0 0,1 22.58,9 M8.53,16.11 A6,6 0 0,1 15.48,16.11 M12,20 H12.01") }
    val Image by lazy { outlineIcon("Image", "M5,3 H19 A2,2 0 0,1 21,5 V19 A2,2 0 0,1 19,21 H5 A2,2 0 0,1 3,19 V5 A2,2 0 0,1 5,3 Z M8.5,10 A1.5,1.5 0 1,0 8.5,7 A1.5,1.5 0 0,0 8.5,10 Z M21,15 L16,10 L5,21") }
    val Sync by lazy { outlineIcon("Sync", "M17,1 L21,5 L17,9 M3,11 V9 A4,4 0 0,1 7,5 H21 M7,23 L3,19 L7,15 M21,13 V15 A4,4 0 0,1 17,19 H3") }
    val Sliders by lazy { outlineIcon("Sliders", "M4,21 V14 M4,10 V3 M12,21 V12 M12,8 V3 M20,21 V16 M20,12 V3 M1,14 H7 M9,8 H15 M17,16 H23") }
    val Info by lazy { outlineIcon("Info", "M12,22 A10,10 0 1,0 12,2 A10,10 0 0,0 12,22 Z M12,16 V12 M12,8 H12.01") }
    val Activity by lazy { outlineIcon("Activity", "M22,12 H18 L15,21 L9,3 L6,12 H2") }
    val Qr by lazy { outlineIcon("Qr", "M3,3 H9 V9 H3 Z M15,3 H21 V9 H15 Z M3,15 H9 V21 H3 Z M15,15 H18 V18 H15 Z M18,18 H21 V21 H18 Z") }
    val Microphone by lazy { outlineIcon("Microphone", "M9,4 A3,3 0 0,1 15,4 V11 A3,3 0 0,1 9,11 Z M6,11 A6,6 0 0,0 18,11 M12,17 V21 M9,21 H15") }
    val Headphones by lazy { outlineIcon("Headphones", "M4,14 V12 A8,8 0 0,1 20,12 V14 M4,14 H7 V20 H4 Z M17,14 H20 V20 H17 Z") }
    val Palette by lazy { outlineIcon("Palette", "M12,3 A9,9 0 1,0 12,21 A2,2 0 0,0 14,19 V18 A2,2 0 0,1 16,16 H18 A3,3 0 0,0 21,13 A9,9 0 0,0 12,3 Z") }
    val Storage by lazy { outlineIcon("Storage", "M4,6 C4,4.34 7.58,3 12,3 C16.42,3 20,4.34 20,6 V18 C20,19.66 16.42,21 12,21 C7.58,21 4,19.66 4,18 Z M4,12 C4,13.66 7.58,15 12,15 C16.42,15 20,13.66 20,12 M4,6 C4,7.66 7.58,9 12,9 C16.42,9 20,7.66 20,6") }
    val Spark by lazy { outlineIcon("Spark", "M12,3 L14.2,9.8 L21,12 L14.2,14.2 L12,21 L9.8,14.2 L3,12 L9.8,9.8 Z") }
    val Expand by lazy {
        outlineIcon("Expand", "M9,4 H4 V9 M4,4 L10,10 M15,20 H20 V15 M20,20 L14,14", strokeWidth = 2f)
    }
    val Collapse by lazy {
        outlineIcon("Collapse", "M4,4 L10,10 M6,10 H10 V6 M20,20 L14,14 M18,14 H14 V18", strokeWidth = 2f)
    }
}
