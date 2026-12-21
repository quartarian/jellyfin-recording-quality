"""Smoke-test the package in a disposable, offline Jellyfin Docker container."""
import json
import secrets
import subprocess
import sys
import time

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
    execute('sh','-c','echo fixture > /config/data/recording-health/dvr_results.jsonl')
    assert api('RecordingHealth/Reports')=='fixture'
    assert api('RecordingHealth/Reports?packets=true',code=True)=='204'
    execute('sh','-c','echo transport > /config/data/recording-health/dvr_raw.jsonl')
    assert api('RecordingHealth/Reports?packets=true')=='transport'
    assert json.loads(api('RecordingHealth/Tuners'))==[]
    api('Users/New',dict(Name='viewer',Password=password))
    token=json.loads(api('Users/AuthenticateByName',dict(Username='viewer',Pw=password)))['AccessToken']
    for path in ['Reports','Tuners']:
        assert api('RecordingHealth/'+path,code=True)=='403'
    print('Jellyfin admin page, archive, tuner endpoint and authorization passed')
except Exception:
    print(run('logs','--tail','14',container))
    raise
finally:
    run('rm','-f',container)
