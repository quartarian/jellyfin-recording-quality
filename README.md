# Recording Health · dashboard preview 0.1

[![Plugin CI](https://github.com/quartarian/jellyfin-recording-quality/actions/workflows/ci.yml/badge.svg)](https://github.com/quartarian/jellyfin-recording-quality/actions/workflows/ci.yml)

Jellyfin **10.11.6** server plugin for administrators. Open **Dashboard → Plugins → Recording Health**. Everything on the dashboard is read-only.

- **Live:** Jellyfin's in-progress DVR timers and current HDHomeRun readings from the configured tuners' `/status.json`. Devices must be reachable from the Jellyfin server. Idle tuners may only report their resource name.
- **Archive:** browse scan snapshots, filter by issues and inspect per-second picture, concealment and audio events. The existing scans do not include historical tuner samples or packet timestamps. Current signal readings are never attached to old recordings.
- **Navigation:** Back and Forward revisit report selections and list pages, retaining search, filters, zoom and the selected second. The dashboard keeps Jellyfin's URL unchanged. Local file selections last only for the current dashboard session.
- **Timeline:** pinch any graph lane to zoom from the whole recording down to five seconds. Drag to pan, tap to select the nearest second, or use the zoom buttons. With the graph focused, `+` and `-` zoom around the selection and the arrow keys step one second.
- **Limits:** this dashboard does not start scans or record new telemetry. Archive titles may have moved or been deleted. A picture grade applies only to video. Missing packet checks and unavailable audio are not evidence of a clean recording.

## Manual install

1. Extract `Jellyfin.Plugin.RecordingHealth.dll` to a new `RecordingHealth` subdirectory of the server's plugin directory (`/config/plugins/RecordingHealth/` in the official Docker image). Restart Jellyfin when the DVR is idle.
2. Open the plugin page as an administrator. Use **Open local scan files** to select one or both JSONL files in your browser. This selection is temporary. Refresh returns to the server snapshot.
3. Optional persistent reports: place copies of `dvr_results.jsonl` and `dvr_raw.jsonl` in `<Jellyfin data path>/recording-health/` (`/config/data/recording-health/` in the official container). Keep each below 32 MiB. Replace snapshots atomically. No editing of media or client files is required.

The server routes `GET /RecordingHealth/Tuners` and `GET /RecordingHealth/Reports?packets=false|true` require administrator privileges. The page contains no embedded credentials, machine addresses or library data.

## Build and verify

From this folder with Python 3 and .NET SDK 9 or 10:

```sh
python3 assemble.py
dotnet build -c Release
```

`dashboard.html` also opens standalone for local JSONL inspection. The browser test uses synthetic fixtures. From the repository root, with Docker running:

```sh
python3 -m venv .venv
.venv/bin/python -m pip install -r requirements-test.txt
.venv/bin/python -m playwright install --with-deps chromium --only-shell
.venv/bin/python check.py
.venv/bin/python tests/touch.py
package=$(mktemp -d)
cp bin/Release/net9.0/Jellyfin.Plugin.RecordingHealth.dll "$package/"
python3 integration.py jellyfin/jellyfin:10.11.6 "$package"
```

GitHub Actions builds the plugin and runs both suites on pushes and pull requests, or manually from **Actions → Plugin CI**. The browser suite exercises report browsing and graph controls. The integration suite loads the built DLL into a disposable, network-isolated Jellyfin container and verifies the admin page, data endpoints and authentication. No existing server, credentials, media or tuner is required. Download the `RecordingHealth` artifact from a successful workflow run for manual installation.
