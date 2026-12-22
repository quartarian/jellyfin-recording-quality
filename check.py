"""Browser acceptance check against fully synthetic fixtures.

Run from the repo root with:  python3 check.py

Scan data comes only from tests/fixtures/*.jsonl (small synthetic decode and
transport snapshots with fictional titles); no private library data is needed.
The page's ApiClient is mocked by an init script; load() below swaps the mock
server's reports for new fixture text. dashboard.html is generated via
assemble.py if missing.
"""
from pathlib import Path
import subprocess
import sys

from playwright.sync_api import sync_playwright

ROOT = Path(__file__).resolve().parent
FIXTURES = ROOT / "tests" / "fixtures"
DECODE_FIXTURE = (FIXTURES / "synthetic_decode.jsonl").read_text()
PACKETS_FIXTURE = (FIXTURES / "synthetic_transport.jsonl").read_text()


def load(page, decode_text, packets_text='', captures=None):
    """Point the mocked ApiClient at new fixture text, refresh, and wait for the list.

    captures=None leaves the current mock captures untouched; pass [] for none.
    Strings are passed as arguments, never interpolated into the script.
    """
    before = page.evaluate("() => document.querySelector('[data-rh=list]').textContent")
    page.evaluate(
        "(args) => { window.__reports = { decode: args[0], packets: args[1] };"
        " if (args[2] != null) window.__captures = args[2]; }",
        [decode_text, packets_text, captures],
    )
    page.locator('[data-rh=refresh]').click()
    page.wait_for_function(
        "text => document.querySelector('[data-rh=list]').textContent !== text",
        arg=before,
    )


def summary_counts(page):
    counts = {}
    for article in page.locator('[data-rh=summary] article').all():
        counts[article.locator('small').inner_text()] = int(article.locator('b').inner_text())
    return counts


with sync_playwright() as runner:
    browser = runner.chromium.launch()
    page = browser.new_page(viewport={"width": 360, "height": 800})
    errors = []
    page.on("pageerror", lambda e: errors.append(str(e)))
    page.add_init_script("""window.__reports = {
      decode: [
        {path:'old.ts',size:1,duration_s:30,minutes:1,video_damaged_seconds:2,audio_checked:true,
         recorded_at:'2025-02-13T12:00:00Z',date_source:'created'},
        {path:'new.ts',size:2,duration_s:30,minutes:1,video_damaged_seconds:0,audio_checked:true,
         recorded_at:'2026-02-13T12:00:00Z',date_source:'timer',item_id:'a'.repeat(32)}
      ].map(r=>JSON.stringify(r)).join('\\n'),
      packets: ''
    };
    window.__captures = [
      {capture_id:1,item_id:'a'.repeat(32),path:'new.ts',size:2,title:'New',channel:'3.1',started_at:'2026-02-13T12:00:00Z',
       ended_at:'2026-02-13T12:00:30Z',status:'completed',tuner:'tuner0',seconds:30,samples:1,coverage:1,
       min_strength:90,min_quality:90,min_symbol:100,symbol_dips:0},
      {capture_id:2,item_id:null,path:'live.ts',size:null,title:'Live show',channel:'3.1',started_at:'2024-02-13T12:00:00Z',
       ended_at:null,status:'recording',tuner:'tuner0',seconds:20,samples:3,coverage:0.1,
       min_strength:80,min_quality:60,min_symbol:62,symbol_dips:1,
       transport:{state:'scanning',tei:0,continuity:3,sync_losses:0,gap_seconds:2.5,position:19,live:true}},
      {capture_id:3,item_id:null,path:'quiet.ts',size:5,title:'Quiet show',channel:'8.3',started_at:'2023-02-13T12:00:00Z',
       ended_at:'2023-02-13T12:01:00Z',status:'completed',tuner:'tuner0',seconds:60,samples:60,coverage:1,
       min_strength:84,min_quality:64,min_symbol:100,symbol_dips:0}
    ];
    window.ApiClient = {
      getUrl: (path, query) => query?.packets ? 'packets' : path,
      serverId: () => 'testserver',
      getImageUrl: id => 'data:image/svg+xml,<svg xmlns="http://www.w3.org/2000/svg"/>',
      getJSON: async path => path === 'RecordingHealth/Captures' ? window.__captures : ({
        'LiveTv/Timers': {Items:[{Name:"Test timer",Status:"InProgress"}]},
        'RecordingHealth/Tuners': [{device:1,tuners:[{resource:"tuner0",strength:78,quality:90,symbol:100,channel:"5.1"}]}],
        'RecordingHealth/Captures/1/Samples': [[0,90,90,100,3e6,0]],
        'RecordingHealth/Captures/3/Samples': [[0,84,64,0,4e5,0],[1,84,64,0,4e5,0],[2,84,64,100,4e5,0]],
        'RecordingHealth/Captures/2/Transport': {seconds:[[5,0,3,0]], gaps:[[6,2.5]]},
        'RecordingHealth/Captures/2/Samples': [[0,95,90,100,3e6,0],[5,80,60,62,3e6,0],[6,null,null,null,null,2]]
      })[path],
      ajax: async req => req.type === 'DELETE' ? ((window.__deleted = window.__deleted || []).push(req.url), '')
        : req.url === 'packets' ? window.__reports.packets : window.__reports.decode
    }""")
    dashboard = ROOT / "dashboard.html"
    if not dashboard.exists():
        subprocess.run([sys.executable, "assemble.py"], cwd=ROOT, check=True)
    page.goto(dashboard.resolve().as_uri())
    page.evaluate("history.replaceState({ key: 'jellyfin', idx: 7 }, '')")
    page.locator("#RecordingHealthPage").dispatch_event("viewshow")
    page.set_default_timeout(3000)
    page.get_by_text("Test timer", exact=False).first.wait_for()
    assert '78' in page.locator('[data-rh=tuners]').inner_text()
    listing = page.locator('[data-rh=listView]')
    mode = page.locator('[data-rh=filter]')
    rows = page.locator('[data-rh=list] button')
    previous = page.locator('[data-rh=previousReport]')
    following = page.locator('[data-rh=nextReport]')
    def back_to_list():
        page.locator('[data-rh=returnList]').click()
        listing.wait_for(state='visible')
    assert mode.input_value() == 'issues'
    # Default view: issues plus recordings not yet analyzed, even with clean signal.
    assert rows.count() == 3 and 'old.ts' in rows.first.inner_text()
    assert 'Live show' in rows.nth(1).inner_text() and 'Recording' in rows.nth(1).inner_text()
    assert 'Quiet show' in rows.last.inner_text() and 'Not analyzed' in rows.last.inner_text()
    # Symbol quality reads 0 while the tuner locks on: shown as Tuning, never as a dip.
    rows.last.click()
    page.locator('[data-rh=detail] canvas').first.wait_for()
    assert page.locator('.label b').nth(2).inner_text() == '100%'
    page.locator('.plot').press('ArrowLeft')
    assert page.locator('.label b').nth(2).inner_text() == 'Tuning'
    back_to_list()
    assert summary_counts(page)['Total'] == 4
    mode.select_option('all')
    newest = page.locator('[data-rh=list] button').first
    newest.locator('.healthy').wait_for()
    assert 'new.ts' in newest.inner_text() and '2026' in newest.inner_text()
    last_text = page.locator('[data-rh=list] button').nth(1).inner_text()
    assert 'Recorded' in last_text and '2025' in last_text
    newest.click()
    assert listing.is_hidden() and previous.is_disabled()
    assert page.locator('a.media-link:has(img)').get_attribute('href') == '#/details?id=' + 'a'*32 + '&serverId=testserver'
    page.locator('[data-rh=detail] article').filter(has_text='Reception').wait_for()
    following.click()
    assert page.locator('[data-rh=detail] h2').inner_text() == 'old.ts'
    following.click()
    assert page.locator('[data-rh=detail] h2').inner_text() == 'Live show'
    page.locator('[data-rh=detail] canvas').first.wait_for()
    # Three signal lanes plus the live packet-error lane.
    assert page.locator('[data-rh=detail] canvas').count() == 4
    assert page.locator('.label b').nth(3).inner_text() == '3 · max 3'
    gaps_card = page.locator('[data-rh=detail] article').filter(has_text='Suspected gaps').inner_text()
    assert '2.5' in gaps_card
    reception = page.locator('[data-rh=detail] article').filter(has_text='Reception').inner_text()
    assert 'tuner0' in reception and '62%' in reception
    # Initial cursor lands on the symbol-quality dip.
    assert page.locator('.label b').nth(2).inner_text() == '62%'
    page.locator('.plot').press('ArrowRight')
    assert page.locator('.label b').nth(2).inner_text() == 'Tuner uncertain'
    assert page.locator('.label b').nth(3).inner_text() == 'Signal gap · 3 s missing'
    previous.click()
    previous.click()
    assert page.locator('[data-rh=detail] h2').inner_text() == 'new.ts'
    back_to_list()
    assert mode.input_value() == 'all'
    mode.select_option('issues')
    load(page, DECODE_FIXTURE, PACKETS_FIXTURE, captures=[])
    page.locator('[data-rh=list] button').filter(has_text='Testorama').wait_for()
    print(page.locator('[data-rh=summary]').inner_text())
    assert summary_counts(page) == {"Total": 2, "With issues": 1, "Partial": 0, "Suspected gaps": 1}
    page.locator('[data-rh=search]').fill("Testorama")
    page.locator('[data-rh=list] button').first.click()
    assert previous.is_disabled() and following.is_disabled()
    assert page.locator('canvas').count() == 3
    assert page.locator('.label b').first.inner_text() == '42 · max 42'
    gap_card = page.locator('[data-rh=detail] article').filter(has_text='Suspected gaps')
    assert gap_card.count() == 1 and '102s' in gap_card.inner_text()
    zoom_in = page.get_by_role('button', name='+ Zoom in', exact=True)
    zoom_out = page.get_by_role('button', name='− Zoom out', exact=True)
    assert zoom_out.is_disabled()
    zoom_in.click()
    zoom_in.click()
    assert page.locator('.axis span').all_inner_texts() == ['0:30', '8:00', '15:30']
    zoom_out.click()
    assert page.locator('.axis span').all_inner_texts() == ['0:00', '15:00', '30:00']
    page.locator('canvas').first.click()
    plot = page.locator('.plot')
    before = page.locator("output").inner_text()
    plot.press("ArrowRight")
    assert before != page.locator("output").inner_text()
    assert page.locator('.label b').first.inner_text().startswith('0 ')
    for width in (320, 1280):
        page.set_viewport_size({"width": width, "height": 800})
        assert page.evaluate("document.documentElement.scrollWidth <= innerWidth"), width
    # Back hides the detail again; Forward restores it with zoom/cursor state.
    pinned_output = page.locator('output').inner_text()
    page.evaluate('history.back()')
    page.locator('[data-rh=detail]').wait_for(state='hidden')
    assert page.locator('[data-rh=search]').input_value() == 'Testorama'
    page.evaluate('history.forward()')
    page.locator('[data-rh=detail]').wait_for(state='visible')
    assert page.locator('.axis span').all_inner_texts() == ['0:00', '15:00', '30:00']
    assert page.locator('output').inner_text() == pinned_output
    assert page.evaluate("history.state.key === 'jellyfin' && history.state.idx === 7")
    back_to_list()
    page.locator('[data-rh=search]').fill('')
    load(page, 'not JSON\n{"path":"test/<img src=x>.ts","bytes":123,"duration_s":3600,"packets":6000,"cc_errors":3,"tei":2,"resyncs":0,"dropout_s":102}\n', captures=[])
    page.locator('[data-rh=list] button').filter(has_text='<img src=x>').click()
    assert page.locator('canvas, img').count() == 0
    assert '102' in page.locator('[data-rh=detail]').inner_text()
    back_to_list()
    assert summary_counts(page) == {"Total": 1, "With issues": 1, "Partial": 1, "Suspected gaps": 1}
    # Traverse the page boundary without adding a history entry per report.
    load(page, '\n'.join('{"path":"show%d.ts","bytes":5,"duration_s":30,"packets":12,"tei":1}' % i
                          for i in range(55)), captures=[])
    assert rows.count() == 50 and page.locator('[data-rh=page]').inner_text() == '1 / 2'
    rows.filter(has_text='show49.ts').click()
    following.click()
    assert page.locator('[data-rh=position]').inner_text() == '51 of 55'
    back_to_list()
    assert rows.first.inner_text().startswith('show50.ts') and rows.count() == 5
    assert rows.first.evaluate('el => document.activeElement === el')
    # Delete from the report: confirmation dialog, Cancel by default, then Jellyfin's item delete.
    keep = '{"path":"keep.ts","size":3,"duration_s":30,"minutes":1,"video_damaged_seconds":2,"audio_checked":true,"item_id":"%s","recorded_at":"2026-03-01T12:00:00Z"}' % ('c' * 32)
    gone = '{"path":"gone.ts","size":4,"duration_s":30,"minutes":1,"video_damaged_seconds":2,"audio_checked":true,"item_id":"%s","recorded_at":"2026-03-02T12:00:00Z"}' % ('d' * 32)
    live = [{'capture_id': 9, 'item_id': 'e' * 32, 'path': 'rec.ts', 'size': None, 'title': 'Still recording', 'channel': '3.1',
             'started_at': '2026-03-03T12:00:00Z', 'ended_at': None, 'status': 'recording', 'tuner': 'tuner0', 'seconds': 20,
             'samples': 1, 'coverage': 1, 'min_strength': 80, 'min_quality': 60, 'min_symbol': 62, 'symbol_dips': 1}]
    load(page, keep + '\n' + gone, captures=live)
    delete = page.locator('[data-rh=detail] .delete-section button')
    dialog = page.locator('dialog.rh-dialog')
    rows.filter(has_text='gone.ts').click()
    delete.click()
    assert dialog.is_visible() and 'gone.ts' in dialog.inner_text()
    assert page.evaluate("document.activeElement.textContent") == 'Cancel'
    page.keyboard.press('Escape')
    dialog.wait_for(state='detached')
    delete.click()
    dialog.get_by_text('Delete', exact=True).click()
    listing.wait_for(state='visible')
    assert page.evaluate('window.__deleted') == ['Items/' + 'd' * 32]
    assert rows.filter(has_text='gone.ts').count() == 0 and rows.filter(has_text='keep.ts').count() == 1, rows.all_inner_texts()
    assert page.locator('[data-rh=status]').inner_text() == 'Deleted gone.ts.'
    rows.filter(has_text='Still recording').click()
    assert delete.is_disabled() and 'Stop the recording' in page.locator('.delete-section').inner_text()
    back_to_list()
    assert not errors, errors
    print("Browser acceptance passed")
    browser.close()
