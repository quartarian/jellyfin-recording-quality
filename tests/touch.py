"""Exercise native Chromium touch gestures against the generated dashboard."""
from pathlib import Path
from playwright.sync_api import sync_playwright

root = Path(__file__).resolve().parents[1]
with sync_playwright() as runner:
    browser = runner.chromium.launch()
    page = browser.new_page(viewport={"width": 390, "height": 844}, has_touch=True, is_mobile=True)
    page.goto((root / 'dashboard.html').as_uri())
    page.locator('[data-rh=files]').set_input_files(root / 'tests/fixtures/synthetic_decode.jsonl')
    page.locator('[data-rh=list] button').first.tap()
    assert '25 of 60 minutes' in page.locator('[data-rh=detail]').inner_text()
    page.locator('.events button').first.tap()
    lane = page.locator('canvas').first
    lane.scroll_into_view_if_needed()
    box = lane.bounding_box()
    time = page.locator('output')
    assert time.inner_text() == '8:00'
    y = box['y'] + 24
    page.touchscreen.tap(box['x'] + box['width'] * 30.8 / 60, y)
    assert time.inner_text() == '8:01'
    page.get_by_text('← 1 s', exact=True).tap()
    assert time.inner_text() == '8:00'
    page.get_by_text('1 s →', exact=True).tap()
    assert time.inner_text() == '8:01'

    client = page.context.new_cdp_session(page)
    def swipe(start, end):
        for i in range(6):
            x = box['x'] + box['width'] * (start + (end-start)*i/5)
            client.send('Input.dispatchTouchEvent', {
                'type': 'touchStart' if i == 0 else 'touchMove',
                'touchPoints': [{'x': x, 'y': y}]
            })
        client.send('Input.dispatchTouchEvent', {'type':'touchEnd', 'touchPoints':[]})

    swipe(.75, .25)
    assert time.inner_text() == '8:31'
    assert page.locator('.axis span').first.inner_text() == '8:00'
    swipe(.25, .75)
    assert time.inner_text() == '8:01'
    assert page.locator('.axis span').first.inner_text() == '7:30'

    def pinch(start, end):
        for i in range(7):
            radius = (start + (end-start)*i/6) / 2
            client.send('Input.dispatchTouchEvent', {
                'type': 'touchStart' if i == 0 else 'touchMove',
                'touchPoints': [{'id': j, 'x':box['x'] + box['width']*x, 'y':y}
                                for j, x in enumerate([.5-radius, .5+radius])]
            })
        client.send('Input.dispatchTouchEvent', {'type':'touchEnd', 'touchPoints':[]})

    pinch(.25, .75)
    assert page.locator('.tools small').inner_text() == 'Showing 20 s'
    assert page.locator('.axis span').first.inner_text() == '7:50'
    assert time.inner_text() == '8:01'
    pinch(.75, .25)
    assert page.locator('.tools small').inner_text() == 'Showing 1 min'
    assert page.locator('.axis span').first.inner_text() == '7:30'
    assert page.evaluate('visualViewport.scale') == 1
    page.get_by_role('button', name='Whole', exact=True).tap()
    assert page.locator('.tools small').inner_text() == 'Showing 60 min'
    browser.close()
    print('Touch navigation passed')
