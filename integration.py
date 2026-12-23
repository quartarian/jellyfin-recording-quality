"""Smoke-test the package in a disposable, offline Jellyfin Docker container."""
import json
import re
from pathlib import Path
import secrets
import sqlite3
import subprocess
import sys
from tempfile import TemporaryDirectory
import time
from migrate import build, collect

def migration_fixture():
    with TemporaryDirectory() as temp:
        root = Path(temp)
        (root / 'livetv').mkdir()
        (root / 'livetv/timers.json').write_text(json.dumps([{
            'RecordingPath':'/media/sample.ts', 'StartDate':'2026-01-01T23:30:00.0000000Z', 'Status':'Completed'
        }]))
        with sqlite3.connect(root / 'jellyfin.db') as catalog:
            catalog.execute('CREATE TABLE BaseItems(Id TEXT, Path TEXT, DateCreated TEXT)')
            catalog.execute('INSERT INTO BaseItems VALUES(?,?,?)',
                            ('AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA','%AppDataPath%/sample.ts','2026-01-02 00:00:00'))
        catalog.close()
        (root / 'sample.ts').write_bytes(b'test')
        decode = dict(path='/old/sample.ts', size=4, duration_s=30, damage_map=[[7,3,1,0,0]],
                      video_damaged_seconds=1, minutes=1, minutes_damaged=1, audio_checked=True)
        deleted = dict(decode, path='/old/gone.ts')
        (root / 'dvr_results.jsonl').write_text(json.dumps(decode)+'\n'+json.dumps(deleted))
        (root / 'dvr_raw.jsonl').write_text(json.dumps(dict(path=decode['path'], bytes=4, packets=20, duration_s=30)))
        rows = collect(root, root, Path('/old'), root, Path('/media'), {(deleted['path'],4)}, Path('/media'))
        assert len(rows) == 1
        with sqlite3.connect(root / 'jellyfin.db') as catalog:
            catalog.execute('INSERT INTO BaseItems VALUES(?,?,?)', ('b'*32, '/media/sample.ts', '2026-01-02'))
        catalog.close()
        try:
            collect(root, root, Path('/old'), root, Path('/media'), {(deleted['path'],4)}, Path('/media'))
        except ValueError as error:
            assert 'Unmatched items' in str(error)
        else:
            raise AssertionError('Imported a path with two library identities')
        output = root / 'reports.db'
        build(output, rows)
        payload = output.read_bytes()
        with sqlite3.connect(output) as test:
            test.execute('PRAGMA foreign_keys=ON')
            test.execute('DELETE FROM recordings')
            for table in ['damage','scans']:
                assert test.execute('SELECT count(*) FROM '+table).fetchone()[0] == 0
        test.close()
        return payload

def run(*args):
    return subprocess.check_output(['docker', *args], text=True).strip()

container = run('run','-d','--rm','--network','none',
                '-v',f'{Path(sys.argv[2]).resolve()}:/package:ro',
                '--tmpfs','/cache','--tmpfs','/config/data',
                '--entrypoint','/bin/sh',sys.argv[1],'-c',
                'mkdir -p /config/plugins/RecordingHealth && cp /package/*.dll /config/plugins/RecordingHealth/ && exec /jellyfin/jellyfin')
def execute(*args):
    return run('exec',container,*args)

token = ''
def api(route, payload=None, code=False, method=None):
    headers = 'MediaBrowser Client="HealthTest", Device="Test", DeviceId="local", Version="1"'
    if token:
        headers += f', Token="{token}"'
    opts = ['-o','/dev/null','-w','%{http_code}'] if code else ['-f']
    if payload is not None:
        opts.extend(['-H','Content-Type: application/json','-d',json.dumps(payload)])
    if method:
        opts.extend(['-X',method])
    return execute('curl','-s','--max-time','120' if route.startswith('Library/') else '5',
                   '-H','Authorization: '+headers,*opts,'http://127.0.0.1:8096/'+route)

try:
    for attempt in range(45):
        try:
            if api('Startup/Configuration', code=True)=='200':
                break
        except subprocess.CalledProcessError:
            pass
        time.sleep(1)
    else:
        raise RuntimeError('Jellyfin failed to start')
    password = secrets.token_urlsafe(18)
    api('Startup/Configuration',dict(UICulture='en-US',MetadataCountryCode='US',PreferredMetadataLanguage='en'))
    api('Startup/User')
    api('Startup/User',dict(Name='tester',Password=password))
    api('Startup/Complete',{})
    assert api('Startup/User', code=True) in ('401', '403')
    assert json.loads(api('System/Info/Public'))['Version'].startswith('12.4.')
    assert 'ffmpeg version 8.1' in execute('/usr/lib/jellyfin-ffmpeg/ffmpeg', '-version')
    for path in ['Reports', 'Tuners']:
        assert api('RecordingHealth/'+path,code=True) in ('401','403')
    token=json.loads(api('Users/AuthenticateByName',dict(Username='tester',Pw=password)))['AccessToken']
    assert 'RecordingHealthPage' in api('web/ConfigurationPage?name=RecordingHealth')
    assert api('RecordingHealth/Reports',code=True)=='204'
    execute('mkdir','-p','/config/data/recording-health')
    # The collector creates an empty v5 database on startup.
    assert json.loads(api('RecordingHealth/Captures'))==[]
    execute('sh','-c','rm -f /config/data/recording-health/reports.db*')
    subprocess.run(['docker','exec','-i',container,'sh','-c','cat > /config/data/recording-health/reports.db'],
                   input=migration_fixture(),check=True)
    report=json.loads(api('RecordingHealth/Reports'))
    assert report['damage_map']==[[7,3,1,0,0]]
    assert report['path']=='/media/sample.ts' and report['item_id']=='a'*32
    assert report['recorded_at']=='2026-01-01T23:30:00+00:00' and report['date_source']=='timer'
    assert json.loads(api('RecordingHealth/Reports?packets=true'))['packets']==20
    assert json.loads(api('RecordingHealth/Tuners'))==[]
    # Reading upgrades the migrated v1 database in place; then exercise the capture endpoints.
    assert json.loads(api('RecordingHealth/Captures'))==[]
    # A finished DVR recording, linked to a library item but not analyzed yet: damaged mid-file.
    # Alone in its show folder in a mixed library: Jellyfin 12 treats the folder as one item.
    media = '/config/data/rh/New Show/New Show 2026_01_02_00_00_00.ts'
    execute('mkdir','-p','/config/data/rh/New Show','/config/data/rh/Another Show')
    execute('/usr/lib/jellyfin-ffmpeg/ffmpeg','-v','error','-f','lavfi','-i','testsrc2=size=720x480:rate=30000/1001',
            '-f','lavfi','-i','sine=frequency=440','-t','30','-c:v','mpeg2video','-b:v','6M','-g','15',
            '-c:a','ac3','-f','mpegts',media)
    size = int(execute('stat','-c','%s',media))
    execute('sh','-c','dd if=/dev/urandom of="$1" bs=1000 seek=$(($2/2000)) count=40 conv=notrunc 2>/dev/null','x',media,str(size))
    with TemporaryDirectory() as temp:
        copy = Path(temp) / 'reports.db'
        copy.write_bytes(subprocess.check_output(['docker','exec',container,'sh','-c',
            'cd /config/data/recording-health && cat reports.db']))
        with sqlite3.connect(copy) as db:
            assert db.execute('PRAGMA user_version').fetchone()==(5,)
            db.execute("PRAGMA journal_mode=DELETE")
            db.execute("INSERT INTO captures(capture_id,timer_id,path,title,channel,started_at,ended_at,status,tuner) "
                       "VALUES(4,'t','/media/sample.ts','Sample','3.1','2026-01-01T23:30:00+00:00','2026-01-01T23:30:10+00:00','completed','tuner0')")
            db.executemany('INSERT INTO samples VALUES(4,?,?,?,?,?,?,?)',
                           [(0,100,91,100,3.5e6,0,'tuner0'),(1,100,60,62,3.5e6,0,'tuner0'),(2,None,None,None,None,2,None)])
            db.execute("INSERT INTO transport VALUES(4,'complete',1,1000,5,1,2,0,0,102.5,10,1,'2026-01-01T23:30:10+00:00')")
            db.execute('INSERT INTO transport_seconds VALUES(4,1,1,2,0)')
            db.execute('INSERT INTO transport_gaps VALUES(4,3,102.5)')
            # Finished just now and not linked yet: the monitor must find its library item itself.
            ended = time.strftime('%Y-%m-%dT%H:%M:%S+00:00', time.gmtime())
            db.execute("INSERT INTO captures(capture_id,timer_id,path,title,channel,started_at,ended_at,status) "
                       "VALUES(5,'u',?,'New','8.3',?,?,'completed')", (media, ended, ended))
        db.close()
        execute('sh','-c','rm -f /config/data/recording-health/reports.db*')
        subprocess.run(['docker','exec','-i',container,'sh','-c','cat > /config/data/recording-health/reports.db'],
                       input=copy.read_bytes(),check=True)
    capture, = [c for c in json.loads(api('RecordingHealth/Captures')) if c['capture_id']==4]
    assert capture['seconds']==10 and capture['samples']==3 and capture['coverage']==0.2
    assert capture['min_symbol']==62 and capture['symbol_dips']==1 and capture['status']=='completed'
    assert json.loads(api('RecordingHealth/Captures/4/Samples'))[1]==[1,100,60,62,3.5e6,0]
    assert capture['transport']=={'state':'complete','tei':1,'continuity':2,'sync_losses':0,'gap_seconds':102.5,'position':10.0,'live':True}
    assert json.loads(api('RecordingHealth/Captures/4/Transport'))=={'seconds':[[1,1,2,0]],'gaps':[[3,102.5]]}
    # Put the recording in a real library so Jellyfin assigns it an item id.
    api('Library/VirtualFolders?name=Recordings&refreshLibrary=true',
        dict(LibraryOptions=dict(PathInfos=[dict(Path='/config/data/rh')])))
    # The monitor links it, scans packets and queues a full decode on its own.
    for attempt in range(90):
        decoded = [json.loads(l) for l in api('RecordingHealth/Reports').splitlines()]
        new = [r for r in decoded if r['path'] == media]
        if new: break
        time.sleep(5)
    else:
        raise RuntimeError('No automatic analysis: ' + api('RecordingHealth/Captures'))
    new, = new
    assert new['analyzer'] == 'plugin-decode-1' and new['video_damaged_seconds'] > 0 and new['audio_checked'], new
    assert any(12 <= row[0] <= 18 for row in new['damage_map']) and new['date_source'] == 'dvr'
    queued, = [c for c in json.loads(api('RecordingHealth/Captures')) if c['capture_id']==5]
    assert queued['analysis'] == 'done' and queued['transport']['state'] == 'complete', queued
    assert re.fullmatch('[0-9a-f]{32}', queued['item_id']) and new['item_id'] == queued['item_id']
    # Deleting through Jellyfin removes the file and every trace of the report.
    assert api('Items/' + queued['item_id'], payload=None, code=True, method='DELETE') == '204'
    for attempt in range(30):
        if not [c for c in json.loads(api('RecordingHealth/Captures')) if c['capture_id']==5]: break
        time.sleep(1)
    else:
        raise RuntimeError('Report survived deletion')
    assert media not in api('RecordingHealth/Reports')
    assert execute('sh','-c','test -e "$1" && echo present || echo gone','x',media) == 'gone'
    # Deleting it took the whole folder along; the report must not outlive it.
    assert execute('sh','-c','test -e "$1" && echo present || echo gone','x',str(Path(media).parent)) == 'gone'
    api('Users/New',dict(Name='viewer',Password=password))
    token=json.loads(api('Users/AuthenticateByName',dict(Username='viewer',Pw=password)))['AccessToken']
    for path in ['Reports','Tuners','Captures','Captures/4/Samples','Captures/4/Transport']:
        assert api('RecordingHealth/'+path,code=True)=='403'
    print('Jellyfin admin page, archive, tuner endpoint and authorization passed')
except Exception:
    print(run('logs','--tail','14',container))
    raise
finally:
    run('rm','-f',container)
