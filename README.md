# Recording Health 0.4.1.0

[![Plugin CI](https://github.com/quartarian/jellyfin-recording-quality/actions/workflows/ci.yml/badge.svg)](https://github.com/quartarian/jellyfin-recording-quality/actions/workflows/ci.yml)

Jellyfin **12.4** server plugin for administrators (.NET 10, Jellyfin FFmpeg 8.1). Open **Dashboard → Plugins → Recording Health** in Modern or Legacy.

- **Live:** Jellyfin's in-progress DVR timers and current HDHomeRun readings from the configured tuners' `/status.json`. Devices must be reachable from the Jellyfin server. Idle tuners may only report their resource name.
- **Archive:** browse SQLite reports newest first. Dates come from the DVR timer start, or Jellyfin's item creation time for imported recordings. Select a thumbnail or **View in Jellyfin** to open the original item. A green check means the completed checks detected no issues.
- **Navigation:** The list defaults to **With issues**. Select **All recordings** to include healthy reports. Overview totals always cover the full archive. In a report, **Previous** and **Next** follow the current filtered order across list pages. **Back to list** or browser Back returns to the last viewed row. Browser Forward restores the report, zoom and selected second.
- **Timeline:** pinch any graph lane to zoom from the whole recording down to five seconds. Drag to pan, tap to select the nearest second, or use the zoom buttons. With the graph focused, `+` and `-` zoom around the selection and the arrow keys step one second.
- **Signal capture:** while Jellyfin's DVR is recording, a background service polls each configured HDHomeRun's `status.json` once a second and stores signal strength, signal quality, symbol quality and stream rate against that recording. The capture start comes from the recording file itself, so dates and timeline positions are exact. A reading is attributed only when exactly one tuner is on the recording's channel; otherwise the second is stored as *tuner uncertain*, *no matching tuner* or *tuner unreachable* rather than guessed. The service never opens streams, changes tuners or touches recordings. When the recording appears in the library, its report is linked to the item.
- **Packet scan during recording:** the plugin reads each DVR file from the start while it is being written (a few seconds behind) and saves uncorrectable packets, continuity errors, sync losses and clock gaps per second. Evidence is saved before any post-processor can rewrite the file. Recordings missed while Jellyfin was down are scanned afterwards.
- **Automatic analysis:** when a recording finishes and appears in the library, a full decode with Jellyfin's FFmpeg is queued (newest first, one at a time, idle CPU priority, deferred while anyone is watching). Results appear in the report like imported scans. The queue survives restarts.
- **Play from a moment:** in a report, **Play from 18:42** starts the recording at the selected second in this browser via Jellyfin's remote-control API; **Play on…** lists other controllable Jellyfin devices.
- **Delete:** the button at the bottom of a report deletes the recording through Jellyfin after confirmation. Queued or running analysis is cancelled and the recording's readings and report are removed. Disabled while the recording is in progress. A picture grade applies only to video. Missing packet checks and unavailable audio are not evidence of a clean recording.

## Manual install

1. Extract `Jellyfin.Plugin.RecordingHealth.dll` to a new `RecordingHealth` subdirectory of the server's plugin directory (`/config/plugins/RecordingHealth/` in the official Docker image). Restart Jellyfin when the DVR is idle.
2. Persistent reports come from `<Jellyfin data path>/recording-health/reports.db`. The plugin uses the SQLite provider bundled with Jellyfin.
3. Existing configuration XML and schema v5 reports are reused directly. Keep a pre-upgrade Jellyfin backup for server rollback. Do not run the archive importer on an existing reports database.

## Migrate a 0.1 archive

Use Python 3.10+ on the host with read access to the Jellyfin 12.4 SQLite catalog, timers, recordings and legacy scanner outputs. Set paths to match your mounts. In this example the scanner saw `/old/media`, Jellyfin sees `/media`, and the host sees `/srv/media`. For recordings under Jellyfin's data directory, add `--server-data-root /config/data` (the server-side path) to expand `%AppDataPath%` catalog entries.

```sh
python3 migrate.py --data /srv/jellyfin/config/data \
  --archive /srv/jellyfin/config/data/recording-health \
  --scan-root /old/media --library-root /media --media-root /srv/media
```

This dry run reads `dvr_results.jsonl` and/or `dvr_raw.jsonl`. It checks exact relative paths and byte sizes, skips `.d.ts` files and stops on unmatched files. Optional `--deletion-log FILE` excludes confirmed deletions using `{"deleted":[{"path":"/old/media/example.ts","size":123}]}`. After verifying the counts, repeat with `--output /srv/jellyfin/config/data/recording-health/reports.db`. The output must not exist. Run as the Jellyfin service user or give it ownership of the file and write access to the directory. Keep a rollback copy of the original snapshots outside the live folder.

The catalog is opened read-only. Duplicate paths stop the import if they match a report. The monitor links a capture to the physical video's own ID, including alternate versions, and leaves conflicting identities for inspection. On removal, the plugin clears matching evidence only if the file is absent, its parent is accessible and no same-stem replacement exists. DVR Compression can transfer the report to the new MKV. Files removed offline or with their whole directory may require manual reconciliation. Confirmed dashboard deletes use Jellyfin's item deletion API.

The server routes `GET /RecordingHealth/Tuners` and `GET /RecordingHealth/Reports?packets=false|true` require administrator privileges. The page contains no embedded credentials, machine addresses or library data.

## Build and verify

From this folder with Python 3 and .NET SDK 10:

```sh
python3 assemble.py
dotnet build -c Release
dotnet test tests/Unit
```

`dashboard.html` also opens standalone. The browser test uses synthetic fixtures. From the repository root, with Docker running:

```sh
python3 -m venv .venv
.venv/bin/python -m pip install -r requirements-test.txt
.venv/bin/python -m playwright install --with-deps chromium --only-shell
.venv/bin/python check.py
.venv/bin/python tests/touch.py
package=$(mktemp -d)
cp bin/Release/net10.0/Jellyfin.Plugin.RecordingHealth.dll "$package/"
python3 integration.py jellyfin/jellyfin:12.4 "$package"
.venv/bin/python tests/jellyfin_web.py jellyfin/jellyfin:12.4 "$package"
```

GitHub Actions builds the plugin and runs both suites on pushes and pull requests, or manually from **Actions → Plugin CI**. The browser suite exercises report browsing and graph controls. The integration suite loads the built DLL into a disposable, network-isolated Jellyfin container and verifies the admin page, data endpoints and authentication. No existing server, credentials, media or tuner is required. Download the `RecordingHealth` artifact from a successful workflow run for manual installation.
