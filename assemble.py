"""Combine reviewed dashboard assets for Jellyfin's embedded configuration page."""
from pathlib import Path

def read(name):
    return Path(name).read_text()

Path('dashboard.html').write_text(f'''<!doctype html>
<html lang="en">
<head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Recording Health</title></head>
<body>
<div id="RecordingHealthPage" data-role="page" class="page type-interior pluginConfigurationPage">
<div data-role="content"><div class="content-primary">
{read("body.html")}
</div></div>
<script type="text/javascript">
(() => {{
"use strict";
{read("report.js")}
{read("app.js")}
initHealth(document.getElementById("RecordingHealthPage"), window.ApiClient || null);
}})();
</script>
</div>
</body>
</html>
''')
