# Cross Control — Seamless Mouse & Keyboard Sharing

Status: implemented on `feature/cross-control` and verified on Windows and Android (`ZA222R4SZP`).

## How it works

1. **Android setup:** Open Nexus → **Cross Control** (from Home tile or Tools) → enable **Nexus Cross Control** in Accessibility settings, then toggle **Allow mouse sharing** ON for your paired PC.
2. **Windows setup:** In Nexus → **Home** (Cross Control tile) or **Tools → Cross Control**, select **Left of PC** or **Right of PC**, adjust **Cursor speed** / **Scroll speed** / **Natural scrolling**, and click **Enable**.
3. **Seamless transition:** Move your Windows cursor past the configured screen edge (when the phone is connected, authorized, and unlocked). The Windows cursor hides cleanly, and a hardware-accelerated dark pointer appears on the phone.
4. **Input & navigation:**
   - **Trackpad / Mouse:** Move, click, double-click, long-press (and right-click / 2-finger tap by default, or optional Back), drag, and 2-finger vertical/horizontal scroll.
   - **Gesture Navigation:** Tap bottom gesture pill for Home, double-tap for Recents, drag up from bottom pill for Recents/Home, drag down from top bar for Notifications, or use `Alt+Tab` (Recents), `Ctrl+H` (Home), `Esc` (Back), `Ctrl+N` (Notifications).
   - **Keyboard:** Type directly from your laptop keyboard into the focused Android text field (`AccessibilityService` `ACTION_SET_TEXT` / `ACTION_IME_ENTER` / `Ctrl+A/C/V/X`) without switching away from Gboard.
5. **Return & emergency stop:** Move the cursor back across the entry edge to return seamlessly to Windows at the exact edge, or press `Ctrl + Alt + Esc` on Windows / tap **Cross Control · STOP** on Android / lock the phone.
