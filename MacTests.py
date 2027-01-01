"""Checks mac/dualnet.py with a pretend Mac. No root access or network calls."""
import base64, ipaddress, json, runpy, subprocess, tempfile
from pathlib import Path
from unittest.mock import patch

mac = runpy.run_path('mac/dualnet.py')
space = mac['run'].__globals__
net = ipaddress.ip_network
GATE, HOST = '172.29.239.2', '172.29.239.1'

# netstat's short forms
for text, full in {'10': '10.0.0.0/8', '10.1/16': '10.1.0.0/16', '192.168.64': '192.168.64.0/24', '169.254': '169.254.0.0/16',
                   '100.64/10': '100.64.0.0/10', '10.0.0.7': '10.0.0.7/32', '172.29.239/30': '172.29.239.0/30'}.items():
    assert mac['parse_network'](text) == net(full), text
assert mac['parse_network']('default') is None and mac['parse_network']('Destination') is None


class Pretend:
    """Enough of ifconfig, netstat, route, ping and ssh."""
    def __init__(self):
        self.lan, self.routes, self.alias = '192.168.1.20', {}, {}
        self.bridges, self.home, self.alive, self.calls = ['bridge100'], 'bridge100', True, []
        self.tailnets = [{'id': 't1', 'name': 'Home', 'state': 'Running', 'tailnet': 'h', 'peers': [], 'inactive': {},
                          'available': ['10.100.0.0/24', '10.3.0.0/24'], 'subnets': ['10.100.0.0/24', '10.3.0.0/24']}]

    def __call__(self, *args, data=None, check=True, **kw):
        args = [str(a) for a in args]
        tool, rest = args[0].split('/')[-1], args[1:]
        if tool == 'netstat':
            rows = ['Routing tables', 'Internet:', 'Destination Gateway Flags Netif Expire', 'default 192.168.1.1 UGScg en0',
                    '127 127.0.0.1 UCS lo0', '100.64/10 link#20 UCS utun4', '10.50/16 link#20 UCS utun4',
                    '%s/24 link#11 UCS en0' % self.lan.rsplit('.', 1)[0], '224.0.0/4 link#11 UmCS en0']
            return '\n'.join(rows + ['%s %s UGSc bridge100' % (n, v) for n, v in self.routes.items()])
        if tool == 'ifconfig' and not rest:
            text = 'en0: flags=8863<UP> mtu 1500\n\tinet %s netmask 0xffffff00 broadcast x\n' % self.lan
            text += 'utun4: flags=8051<UP> mtu 1280\n\tinet 100.90.1.2 --> 100.90.1.2 netmask 0xffffffff\n'
            for n, b in enumerate(self.bridges):
                text += '%s: flags=8a63<UP> mtu 1500\n\tinet 192.168.%d.1 netmask 0xffffff00 broadcast x\n' % (b, 64 + n)
                text += '\tinet %s netmask 0xfffffffc broadcast x\n' % HOST if b in self.alias else ''
                text += '\tmember: vmenet%d flags=3<LEARNING>\n' % n
            return text
        if tool == 'ifconfig':
            self.alias.pop(rest[0], None) if rest[1] == '-alias' else self.alias.update({rest[0]: 1})
            return ''
        if tool == 'route':
            assert rest[-1] == GATE
            self.routes.pop(rest[3], None) if rest[1] == 'delete' else self.routes.update({rest[3]: GATE})
            return ''
        if tool == 'ping':
            if self.alive and self.home in self.alias:
                return ''
            raise mac['Problem']('no answer')
        if tool == 'arp':
            return ''
        if tool == 'ssh':
            self.calls.append(json.loads(data))
            return json.dumps({'ok': True, 'tailnets': self.tailnets}) if self.alive else ''
        raise AssertionError(args)


def keeper():
    pc = Pretend()
    return pc, mac['Keeper'](GATE)


with tempfile.TemporaryDirectory() as folder, patch.dict(space, LIVE=Path(folder, 'live.json'), print=lambda *a, **k: None):
    both = {'10.100.0.0/24': GATE, '10.3.0.0/24': GATE}
    pc, k = keeper()
    with patch.dict(space, run=pc):
        k.tick()
        assert 'bridge100' in pc.alias and pc.routes == both

        # Coming home: the local network wins at once, and only for its own subnet.
        pc.lan = '10.100.0.20'
        k.tick()
        assert list(pc.routes) == ['10.3.0.0/24']
        assert 'already' in json.loads(space['LIVE'].read_text())['idle']['10.100.0.0/24']
        pc.lan = '192.168.1.20'
        k.tick()
        assert pc.routes == both

        # A short gap keeps the routes. A longer one removes them, and they come back with the gateway.
        pc.alive = False
        k.tick(); k.tick()
        assert pc.routes == both
        k.tick()
        assert not pc.routes
        pc.alive = True
        k.tick()
        assert pc.routes == both

        # The bridge was made again, after sleep for example.
        pc.alias.clear()
        k.tick()
        assert pc.alias and pc.routes == both

        # The Mac's own Tailscale already routes 10.50/16. Inactive subnets get no route either.
        pc.tailnets[0].update(subnets=['10.50.3.0/24', '10.3.0.0/24', '10.9.0.0/24'], inactive={'10.9.0.0/24': 'not-advertised'})
        for _ in range(3):
            k.tick()
        assert list(pc.routes) == ['10.3.0.0/24']

    # Another VM program's bridge comes first in the list.
    pc, k = keeper()
    pc.bridges, pc.home = ['bridge100', 'bridge101'], 'bridge101'
    with patch.dict(space, run=pc):
        k.tick(); k.tick()
        assert list(pc.alias) == ['bridge101'] and len(pc.routes) == 2

    # No VM: nothing is added.
    pc, k = keeper()
    pc.bridges = []
    with patch.dict(space, run=pc):
        k.tick()
        assert not pc.alias and not pc.routes

        # A used range is skipped for the private link.
        assert mac['free_link']() == GATE
        pc.lan = '172.29.239.9'
        assert mac['free_link']() == '172.30.241.2'

    # Choosing subnets sends the other networks back unchanged, and refuses what isn't offered.
    pc, _ = keeper()
    other = {**pc.tailnets[0], 'id': 't2', 'name': 'Lab', 'subnets': ['10.9.0.0/24'], 'peers': [{'id': 'n1'}]}
    pc.tailnets.append(other)
    with patch.dict(space, run=pc, load=lambda: {'gate': GATE}):
        mac['allow']('home', '10.3.0.0/24')
        assert pc.calls[-1] == {'op': 'policy', 'networks': {'t1': {'subnets': ['10.3.0.0/24'], 'peers': []},
                                                             't2': {'subnets': ['10.9.0.0/24'], 'peers': [{'id': 'n1'}]}}}
        for bad in ('10.77.0.0/24', '10.3.0.9/24'):
            try:
                mac['allow']('Home', bad)
            except mac['Problem']:
                continue
            raise AssertionError(bad)

# The first-start files: what the gateway program expects, and a script that bash accepts.
cfg = {'gate': GATE, 'device': 'dualnet-macbook', 'macs': ['02:00:00:00:00:01', '02:00:00:00:00:02']}
text = mac['user_data'](cfg, 'print("é")\n', 'ssh-ed25519 KEY', 'ssh-ed25519 ADMIN', 'ssh-ed25519 HOST', 'PRIVATE\nKEY\n')
assert text.startswith('#cloud-config\n')
data = json.loads(text.split('\n', 1)[1])
files = {f['path']: base64.b64decode(f['content']).decode() for f in data['write_files']}
assert files['/usr/local/lib/dualnet/gateway.py'] == 'print("é")\n'
script = files['/usr/local/sbin/dualnet-firstboot']
assert 'install uplink transit %s dualnet-macbook "ssh-ed25519 KEY"' % GATE in script and '\r' not in script
assert data['users'][1]['ssh_authorized_keys'] == ['from="%s" ssh-ed25519 ADMIN' % HOST]
cards = json.loads(mac['network_config'](cfg))['ethernets']
assert cards['transit']['addresses'] == [GATE + '/30'] and cards['uplink']['dhcp4'] is True
try:
    subprocess.run(['bash', '-n'], input=script.encode(), check=True)
except FileNotFoundError:
    pass
print('Mac tests passed')
