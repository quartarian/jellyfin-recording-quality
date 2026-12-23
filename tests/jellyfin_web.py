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
    def check_layout(browser, layout):
        page = browser.new_page(viewport={'width': 390, 'height': 844}, device_scale_factor=2)
        page.add_init_script(f"localStorage.setItem('layout', '{layout}')")
        page.set_default_timeout(15000)
        errors = []
        page.on('pageerror', lambda e: errors.append(str(e)))
        page.on('console', lambda m: errors.append(m.text) if m.type == 'error' and 'Recording Health' in m.text else None)
        page.goto(base)
        # The login page can show this button briefly, then open the form itself and hide it again.
        page.locator('#txtManualName:visible, #loginPage .btnManual:visible').first.wait_for()
        for _ in range(15):
            if page.locator('#txtManualName').is_visible():
                break
            try:
                page.locator('#loginPage .btnManual').click(timeout=1000)
            except Exception:
                pass
        page.locator('#txtManualName').fill('tester')
        page.locator('#txtManualPassword').fill(password)
        page.locator('#txtManualPassword').press('Enter')
        page.wait_for_url('**#/home*')
        user = page.evaluate('ApiClient.getCurrentUserId()')
        if SHOTS: SHOTS.mkdir(parents=True, exist_ok=True)
        def intercept(route, calls, value):
            headers = route.request.all_headers()
            assert headers['authorization'].startswith('MediaBrowser ') and 'Token="' in headers['authorization']
            assert 'api_key=' not in route.request.url
            calls.append(value)
            route.fulfill(status=204)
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
            assert page.evaluate("localStorage.getItem('layout')") == layout
            assert page.locator('html').evaluate("el => el.classList.contains('layout-mobile')") == (layout == 'mobile-legacy')
            if SHOTS: page.screenshot(path=str(SHOTS / ('list-' + layout + '-' + theme + '.png')), full_page=True)
            rows.filter(has_text='sample.ts').click()
            page.locator('.rh [data-rh=detail] canvas').first.wait_for()
            if theme == 'dark':
                # Play from the selected second: intercept the remote-control call to this browser.
                plays = []
                page.route('**/Sessions/*/Playing?*', lambda route: intercept(route, plays, route.request.url))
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
                page.route('**/Items/' + 'a' * 32, lambda route: intercept(route, deletes, route.request.method))
                page.locator('.rh .delete-section button').click()
                page.locator('dialog.rh-dialog').get_by_text('Delete', exact=True).click()
                page.locator('.rh [data-rh=listView]').wait_for(state='visible')
                assert deletes == ['DELETE'], deletes
                page.unroute('**/Items/' + 'a' * 32)
                page.reload()
                rows.first.wait_for()
                rows.filter(has_text='sample.ts').click()
                page.locator('.rh [data-rh=detail] canvas').first.wait_for()
            if SHOTS: page.screenshot(path=str(SHOTS / ('report-' + layout + '-' + theme + '.png')), full_page=True)
            page.go_back()
            page.locator('.rh [data-rh=listView]').wait_for(state='visible')
        assert not errors, errors
        page.close()
    with sync_playwright() as pw:
        browser = pw.chromium.launch()
        for layout in ('modern', 'mobile-legacy'):
            check_layout(browser, layout)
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
