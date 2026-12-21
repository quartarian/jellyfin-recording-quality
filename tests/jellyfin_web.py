"""Exercise the dashboard inside real Jellyfin Web (mocked tests can't catch Jellyfin component issues).

Usage: python tests/jellyfin_web.py IMAGE PLUGIN_DIR [SCREENSHOT_DIR]
Reuses integration.py's container setup (admin user, migrated fixture database, one capture),
then logs in through Jellyfin Web in Chromium, checks for page errors, browses the list and a
report in the dark and light themes, and optionally saves phone-size screenshots.
"""
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]
setup = (ROOT / 'integration.py').read_text().split("    api('Users/New'")[0]
setup = setup.replace("'--network','none'", "'-p','127.0.0.1::8096'")
shots = Path(sys.argv[3]) if len(sys.argv) > 3 else None

browser_test = '''
    from playwright.sync_api import sync_playwright
    port = run('port', container, '8096/tcp').split(':')[-1]
    base = 'http://127.0.0.1:' + port + '/web/index.html'
    with sync_playwright() as pw:
        browser = pw.chromium.launch()
        page = browser.new_page(viewport={'width': 390, 'height': 844}, device_scale_factor=2)
        page.set_default_timeout(10000)
        errors = []
        page.on('pageerror', lambda e: errors.append(str(e)))
        page.on('console', lambda m: errors.append(m.text) if m.type == 'error' and 'Recording Health' in m.text else None)
        page.goto(base)
        page.locator('input[type=text]:visible').first.fill('tester')
        page.locator('input[type=password]:visible').first.fill(password)
        page.locator('input[type=password]:visible').first.press('Enter')
        page.wait_for_url('**#/home*')
        user = page.evaluate('ApiClient.getCurrentUserId()')
        for theme in ['dark', 'light']:
            page.evaluate('a => { localStorage.setItem(a[0] + "-appTheme", a[1]); localStorage.setItem(a[0] + "-dashboardTheme", a[1]); }', [user, theme])
            page.goto(base + '#/configurationpage?name=RecordingHealth')
            page.reload()
            rows = page.locator('.rh [data-rh=list] > *')
            try:
                rows.first.wait_for()
            except Exception:
                print('STATUS', page.locator('.rh [data-rh=status]').inner_text(), errors); print(page.evaluate(DEBUG)); raise
            assert 'Reports loaded' in page.locator('.rh [data-rh=status]').inner_text()
            if SHOTS: page.screenshot(path=str(SHOTS / ('list-' + theme + '.png')), full_page=True)
            rows.filter(has_text='sample.ts').click()
            page.locator('.rh [data-rh=detail] canvas').first.wait_for()
            if theme == 'dark':
                # Play from the selected second: intercept the remote-control call to this browser.
                plays = []
                page.route('**/Sessions/*/Playing?*', lambda route: (plays.append(route.request.url), route.fulfill(status=204)))
                page.locator('.rh .plot').press('ArrowRight')
                cursor = page.locator('.rh [data-rh=detail] output').inner_text()
                play = page.locator('.rh .play-row button').first
                assert play.inner_text() == 'Play from ' + cursor
                play.click()
                page.wait_for_function('() => !document.querySelector(".rh .play-row .fieldDescription").textContent.startsWith("Starting")')
                minutes, seconds = cursor.split(':')
                ticks = (int(minutes) * 60 + int(seconds)) * 10000000
                assert len(plays) == 1 and 'startPositionTicks=' + str(ticks) in plays[0] and 'itemIds=' + 'a' * 32 in plays[0], plays
                assert page.locator('.rh .play-row .fieldDescription').inner_text() == ''
                # Deleting goes through Jellyfin's item delete; the dialog must render in Jellyfin Web.
                deletes = []
                page.route('**/Items/' + 'a' * 32, lambda route: (deletes.append(route.request.method), route.fulfill(status=204)))
                page.locator('.rh .delete-section button').click()
                page.locator('dialog.rh-dialog').get_by_text('Delete', exact=True).click()
                page.locator('.rh [data-rh=listView]').wait_for(state='visible')
                assert deletes == ['DELETE'], deletes
                page.unroute('**/Items/' + 'a' * 32)
                page.reload()
                rows.first.wait_for()
                rows.filter(has_text='sample.ts').click()
                page.locator('.rh [data-rh=detail] canvas').first.wait_for()
            if SHOTS: page.screenshot(path=str(SHOTS / ('report-' + theme + '.png')), full_page=True)
            page.go_back()
            page.locator('.rh [data-rh=listView]').wait_for(state='visible')
        assert not errors, errors
        browser.close()
    print('Jellyfin Web dashboard passed')
except Exception:
    print(run('logs', '--tail', '14', container))
    raise
finally:
    run('rm', '-f', container)
'''
SHOTS = shots
DEBUG = '''async () => { const out = [];
  const calls = [() => ApiClient.ajax({type:'GET', url: ApiClient.getUrl('RecordingHealth/Reports', {packets:false}), dataType:'text'}),
                 () => ApiClient.getJSON(ApiClient.getUrl('RecordingHealth/Captures'))];
  for (const f of calls) { try { const r = await f(); out.push(String(JSON.stringify(r)).slice(0, 300)); }
    catch (e) { out.push('ERR ' + (e && (e.status || e.message || e))); } }
  return out; }'''
sys.path.insert(0, str(ROOT))
exec(compile(setup + browser_test, str(ROOT / 'integration.py'), 'exec'))
