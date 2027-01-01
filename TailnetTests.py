"""Checks src/gateway.py. No root access, nftables, or network calls."""
import json, re, runpy, struct, subprocess, tempfile
from contextlib import nullcontext
from copy import deepcopy
from pathlib import Path
from unittest.mock import patch

gw = runpy.run_path('src/gateway.py')
space = gw['validate'].__globals__
Refused = gw['Refused']


def net(ident, name, **extra):
    return {'id': ident, 'name': name, 'tailnet': {'name': name + '.example', 'suffix': ''}, 'subnets': [], 'peers': [], **extra}


CFG = {'uplink': 'uplink', 'transit': 'transit', 'gate': '172.30.77.2', 'host': '172.30.77.1', 'hostname': 'dualnet-gateway',
       'tailnets': [net('t1', 'Work'), net('t2', 'Home'), net('t3', 'Lab')]}
BLANK = {'subnets': [], 'peers': []}


def peer(ip, tcp=(22,), udp=(), ident='nABC'):
    return {'id': ident, 'ip': ip, 'tcp': list(tcp), 'udp': list(udp)}


def approve(**changes):
    return gw['validate'](CFG, {**{t['id']: BLANK for t in CFG['tailnets']}, **changes})


def refused(call, *args, **kw):
    try:
        call(*args, **kw)
    except Refused:
        return
    raise AssertionError('Accepted: %r %r' % (args, kw))


# Approvals: valid maps pass, and each address has one owner across all tailnets.
good = approve(t1={'subnets': ['10.1.0.0/16', '192.168.2.0/24'], 'peers': [peer('100.94.1.2', [443, 22, 22], [53])]},
               t2={'subnets': ['10.2.0.0/16'], 'peers': [peer('100.94.1.3')]})
assert good['t1']['peers'][0]['tcp'] == [22, 443] and good['t3'] == BLANK
for bad in ('8.8.8.0/24', '0.0.0.0/0', '10.0.1.0/16', '172.30.77.0/24', '172.16.0.0/12', '100.64.0.0/10', '10.0.0.0/8;x', 'fd00::/64', 7):
    refused(approve, t1={'subnets': [bad], 'peers': []})
for bad in (peer('100.100.100.100'), peer('10.1.1.1'), peer('100.94.1.2', []), peer('100.94.1.2', [0]), peer('100.94.1.2', [True]),
            peer('100.94.1.2', ['22']), peer('100.94.1.2', range(1, 40)), peer('100.94.1.2', ident='a b'), {'ip': '100.94.1.2'}):
    refused(approve, t1={'subnets': [], 'peers': [bad]})
refused(approve, t1={'subnets': ['10.1.0.0/16'], 'peers': []}, t2={'subnets': ['10.1.5.0/24'], 'peers': []})
refused(approve, t1={'subnets': ['10.0.0.0/8', '10.200.0.0/16'], 'peers': []})
# A wide range still conflicts after an unrelated smaller one in between.
refused(approve, t1={'subnets': ['10.0.0.0/8'], 'peers': []}, t2={'subnets': ['10.1.0.0/16'], 'peers': []}, t3={'subnets': ['10.9.0.0/16'], 'peers': []})
refused(approve, t1={'subnets': [], 'peers': [peer('100.94.1.2')]}, t2={'subnets': [], 'peers': [peer('100.94.1.2')]})
refused(gw['validate'], CFG, {'t1': BLANK})
refused(approve, t9=BLANK)
print('Approvals and ownership passed.')

# Only usable approvals become active.
work = net('t1', 'Work', subnets=['10.1.0.0/16', '10.5.0.0/16'], peers=[peer('100.94.1.2'), peer('100.94.1.9', ident='gone')])
up = {'BackendState': 'Running', 'CurrentTailnet': {'Name': 'Work.example'}, 'Peer': {'k': {'ID': 'nABC', 'TailscaleIPs': ['100.94.1.2', 'fd7a::1']}}}
active, idle = gw['decide'](work, up, {'10.1.0.0/16', '100.100.100.100'})
assert active['subnets'] == ['10.1.0.0/16'] and [p['ip'] for p in active['peers']] == ['100.94.1.2']
assert idle == {'10.5.0.0/16': 'not-advertised', '100.94.1.9': 'device-missing'}
for change, why in (({'BackendState': 'Stopped'}, 'disconnected'), ({'BackendState': 'Unavailable'}, 'disconnected'),
                    ({'CurrentTailnet': {'Name': 'Other.example'}}, 'different-account'), ({'CurrentTailnet': None}, 'different-account')):
    a, i = gw['decide'](work, {**up, **change}, {'10.1.0.0/16'})
    assert a == BLANK and set(i.values()) == {why} and len(i) == 4
# A device address that now belongs to another device is not reused.
moved = deepcopy(up)
moved['Peer']['k']['ID'] = 'other'
assert gw['decide'](work, moved, set())[0]['peers'] == []
print('Identity and availability passed.')

# Firewall: default drop, per-tailnet sets, expiring approvals, no cross-tailnet path.
rules = gw['host_rules'](CFG, {'t1': active, 't2': BLANK, 't3': BLANK})
assert rules.count('policy drop') == 2 and 'set t1_nets' in rules and '10.1.0.0/16 timeout 2m' in rules
assert '100.94.1.2 . 22 timeout 2m' in rules and '100.94.1.9' not in rules and '10.5.0.0' not in rules
assert rules.index('delete table inet dualnet') < rules.index('policy drop')
forward = rules[rules.index('chain forward'):rules.index('chain input')]
assert 'iifname "transit" oifname "uplink"' not in forward
for a in '123':
    for b in '123':
        assert 'iifname "dn%sh" oifname "dn%sh"' % (a, b) not in forward
assert forward.count('accept') == 21 and len(re.findall('iifname "transit".*ip saddr 172.30.77.1 ', forward)) == 12
inside = gw['namespace_rules'](CFG, 't2')
assert 'policy drop' in inside and 'uplink' not in inside and inside.count(' accept') == 2
links = [gw['link'](t['id']) for t in CFG['tailnets']]
assert len({x[0] for x in links}) == 3 and all(x[0].subnet_of(gw['LINKS']) for x in [gw['link']('t8'), *links])
assert 'iifname "transit" ip saddr 172.30.77.1 udp dport 53 accept' in rules and rules.count('dport 53') == 1
print('Firewall passed.')

# Device names: only allowed devices answer, and only below the tailnet's own Tailscale domain.
named = {'BackendState': 'Running', 'CurrentTailnet': {'Name': 'Work.example', 'MagicDNSSuffix': 'tail12.ts.net'}, 'Peer': {
    'a': {'ID': 'nABC', 'DNSName': 'NAS.tail12.ts.net.', 'TailscaleIPs': ['100.94.1.2', 'fd7a::1']},
    'b': {'ID': 'other', 'DNSName': 'laptop.tail12.ts.net.', 'TailscaleIPs': ['100.94.1.3']},
    'c': {'ID': 'shared', 'DNSName': 'pc.tail99.ts.net.', 'TailscaleIPs': ['100.94.1.4']}}}
usable = {'subnets': [], 'peers': [peer('100.94.1.2'), peer('100.94.1.4', ident='shared')]}
assert gw['dns_suffix'](work, named) == 'tail12.ts.net'
assert gw['device_names'](work, named, usable) == {'nas.tail12.ts.net': '100.94.1.2'}
for other in ('com', 'ts.net', 'example.com', 'x.ts.net.evil.com', 'a b.ts.net', ''):
    assert gw['dns_suffix'](work, {'CurrentTailnet': {'Name': 'Work.example', 'MagicDNSSuffix': other}}) == '', other
# Another account never takes over the name, and a disconnected network keeps its own.
home_ = {**net('t2', 'Home'), 'tailnet': {'name': 'Home.example', 'suffix': 'tail34.ts.net'}}
assert gw['dns_suffix'](home_, named) == gw['dns_suffix'](home_, {'BackendState': 'Stopped'}) == 'tail34.ts.net'


def question(name, kind=1, flags=0x0100, count=1, group=1):
    labels = b''.join(bytes([len(x)]) + x.encode() for x in name.split('.') if x)
    return struct.pack('>HHHHHH', 77, flags, count, 0, 0, 0) + labels + b'\0' + struct.pack('>HH', kind, group)


zones = {'tail12.ts.net': {'nas.tail12.ts.net': '100.94.1.2'}, 'tail34.ts.net': {}}
code = lambda data: gw['dns_reply'](data, zones)[3] & 15
full = gw['dns_reply'](question('Nas.Tail12.ts.net'), zones)
assert full[:2] == b'\0M' and full[2] & 0x84 == 0x84 and full[3] == 0x80 and full[-4:] == bytes([100, 94, 1, 2])
assert struct.unpack('>HHHH', full[4:12]) == (1, 1, 0, 0) and len(full) == len(question('nas.tail12.ts.net')) + 16
empty_ = gw['dns_reply'](question('nas.tail12.ts.net', 28), zones)
assert empty_[3] & 15 == 0 and empty_[6:8] == b'\0\0'
assert code(question('laptop.tail12.ts.net')) == 3 and code(question('nas.tail34.ts.net')) == 3 and code(question('tail12.ts.net')) == 0
for name in ('example.com', 'eviltail12.ts.net', 'ts.net', ''):
    assert code(question(name)) == 5, name
assert code(question('nas.tail12.ts.net', flags=0x2800)) == 4 and code(question('nas.tail12.ts.net', count=2)) == 1
assert gw['dns_reply'](question('nas.tail12.ts.net', flags=0x8180), zones) is None
whole = question('nas.tail12.ts.net')
for end in range(len(whole)):           # Cut off anywhere, it is ignored or refused.
    answer = gw['dns_reply'](whole[:end], zones)
    assert answer is None if end < 12 else answer[3] & 15 == 1
assert code(whole[:12] + b'\xc0\x0c' + whole[-4:]) == 1
print('Device names passed.')

# Automatic updates: once a night, or after three days on a PC that is never on at night.
DAY = 86400
plan = {**CFG, 'updates': {'hour': 7, 'since': 100 * DAY + 12 * 3600}}
due = lambda past, now: gw['update_due'](plan, past, now)
night = 101 * DAY + 7 * 3600
assert not gw['update_due'](CFG, {}, night) and not due({}, 100 * DAY + 13 * 3600)
assert due({}, night) and due({}, night + 3 * 3600) and not due({}, night - 1) and not due({}, night + 4 * 3600)
assert not due({'tried': night, 'done': night + 300}, night + 3 * 3600) and due({'tried': night, 'done': night + 300}, night + DAY)
assert not due({'tried': night}, night + 1800) and due({'tried': night}, night + 3700)
assert due({}, 103 * DAY + 13 * 3600)
late = {**CFG, 'updates': {'hour': 22, 'since': 0}}
assert gw['at_night'](late, DAY + 3600) and not gw['at_night'](late, DAY + 2 * 3600)
with tempfile.TemporaryDirectory() as folder:
    log, calls = Path(folder, 'updates.json'), []
    now_, kernel = [night], [None]

    def apt(*args, **kw):
        calls.append(args)
        return '1.90.2\n  tailscale commit: x\n' if 'version' in args else ''
    def old_daemon(t):
        return {'Version': '1.88.0-tabc' if t['id'] == 't1' else '1.90.2-tabc'}, set()
    stub = {'run': apt, 'UPDATES': log, 'load': lambda: plan, 'locked': nullcontext, 'read_tailnet': old_daemon,
            'newer_kernel': lambda: kernel[0]}
    with patch.dict(space, stub), patch('time.time', lambda: now_[0]), patch('builtins.print'):
        assert gw['upgrade'](True) == 0
        text = [' '.join(c) for c in calls]
        assert ' update' in text[0] and '--with-new-pkgs upgrade' in text[1] and not any('reboot' in x for x in text)
        assert [x for x in text if 'restart' in x] == ['/usr/bin/systemctl restart dualnet-tailscaled@t1.service']
        assert json.loads(log.read_text()) == {'tried': night, 'done': night, 'failed': False}
        # A new kernel restarts the VM once, never by day and never for someone who is waiting.
        kernel[0] = 'vmlinuz-9'
        reboots = lambda: sum('reboot' in c for c in calls)
        gw['upgrade'](False); assert reboots() == 0
        now_[0] = night + 8 * 3600; gw['upgrade'](True); assert reboots() == 0
        now_[0] = night + DAY; gw['upgrade'](True); assert reboots() == 1
        gw['upgrade'](True); assert reboots() == 1
        before = json.loads(log.read_text())['done']
        now_[0] += DAY

        def offline(*args, **kw):
            raise subprocess.CalledProcessError(100, args)
        with patch.dict(space, run=offline):
            assert gw['upgrade'](True) == 1
        assert json.loads(log.read_text())['failed'] and json.loads(log.read_text())['done'] == before
print('Automatic updates passed.')


class Recorder:
    """Stands in for run() and remembers commands."""
    def __init__(self, **answers):
        self.calls, self.answers = [], answers

    def __call__(self, *args, data=None, timeout=0, check=True):
        self.calls.append(args)
        line = ' '.join(args)
        return next((v for k, v in self.answers.items() if k.replace('_', ' ') in line), '')


# Routes: stale ones go, changed owners move, unchanged ones are left alone.
table = [{'dst': 'default', 'type': 'unreachable'}, {'dst': '10.1.0.0/16', 'dev': 'dn1h', 'gateway': '198.18.77.6'},
         {'dst': '100.94.1.2', 'dev': 'dn2h', 'gateway': '198.18.77.10'}, {'dst': '10.9.0.0/16', 'dev': 'dn1h', 'gateway': '198.18.77.6'}]
fake = Recorder(route_show=json.dumps(table), rule='77: from all iif transit lookup 77')
with patch.dict(space, run=fake):
    gw['apply_routes'](CFG, {'t1': active, 't2': BLANK, 't3': BLANK})
lines = [' '.join(c[2:]) for c in fake.calls]
assert 'route del 10.9.0.0/16 table 77' in lines and 'route replace unreachable default table 77' in lines
assert 'route replace 100.94.1.2 via 198.18.77.6 dev dn1h table 77' in lines
assert not any('replace 10.1.0.0/16' in x or 'rule add' in x for x in lines)
# Forwarding is enabled only after the firewall is in place.
fake = Recorder(route_show='[]')
with patch.dict(space, run=fake):
    gw['enforce'](CFG, {})
assert 'nft' in fake.calls[0][0] and 'ip_forward=1' in fake.calls[-1][-1] and any('add' in c and 'rule' in c for c in fake.calls)
print('Routes passed.')

# A dead connection is dropped soon, in new namespaces and in those that an older version made.
fake = Recorder()
with patch.dict(space, run=fake, resolvers=lambda cfg: None):
    gw['namespace_up'](CFG, 't1')
assert fake.calls[-1] == ('/usr/sbin/ip', 'netns', 'exec', 't1', '/usr/sbin/sysctl', '-qw', 'net.ipv4.tcp_retries2=6')
class Stop(Exception):
    pass
def stop(_):
    raise Stop
started = []
with patch.dict(space, give_up_sooner=started.append, load=lambda: CFG, answer_names=lambda: None, tick=lambda: None,
                auto_update=lambda: None), patch.object(gw['Uplink'], 'check', lambda self, n: False), \
        patch('time.sleep', stop):
    try:
        gw['serve']()
    except Stop:
        pass
assert started == [t['id'] for t in CFG['tailnets']]
print('Reconnecting passed.')

# A tailnet that was never signed in has no route table, but still reports its state.
def unsigned(*args, check=True, **kw):
    if 'route' in args and check:
        raise subprocess.CalledProcessError(2, args)
    return '' if 'route' in args else '{"BackendState": "NeedsLogin"}'
with patch.dict(space, run=unsigned):
    assert gw['read_tailnet'](CFG['tailnets'][0]) == ({'BackendState': 'NeedsLogin'}, set())

# Uplink repair: needs two misses, then waits before trying again.
now = [1000]
up_check = gw['Uplink'](lambda: now[0])
answers = iter([True, False, True, False, False, False, False, False])
fake = Recorder()
with patch.dict(space, run=fake), patch.object(gw['Uplink'], 'seen', lambda self, n: next(answers)), patch('builtins.print'):
    results = [up_check.check('uplink') for _ in range(7)]
    now[0] += 60
    results.append(up_check.check('uplink'))
assert results == [False, False, False, False, True, False, False, True]
assert [c[0] for c in fake.calls] == ['/usr/bin/networkctl'] * 2
print('Uplink repair passed.')

# Requests: a fixed list of operations, and bad input never reaches a command.
saved = []
fake = Recorder()
stubs = {'run': fake, 'load': lambda: deepcopy(CFG), 'save': saved.append, 'locked': nullcontext,
         'sync': lambda cfg: ({}, {t['id']: (BLANK, {}) for t in cfg['tailnets']})}
ask = lambda value: gw['request'](value if isinstance(value, bytes) else json.dumps(value).encode())
with patch.dict(space, stubs):
    for bad in (b'', b'{', b'[]', b'\xff', b'"status"', b'x' * 70000, {'op': 'shell'}, {'op': ['status']}, {'op': '__class__'},
                {'op': 'up', 'id': 't9'}, {'op': 'up', 'id': 't1; reboot'}, {'op': 'up', 'id': ['t1']}, {'op': 'add', 'name': 'a\nb'},
                {'op': 'add', 'name': 'work'}, {'op': 'add'}, {'op': 'rename', 'id': 't1', 'name': 'HOME'},
                {'op': 'remove', 'id': 't1'}, {'op': 'remove', 'id': 't1', 'confirm': 'Home'}, {'op': 'policy', 'networks': {}}):
        answer = ask(bad)
        assert answer['ok'] is False and answer['error'], bad
    assert not fake.calls and not saved
    assert ask(b'\xef\xbb\xbf{"op":"down","id":"t2"}\r\n') == {'ok': True, 'id': 't2'}
    assert fake.calls == [('/usr/bin/tailscale', '--socket=/run/dualnet-t2/s', 'down')]
    fake.calls.clear()
    with patch.dict(space, sync=lambda cfg: ({'t1': ({'BackendState': 'Running'}, set())}, {})):
        assert ask({'op': 'up', 'id': 't1'}) == {'ok': True, 'id': 't1', 'connected': True}
    assert fake.calls[-1] == ('/usr/bin/tailscale', '--socket=/run/dualnet-t1/s', 'up')
    assert ask({'op': 'rename', 'id': 't1', 'name': 'Office'})['ok'] and saved[-1]['tailnets'][0]['name'] == 'Office'
    assert ask({'op': 'add', 'name': 'Fourth'}) == {'ok': True, 'id': 't4'}
    with patch.dict(space, MAX_TAILNETS=3):
        assert not ask({'op': 'add', 'name': 'Fifth'})['ok']
    with patch('shutil.rmtree') as erase:
        assert ask({'op': 'remove', 'id': 't1', 'confirm': 'Work'})['signedOut']
        assert {c.args[0].as_posix() for c in erase.call_args_list} == {'/var/lib/dualnet/t1', '/etc/netns/t1'}
    # Signing out happens with this PC's access withdrawn and the tailnet's internet path still open.
    order = []
    def track(*args, **kw):
        if 'logout' in args or 'disable' in args:
            order.append(args[-1] if 'logout' in args else 'stop')
        return ''
    def watch(cfg):
        first = next((t for t in cfg['tailnets'] if t['id'] == 't1'), None)
        path = 'iifname "dn1h" oifname "%s"' % cfg['uplink'] in gw['host_rules'](cfg, {})
        order.append((path, bool(first and (first['subnets'] or first['peers'] or first.get('main')))))
        return {}, {}
    with patch.dict(space, run=track, sync=watch), patch('shutil.rmtree'):
        assert ask({'op': 'remove', 'id': 't1', 'confirm': 'Work'})['signedOut']
    assert order == [(True, False), 'logout', (False, False), 'stop'], order
    wanted = {**{t['id']: BLANK for t in CFG['tailnets']}, 't1': {'subnets': ['10.1.0.0/16'], 'peers': []}}
    assert ask({'op': 'policy', 'networks': wanted})['ok'] and saved[-1]['tailnets'][0]['subnets'] == ['10.1.0.0/16']

    for bad in ({}, {'on': 1, 'hour': 3}, {'on': True}, {'on': True, 'hour': 24}, {'on': True, 'hour': True}, {'on': True, 'hour': '3; id'}):
        assert not ask({'op': 'updates', **bad})['ok'], bad
    assert ask({'op': 'updates', 'on': True, 'hour': 7})['autoUpdate'] and saved[-1]['updates']['hour'] == 7
    assert ask({'op': 'updates', 'on': False}) == {'ok': True, 'autoUpdate': False} and 'updates' not in saved[-1]

    def broken(*args, **kw):
        raise subprocess.CalledProcessError(1, args, stderr='secret detail')
    with patch.dict(space, run=broken), patch('builtins.print'):
        answer = ask({'op': 'down', 'id': 't1'})
    assert not answer['ok'] and 'secret' not in answer['error']
assert gw['login_url']({'AuthURL': 'https://login.tailscale.com/a/abc123'}) and not gw['login_url']({'AuthURL': 'file:///x'})
for bad in (('172.30.77.1', 'dualnet'), ('8.8.8.10', 'dualnet'), ('172.30.77.2', 'bad name')):
    refused(gw['install'], 'uplink', 'transit', *bad, 'ssh-ed25519 ' + 'A' * 68)
refused(gw['install'], 'uplink', 'transit', '172.30.77.2', 'dualnet', 'ssh-rsa AAAA')
print('Requests passed.')

# The single-network desktop's commands act on the network that holds the main subnet.
one = {**deepcopy(CFG), 'tailnets': [net('t1', 'Work'), net('t2', 'Home', main='192.168.50.0/24', subnets=['192.168.50.0/24'])]}
home = {'BackendState': 'Running', 'Self': {'TailscaleIPs': ['100.70.0.1']}}
offered = {'192.168.50.0/24', '10.60.0.0/24', '10.61.0.0/24', '100.100.100.100'}
saved, fake, reads = [], Recorder(), []
stubs.update(run=fake, load=lambda: deepcopy(one), save=saved.append, read_tailnet=lambda t: (home, offered))


def old(command, data=b''):
    return gw['old_request'](command, lambda: reads.append(command) or data)


with patch.dict(space, stubs):
    for bad in ('shell', 'inventory; id', 'policy x', '__class__'):
        assert not old(bad)[0]
    assert json.loads(old('inventory')[1]) == home
    assert {'dst': '10.60.0.0/24', 'dev': 'tailscale0'} in json.loads(old('networks')[1])
    assert old('connection-check') == (True, 'OK') and not fake.calls
    assert old('connection-down') == (True, 'OK')
    assert fake.calls == [('/usr/bin/tailscale', '--socket=/run/dualnet-t2/s', 'down')]
    report = json.loads(old('maintenance')[1])
    assert report['helperVersion'] == gw['OLD_API'] and report['gatewayVersion'] == gw['VERSION']
    assert not reads and not saved          # Nothing waited for input.
    # Both policy forms change only their own half, and the main subnet always stays.
    assert old('policy', b'DUALNET-LANS-1\r\n10.60.0.0/24\r\nEND\r\n')[0]
    assert saved[-1]['tailnets'][1]['subnets'] == ['192.168.50.0/24', '10.60.0.0/24']
    assert old('policy', b'DUALNET-LANS-1\nEND\n')[0] and saved[-1]['tailnets'][1]['subnets'] == ['192.168.50.0/24']
    assert old('policy', b'DUALNET-V2\nnABC\t100.70.0.9\t22,443\t-\nEND\n')[0]
    assert saved[-1]['tailnets'][1]['peers'] == [{'id': 'nABC', 'ip': '100.70.0.9', 'tcp': [22, 443], 'udp': []}]
    assert saved[-1]['tailnets'][1]['subnets'] == ['192.168.50.0/24'] and saved[-1]['tailnets'][0] == one['tailnets'][0]
    count = len(saved)
    for bad in (b'', b'END', b'DUALNET-V2\n', b'DUALNET-V9\nEND', b'\xff\nEND', b'DUALNET-LANS-1\n10.99.0.0/24\nEND',
                b'DUALNET-LANS-1\n100.100.100.100\nEND', b'DUALNET-V2\nnABC\t100.70.0.9\t-\t-\nEND',
                b'DUALNET-V2\nnABC\t8.8.8.8\t22\t-\nEND', b'DUALNET-V2\nn;id\t100.70.0.9\t22\t-\nEND'):
        assert not old('policy', bad)[0], bad
    assert len(saved) == count
    # Choosing another main subnet replaces the previous one.
    assert ask({'op': 'main', 'id': 't2', 'subnet': '10.61.0.0/24'})['ok']
    assert saved[-1]['tailnets'][1]['main'] == '10.61.0.0/24' and saved[-1]['tailnets'][1]['subnets'] == ['10.61.0.0/24']
    for bad in ('10.99.0.0/24', '100.100.100.100', '10.61.0.1/24', None):
        assert not ask({'op': 'main', 'id': 't2', 'subnet': bad})['ok'], bad
with patch.dict(space, {**stubs, 'load': lambda: {**one, 'tailnets': []}}):
    assert old('inventory') == (False, 'No network has been added yet.')
print('Single-network commands passed.')
