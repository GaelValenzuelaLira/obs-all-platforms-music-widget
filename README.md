# OBS Local Windows Music Widget

A lightweight OBS music widget that displays whatever is currently playing on **Windows 10/11** in real time—no accounts, no API keys, and no external scrobbling delays.

It uses a **two-layer detection engine**:
1. **Windows Media Session (GSMTC)** as the primary source (with direct in-memory album artwork).
2. **Automatic Win32 window-title fallback** if Windows Media Session is unavailable or disabled (for example on custom/debloated Windows builds or when Spotify's desktop media overlay is turned off), supporting **Spotify Desktop**, **TIDAL**, **VLC**, **foobar2000**, **MusicBee**, **AIMP**, and web browsers running **Spotify Web**, **YouTube Music**, **SoundCloud**, **Deezer**, or **Apple Music Web**.

## Features

- **Real-time updates** (refreshes every 1.5 seconds by default).
- **Zero external dependencies**: uses Windows' built-in `.NET Framework 4` compiler on first launch—no Node.js, Python, or npm installs needed.
- **Ultra-low resource usage**: compiles `server.cs` into a tiny silent native executable (`run widget\.bin\widget-server.exe`) with **no console window**, **0% idle CPU**, and automatic working-set memory trimming.
- **Direct album artwork**: serves the player's own cover art directly from Windows memory, with automatic fallback to the iTunes Search API (`300x300`) and a local gray placeholder (`assets/solid gray.jpg`).
- **One-click silent autostart**: optional script to run silently every time Windows starts.

## Preview

Here is a preview of how the widget looks when added to OBS:

![Widget Preview](assets/Preview.PNG)

## Requirements

- **Windows 10 or Windows 11**
- **OBS Studio** (or any browser)

## How to Use

### Step 1: Download the Project

Clone or download this repository as a ZIP and extract it to a permanent folder (for example, `C:\OBS-Music-Widget\`).

### Step 2: Start the Local Server

Open the **`run widget`** folder and choose one of the following options:

- **Option A — Automatic silent startup with Windows (Recommended):**
  1. Double-click **`run widget\install-autostart.bat`**.
  2. On first run, it builds `run widget\.bin\widget-server.exe` from `server.cs`, starts it silently in the background, and adds a shortcut to Windows Startup.
  3. To disable autostart later, double-click **`run widget\uninstall-autostart.bat`**.

- **Option B — Manual start/stop:**
  1. Double-click **`run widget\start-widget.bat`** before streaming to start the background server.
  2. Double-click **`run widget\stop-widget.bat`** whenever you want to stop it.

> **Note:** If you move the project folder to a different path after enabling autostart, simply run `run widget\install-autostart.bat` again to update the shortcut.

### Step 3: Add the Widget to OBS

1. Open **OBS Studio**.
2. In the **Sources** panel, click **+** and select **Browser**.
3. Give the source a name (for example, `Music Widget`) and click **OK**.
4. In the **URL** field, enter:
   ```text
   http://127.0.0.1:4123
   ```
5. Set **Width** to `840` and **Height** to `240` (or adjust as needed) and click **OK**.

## Configuration (Optional)

You can customize the widget in [`config.js`](config.js):

```javascript
const config = {
    serverUrl: "http://127.0.0.1:4123", // Local server URL and port
    refreshIntervalMs: 1500,            // Refresh interval in milliseconds
    maxTextLength: 24,                  // Max characters before truncating with "..."
};
```

If you change the port in `config.js`, run `run widget\stop-widget.bat` and then `run widget\start-widget.bat` so the local server restarts on the new port.

## Project Structure

### Root (Source Files)

| File / Folder | Purpose |
| --- | --- |
| `index.html` | Widget HTML markup (`#image`, `#artist`, `#song`). |
| `styles.css` | Widget visual styling. |
| `script.js` | Frontend polling and cover art fallback logic. |
| `config.js` | Optional port, refresh interval, and text truncation settings. |
| `server.cs` | Source code of the lightweight local Windows media & HTTP server. |
| `assets/` | Preview image and local fallback artwork (`solid gray.jpg`). |

### `run widget/` (Runner Scripts)

| File | Purpose |
| --- | --- |
| `run widget\start-widget.bat` | Compiles `server.cs` (only on first run or after edits) and starts the silent background server. |
| `run widget\stop-widget.bat` | Stops the background widget server. |
| `run widget\install-autostart.bat` | Builds/starts the server and enables silent startup when Windows boots. |
| `run widget\uninstall-autostart.bat` | Removes the Windows Startup shortcut. |
