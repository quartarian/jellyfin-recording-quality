"""Smoke-test the package in a disposable, offline Jellyfin Docker container."""
import json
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
            catalog.execute('INSERT INTO BaseItems VALUES(?,?,?)', ('a'*32,'/media/sample.ts','2026-01-02 00:00:00'))
        catalog.close()
        (root / 'sample.ts').write_bytes(b'test')
        decode = dict(path='/old/sample.ts', size=4, duration_s=30, damage_map=[[7,3,1,0,0]],
                      video_damaged_seconds=1, minutes=1, minutes_damaged=1, audio_checked=True)
        deleted = dict(decode, path='/old/gone.ts')
        (root / 'dvr_results.jsonl').write_text(json.dumps(decode)+'\n'+json.dumps(deleted))
        (root / 'dvr_raw.jsonl').write_text(json.dumps(dict(path=decode['path'], bytes=4, packets=20, duration_s=30)))
        rows = collect(root, root, Path('/old'), root, Path('/media'), {(deleted['path'],4)})
        assert len(rows) == 1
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
                '-v',f'{sys.argv[2]}:/package:ro',
                '--tmpfs','/cache','--tmpfs','/config/data',
                '--entrypoint','/bin/sh',sys.argv[1],'-c',
                'mkdir -p /config/plugins/RecordingHealth && cp /package/*.dll /config/plugins/RecordingHealth/ && exec /jellyfin/jellyfin')
def execute(*args):
    return run('exec',container,*args)

token = ''
def api(route, payload=None, code=False):
    headers = f'MediaBrowser Client="HealthTest", Device="Test", DeviceId="local", Version="1", Token="{token}"'
    opts = ['-o','/dev/null','-w','%{http_code}'] if code else ['-f']
    if payload is not None:
        opts.extend(['-H','Content-Type: application/json','-d',json.dumps(payload)])
    return execute('curl','-s','--max-time','5','-H','Authorization: '+headers,*opts,'http://127.0.0.1:8096/'+route)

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
    for path in ['Reports', 'Tuners']:
        assert api('RecordingHealth/'+path,code=True) in ('401','403')
    token=json.loads(api('Users/AuthenticateByName',dict(Username='tester',Pw=password)))['AccessToken']
    assert 'RecordingHealthPage' in api('web/ConfigurationPage?name=RecordingHealth')
    assert api('RecordingHealth/Reports',code=True)=='204'
    execute('mkdir','-p','/config/data/recording-health')
    # The collector creates an empty v2 database on startup.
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
    with TemporaryDirectory() as temp:
        copy = Path(temp) / 'reports.db'
        copy.write_bytes(subprocess.check_output(['docker','exec',container,'sh','-c',
            'cd /config/data/recording-health && cat reports.db']))
        with sqlite3.connect(copy) as db:
            assert db.execute('PRAGMA user_version').fetchone()==(3,)
            db.execute("PRAGMA journal_mode=DELETE")
            db.execute("INSERT INTO captures(capture_id,timer_id,path,title,channel,started_at,ended_at,status,tuner) "
                       "VALUES(4,'t','/media/sample.ts','Sample','3.1','2026-01-01T23:30:00+00:00','2026-01-01T23:30:10+00:00','completed','tuner0')")
            db.executemany('INSERT INTO samples VALUES(4,?,?,?,?,?,?,?)',
                           [(0,100,91,100,3.5e6,0,'tuner0'),(1,100,60,62,3.5e6,0,'tuner0'),(2,None,None,None,None,2,None)])
            db.execute("INSERT INTO transport VALUES(4,'complete',1,1000,5,1,2,0,0,102.5,10,1,'2026-01-01T23:30:10+00:00')")
            db.execute('INSERT INTO transport_seconds VALUES(4,1,1,2,0)')
            db.execute('INSERT INTO transport_gaps VALUES(4,3,102.5)')
        db.close()
        execute('sh','-c','rm -f /config/data/recording-health/reports.db*')
        subprocess.run(['docker','exec','-i',container,'sh','-c','cat > /config/data/recording-health/reports.db'],
                       input=copy.read_bytes(),check=True)
    capture, = json.loads(api('RecordingHealth/Captures'))
    assert capture['seconds']==10 and capture['samples']==3 and capture['coverage']==0.2
    assert capture['min_symbol']==62 and capture['symbol_dips']==1 and capture['status']=='completed'
    assert json.loads(api('RecordingHealth/Captures/4/Samples'))[1]==[1,100,60,62,3.5e6,0]
    assert capture['transport']=={'state':'complete','tei':1,'continuity':2,'sync_losses':0,'gap_seconds':102.5,'position':10.0,'live':True}
    assert json.loads(api('RecordingHealth/Captures/4/Transport'))=={'seconds':[[1,1,2,0]],'gaps':[[3,102.5]]}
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
