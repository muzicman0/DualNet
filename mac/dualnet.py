#!/usr/bin/python3
"""DualNet on a Mac: creates the gateway VM, keeps its routes, and controls it.

The gateway program inside the VM is the same src/gateway.py that Windows uses.
It wants two network cards and a private /30 to its host. On a Mac both cards
sit on the shared bridge of the Virtualization framework: the first gets its
address by DHCP, and the second uses the /30, whose other address this program
adds to the bridge.

Only active approved subnets get a route. A subnet that the Mac already reaches
in another way, at home for example, is left alone.
"""
import base64, hashlib, ipaddress, json, os, plistlib, re, secrets, shutil, subprocess, sys, time
from pathlib import Path

ROOT = Path('/Library/Application Support/DualNet')
KEYS = ROOT / 'keys'
CONFIG = ROOT / 'config.json'
LIVE = ROOT / 'live.json'
DAEMONS = Path('/Library/LaunchDaemons')
VM, ROUTES = 'io.dualnet.vm', 'io.dualnet.routes'
IMAGES = 'https://cloud.debian.org/images/cloud/trixie/latest/'
LINKS = ('172.29.239.0', '172.30.241.0', '10.239.77.0', '192.168.239.0')
GB = 1 << 30
HELP = '''Use sudo /usr/bin/python3 mac/dualnet.py with one of these:
  setup                     create the gateway, or update its Mac programs
  add NAME                  add a Tailscale network and sign in
  allow NAME SUBNET ...     choose which of its subnets to use (replaces the earlier choice)
  on NAME / off NAME        connect or disconnect a network
  status                    show networks, subnets and routes
  forget NAME               sign a network out and remove it
  check                     print details for troubleshooting
  remove                    remove the gateway and everything DualNet added to this Mac'''


class Problem(Exception):
    """An expected failure. The message is shown as it is."""


def run(*args, data=None, timeout=20, check=True, cwd=None):
    p = subprocess.run([str(a) for a in args], input=data, stdin=None if data is not None else subprocess.DEVNULL,
                       stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=timeout, cwd=cwd,
                       encoding='utf-8', errors='replace')
    if check and p.returncode:
        raise Problem('%s failed: %s' % (Path(str(args[0])).name, (p.stderr or p.stdout).strip()[-600:]))
    return p.stdout


def step(text):
    print('- ' + text, flush=True)


def save(path, value):
    new = path.with_name(path.name + '.new')
    new.write_text(json.dumps(value, indent=1))
    os.replace(new, path)


def load():
    try:
        return json.loads(CONFIG.read_text())
    except OSError:
        raise Problem('There is no gateway yet. Run setup first.') from None


def host_of(gate):
    return str(ipaddress.ip_address(gate) - 1)


# --- What the Mac's network looks like -----------------------------------

def parse_network(text):
    """netstat shortens networks: 10.1/16, 192.168.64, 10. Returns None for anything else."""
    m = re.fullmatch(r'(\d+(?:\.\d+){0,3})(?:/(\d+))?', text)
    if not m:
        return None
    parts = m[1].split('.')
    bits = int(m[2]) if m[2] else 8 * len(parts)
    try:
        return ipaddress.ip_network('%s/%d' % ('.'.join(parts + ['0'] * (4 - len(parts))), bits), strict=False)
    except ValueError:
        return None


def route_table():
    """Every IPv4 route as (network, gateway)."""
    rows = []
    for line in run('/usr/sbin/netstat', '-rn', '-f', 'inet').splitlines():
        cells = line.split()
        net = parse_network(cells[0]) if len(cells) >= 4 else None
        if net:
            rows.append((net, cells[1]))
    return rows


def interfaces():
    """{name: {'vm': has a VM attached, 'nets': [ip_interface, ...]}}"""
    found, here = {}, None
    for line in run('/sbin/ifconfig').splitlines():
        head = re.match(r'([a-z0-9]+): flags=', line)
        if head:
            here = found[head[1]] = {'vm': False, 'nets': []}
            continue
        if here is None:
            continue
        if re.match(r'\s+member: vmenet\d+ ', line + ' '):
            here['vm'] = True
        m = re.match(r'\s+inet ([\d.]+) (?:--> [\d.]+ )?netmask 0x([0-9a-f]{8})', line)
        if m:
            here['nets'].append(ipaddress.ip_interface('%s/%d' % (m[1], bin(int(m[2], 16)).count('1'))))
    return found


def other_networks(gate=None):
    """Networks that the Mac reaches without the gateway. Single addresses and defaults don't count."""
    mine = host_of(gate) if gate else None
    nets = [n for n, via in route_table() if via != gate]
    nets += [i.network for card in interfaces().values() for i in card['nets'] if str(i.ip) != mine]
    return [n for n in nets if 8 <= n.prefixlen < 32]


def free_link():
    used = other_networks()
    for base in LINKS:
        net = ipaddress.ip_network(base + '/30')
        if not any(net.overlaps(u) for u in used):
            return str(net[2])
    raise Problem('No free private address range was found for the gateway.')


# --- The gateway ---------------------------------------------------------

def ssh(gate, key, user, command=(), data=None, timeout=60, check=True):
    return run('/usr/bin/ssh', '-F', 'none', '-T', '-b', host_of(gate), '-o', 'BatchMode=yes',
               '-o', 'IdentitiesOnly=yes', '-o', 'StrictHostKeyChecking=yes', '-o', 'UserKnownHostsFile=known_hosts',
               '-o', 'GlobalKnownHostsFile=/dev/null', '-o', 'ConnectTimeout=4', '-o', 'ServerAliveInterval=5',
               '-i', key, '%s@%s' % (user, gate), *command, data=data, timeout=timeout, check=check, cwd=KEYS)


def ask(cfg, op, **more):
    try:
        raw = ssh(cfg['gate'], 'policy', 'dualnet', data=json.dumps({'op': op, **more}), check=False)
        answer = json.loads(raw)
    except (ValueError, subprocess.TimeoutExpired):
        raise Problem('The gateway VM is not answering. Run check for details.') from None
    if not answer.get('ok'):
        raise Problem(answer.get('error') or 'The gateway refused.')
    return answer


def named(cfg, name):
    for t in ask(cfg, 'status')['tailnets']:
        if t['name'].lower() == name.lower():
            return t
    raise Problem('There is no network named %s.' % name)


# --- Route service -------------------------------------------------------

def answers(gate):
    try:
        run('/sbin/ping', '-c', '1', '-t', '2', '-S', host_of(gate), gate, timeout=5)
        return True
    except (Problem, subprocess.TimeoutExpired):
        # Early in its first start, the VM's other card may have answered for this address.
        run('/usr/sbin/arp', '-d', gate, check=False)
        return False


def attach(gate):
    """Keep the Mac's side of the private link on the bridge that holds the gateway. True if it answers."""
    host, cards = host_of(gate), interfaces()
    bridges = sorted(n for n, c in cards.items() if c['vm'])
    holders = [n for n, c in cards.items() if any(str(i.ip) == host for i in c['nets'])]
    for name in holders:
        if name not in bridges:
            run('/sbin/ifconfig', name, '-alias', host, check=False)
    now = next((n for n in holders if n in bridges), None)
    if now and answers(gate):
        return True
    if not bridges or (now and len(bridges) == 1):
        return False
    # Another VM program can have a bridge of its own, so try the next one.
    following = bridges[(bridges.index(now) + 1) % len(bridges)] if now else bridges[0]
    if now:
        run('/sbin/ifconfig', now, '-alias', host, check=False)
    run('/sbin/ifconfig', following, 'alias', host, 'netmask', '255.255.255.252')
    return answers(gate)


def choose(tailnets, others):
    """Return (subnets that need a route, {subnet: why it has none})."""
    want, idle = set(), {}
    for t in tailnets:
        for text in t['subnets']:
            net = ipaddress.ip_network(text)
            reason = t['inactive'].get(text)
            if not reason and any(net.overlaps(o) for o in others):
                reason = 'this Mac already reaches it in another way'
            if reason:
                idle[text] = reason
            else:
                want.add(net)
    return want, idle


def apply(gate, want):
    """Every route through the gateway's address is DualNet's own."""
    have = {n for n, via in route_table() if via == gate}
    for net in have - want:
        run('/sbin/route', '-n', 'delete', *target(net), gate, check=False)
    for net in want - have:
        run('/sbin/route', '-n', 'add', *target(net), gate, check=False)


def target(net):
    return ('-host', str(net.network_address)) if net.prefixlen == 32 else ('-net', str(net))


class Keeper:
    """One round every 5 seconds. Routes go away when the gateway has been silent for three rounds."""

    def __init__(self, gate):
        self.gate, self.round, self.silent, self.tailnets, self.last = gate, 0, 0, None, None

    def tick(self):
        try:
            if not attach(self.gate):
                raise Problem('no answer')
            if self.round % 3 == 0 or self.silent or self.tailnets is None:
                self.tailnets = ask({'gate': self.gate}, 'status')['tailnets']
            self.round += 1
            self.silent = 0
        except (Problem, subprocess.TimeoutExpired):
            self.silent += 1
        up = self.silent < 3 and self.tailnets is not None
        want, idle = choose(self.tailnets, other_networks(self.gate)) if up else (set(), {})
        apply(self.gate, want)
        now = {'gateway': up, 'routes': sorted(map(str, want)), 'idle': idle}
        if now != self.last:
            save(LIVE, now)
            print(time.strftime('%F %T'), json.dumps(now), flush=True)
            self.last = now


def keep():
    keeper = Keeper(load()['gate'])
    while True:
        try:
            keeper.tick()
        except (Problem, OSError, subprocess.SubprocessError) as e:
            print(time.strftime('%F %T'), 'Error:', e, flush=True)
        time.sleep(5)


# --- Setup ---------------------------------------------------------------

def user_data(cfg, program, key, admin, host_public, host_private):
    firstboot = r'''#!/bin/bash
set -euo pipefail
trap 'echo failed > /run/dualnet-setup' ERR
echo 'Preparing' > /run/dualnet-setup
# Both cards are on one bridge, so each may answer only for its own address.
sysctl -qp /etc/sysctl.d/90-dualnet-mac.conf
export DEBIAN_FRONTEND=noninteractive
base=https://pkgs.tailscale.com/stable/debian
get() { curl -fsSL --proto =https --connect-timeout 10 --retry 8 --retry-all-errors --retry-delay 2 "$1" -o "$2"; }
get $base/trixie.noarmor.gpg /usr/share/keyrings/tailscale-archive-keyring.gpg
get $base/trixie.tailscale-keyring.list /etc/apt/sources.list.d/tailscale.list
echo 'Getting the Debian package lists' > /run/dualnet-setup
apt-get -o Acquire::Retries=5 update
echo 'Installing Tailscale' > /run/dualnet-setup
apt-get -o Acquire::Retries=5 install -y nftables tailscale
echo 'Starting the gateway program' > /run/dualnet-setup
/usr/bin/python3 -I /usr/local/lib/dualnet/gateway.py install uplink transit %s %s "%s"
''' % (cfg['gate'], cfg['device'], key)
    sysctl = ''.join('net.ipv4.conf.%s.%s\n' % (c, v) for c in ('all', 'default')
                     for v in ('arp_ignore=1', 'arp_announce=2'))

    def file(path, text, mode='0644'):
        return {'path': path, 'permissions': mode, 'encoding': 'b64', 'content': base64.b64encode(text.encode()).decode()}
    # JSON is valid YAML, so nothing here needs quoting rules of its own.
    return '#cloud-config\n' + json.dumps({
        'users': [{'name': 'dualnet', 'shell': '/bin/bash', 'lock_passwd': True},
                  {'name': 'dualnet-admin', 'shell': '/bin/bash', 'lock_passwd': True, 'sudo': 'ALL=(ALL) NOPASSWD:ALL',
                   'ssh_authorized_keys': ['from="%s" %s' % (host_of(cfg['gate']), admin)]}],
        'disable_root': True, 'ssh_pwauth': False, 'ssh_deletekeys': True,
        'ssh_keys': {'ed25519_private': host_private, 'ed25519_public': host_public},
        'write_files': [file('/usr/local/lib/dualnet/gateway.py', program),
                        file('/etc/sysctl.d/90-dualnet-mac.conf', sysctl),
                        file('/usr/local/sbin/dualnet-firstboot', firstboot, '0755')],
        'runcmd': [['/usr/local/sbin/dualnet-firstboot']]}, indent=1) + '\n'


def network_config(cfg):
    def card(name, mac, **more):
        return {'match': {'macaddress': mac}, 'set-name': name, 'dhcp6': False, **more}
    up, private = cfg['macs']
    return json.dumps({'version': 2, 'ethernets': {
        'uplink': card('uplink', up, dhcp4=True),
        'transit': card('transit', private, dhcp4=False, addresses=[cfg['gate'] + '/30'])}}, indent=1) + '\n'


def new_key(name, label):
    run('/usr/bin/ssh-keygen', '-q', '-t', 'ed25519', '-N', '', '-C', label, '-f', KEYS / name)
    return ' '.join((KEYS / (name + '.pub')).read_text().split()[:2])


def get_image(work, arch):
    name = 'debian-13-genericcloud-%s.tar.xz' % arch
    curl = ('/usr/bin/curl', '-fL', '--proto', '=https', '--proto-redir', '=https', '--retry', '3')
    sums = run(*curl, '-sS', IMAGES + 'SHA512SUMS', timeout=90)
    want = [x.split()[0] for x in sums.splitlines() if re.fullmatch(r'[0-9a-f]{128}\s+\*?' + re.escape(name), x)]
    if len(want) != 1:
        raise Problem('The Debian checksum list has changed.')
    step('Downloading Debian')
    if subprocess.call([*curl, '-#', '-o', str(work / name), IMAGES + name]):
        raise Problem('The Debian download was interrupted. Try again.')
    seen = hashlib.sha512()
    with open(work / name, 'rb') as f:
        for block in iter(lambda: f.read(1 << 20), b''):
            seen.update(block)
    if seen.hexdigest() != want[0]:
        raise Problem('The Debian download did not match its checksum. Try again.')
    step('Unpacking Debian')
    run('/usr/bin/tar', '-xf', work / name, '-C', work, 'disk.raw', timeout=600)
    with open(work / 'disk.raw', 'r+b') as f:
        f.truncate(16 * GB)    # Takes no real space. Debian grows into it on its first start.
    os.replace(work / 'disk.raw', ROOT / 'disk.img')


def programs(source):
    """Build and install the Mac side."""
    step('Building the VM program')
    rights = ROOT / 'vm.entitlements'
    rights.write_bytes(plistlib.dumps({'com.apple.security.virtualization': True}))
    new = ROOT / 'dualnet-vm.new'
    run('/usr/bin/xcrun', 'swiftc', '-O', '-swift-version', '5', '-o', new, source / 'VM.swift', timeout=300)
    run('/usr/bin/codesign', '--force', '--sign', '-', '--entitlements', rights, new)
    os.replace(new, ROOT / 'dualnet-vm')
    (ROOT / 'dualnet.py').write_text((source / 'dualnet.py').read_text())


def start_services(cfg):
    jobs = {VM: [str(ROOT / 'dualnet-vm'), str(ROOT), *cfg['macs']],
            ROUTES: ['/usr/bin/python3', '-I', str(ROOT / 'dualnet.py'), 'keep']}
    for label, command in jobs.items():
        log = str(ROOT / (label + '.log'))
        path = DAEMONS / (label + '.plist')
        path.write_bytes(plistlib.dumps({
            'Label': label, 'ProgramArguments': command, 'RunAtLoad': True, 'KeepAlive': True, 'ThrottleInterval': 10,
            'ProcessType': 'Interactive', 'ExitTimeOut': 30, 'StandardOutPath': log, 'StandardErrorPath': log}))
        os.chmod(path, 0o644)
        for i in range(10):
            try:
                run('/bin/launchctl', 'bootstrap', 'system', path)
                break
            except Problem:    # launchd may still be finishing the previous copy.
                if i == 9:
                    raise
                time.sleep(2)


def stop_services():
    for label in (ROUTES, VM):
        run('/bin/launchctl', 'bootout', 'system/' + label, timeout=60, check=False)
        for _ in range(40):
            if subprocess.call(['/bin/launchctl', 'print', 'system/' + label],
                               stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL):
                break
            time.sleep(1)
        else:
            raise Problem('%s did not stop.' % label)
        path = DAEMONS / (label + '.plist')
        if path.exists():
            path.unlink()


def wait_ready(cfg):
    step('Starting Debian. The first start takes a few minutes.')
    begun, shown = time.time(), None
    while True:
        try:
            stage = ssh(cfg['gate'], 'admin', 'dualnet-admin', check=False, timeout=30, command=[
                'if sudo test -f /var/lib/dualnet/ready; then echo ready; else cat /run/dualnet-setup; fi']).strip()
        except subprocess.TimeoutExpired:
            stage = ''
        if stage == 'ready':
            return
        if stage == 'failed':
            raise Problem('The gateway could not install its software. Check the internet connection, then run setup again.')
        if stage and stage != shown:
            step(stage)
            shown = stage
        if time.time() - begun > (900 if shown else 240):
            raise Problem('The gateway did not finish starting. Run check and keep its output.')
        time.sleep(3)


def setup():
    source = Path(__file__).resolve().parent
    gateway = source.parent / 'src' / 'gateway.py'
    if not gateway.exists():
        raise Problem('Run setup from a copy of the DualNet repository.')
    version = run('/usr/bin/sw_vers', '-productVersion').strip()
    if int(version.split('.')[0]) < 13:
        raise Problem('DualNet needs macOS 13 or newer.')
    old = json.loads(CONFIG.read_text()) if CONFIG.exists() else None
    if old and old.get('ready'):
        step('Updating the Mac programs. The gateway and its networks stay.')
        programs(source)
        stop_services()
        start_services(old)
        return
    if shutil.disk_usage('/Library').free < 12 * GB:
        raise Problem('Setup needs 12 GB of free space. About 2 GB stays in use.')
    stop_services()
    if ROOT.exists():
        shutil.rmtree(ROOT)   # An attempt that never finished. No account was signed in yet.
    ROOT.mkdir(mode=0o755)
    KEYS.mkdir(mode=0o700)
    work = ROOT / 'work'
    work.mkdir(mode=0o700)
    name = re.sub('[^a-z0-9]+', '-', run('/usr/sbin/scutil', '--get', 'LocalHostName').strip().lower()).strip('-')
    cfg = {'gate': free_link(), 'device': ('dualnet-' + (name or 'mac'))[:40].strip('-'), 'ready': False,
           'macs': ['02:' + ':'.join('%02x' % b for b in secrets.token_bytes(5)) for _ in range(2)]}
    save(CONFIG, cfg)
    programs(source)
    get_image(work, 'arm64' if os.uname().machine == 'arm64' else 'amd64')

    step('Preparing the gateway')
    policy, admin, host = new_key('policy', 'DualNet'), new_key('admin', 'dualnet-admin'), new_key('host', 'dualnet-gateway')
    (KEYS / 'known_hosts').write_text('%s %s\n' % (cfg['gate'], host))
    seed = work / 'seed'
    seed.mkdir()
    (seed / 'meta-data').write_text('instance-id: dualnet-%s\nlocal-hostname: dualnet-gateway\n' % secrets.token_hex(8))
    (seed / 'network-config').write_text(network_config(cfg))
    (seed / 'user-data').write_text(user_data(cfg, gateway.read_text(), policy, admin, host, (KEYS / 'host').read_text()))
    run('/usr/bin/hdiutil', 'makehybrid', '-iso', '-joliet', '-default-volume-name', 'CIDATA',
        '-o', ROOT / 'seed.iso', seed, timeout=60)
    os.chmod(ROOT / 'seed.iso', 0o600)
    os.chmod(ROOT / 'disk.img', 0o600)
    (KEYS / 'host').unlink()
    shutil.rmtree(work)
    start_services(cfg)
    wait_ready(cfg)
    (ROOT / 'seed.iso').unlink()     # It holds the gateway's private host key.
    save(CONFIG, {**cfg, 'ready': True})
    print('\nThe gateway is ready. Next: add NAME')


# --- Commands ------------------------------------------------------------

def mac_tailnet():
    """The tailnet of the Mac's own Tailscale app, if its command line answers."""
    for path in ('/Applications/Tailscale.app/Contents/MacOS/Tailscale', '/usr/local/bin/tailscale', '/opt/homebrew/bin/tailscale'):
        if Path(path).exists():
            # The app answers only the person who is logged in, not root.
            user = os.environ.get('SUDO_USER')
            try:
                raw = run(*(('/usr/bin/sudo', '-n', '-u', user) if user else ()), path, 'status', '--json', timeout=8)
                return ((json.loads(raw) or {}).get('CurrentTailnet') or {}).get('Name')
            except (Problem, ValueError, OSError, subprocess.TimeoutExpired):
                pass


def add(name):
    cfg = load()
    found = [t for t in ask(cfg, 'status')['tailnets'] if t['name'].lower() == name.lower()]
    ident = found[0]['id'] if found else ask(cfg, 'add', name=name)['id']
    url = ask(cfg, 'login', id=ident)['loginUrl']
    if url:
        print('\nOpen this link and sign in with the account for %s:\n\n  %s\n\nWaiting...' % (name, url), flush=True)
    for _ in range(450):
        t = next(x for x in ask(cfg, 'status')['tailnets'] if x['id'] == ident)
        if t['state'] == 'Running':
            break
        if t['state'] == 'NeedsMachineAuth':
            print('Approve the new device in the Tailscale admin console.', flush=True)
        time.sleep(2)
    else:
        raise Problem('The sign-in was not finished. Run add again for a new link.')
    time.sleep(3)    # Its subnets arrive a moment later.
    t = named(cfg, name)
    print('%s is connected to %s.' % (t['name'], t['tailnet']))
    if t['tailnet'] and t['tailnet'] == mac_tailnet():
        print('\nThis is the same network that the Mac itself uses. Run forget, then add it with the other account.')
        return
    offered(t)


def offered(t):
    if t['available']:
        print('Subnets you can allow: ' + ' '.join(t['available']))
    else:
        print('It offers no subnets right now. Check that its subnet router is online and its routes are approved.')


def allow(name, *subnets):
    cfg = load()
    t = named(cfg, name)
    try:
        wanted = [str(ipaddress.ip_network(s)) for s in subnets]
    except ValueError as e:
        raise Problem('%s.' % e) from None
    missing = [s for s in wanted if s not in t['available']]
    if missing:
        offered(t)
        raise Problem('%s does not offer %s.' % (t['name'], ' '.join(missing)))
    # The gateway replaces every network's approvals at once, so the others go back unchanged.
    networks = {x['id']: {'subnets': x['subnets'], 'peers': x['peers']} for x in ask(cfg, 'status')['tailnets']}
    networks[t['id']]['subnets'] = wanted
    ask(cfg, 'policy', networks=networks)
    print('Saved. The routes follow within 15 seconds. Run status to see them.')


def switch(op, name):
    cfg = load()
    ask(cfg, op, id=named(cfg, name)['id'])
    print('Done.')


def forget(name):
    cfg = load()
    t = named(cfg, name)
    if not ask(cfg, 'remove', id=t['id'], confirm=t['name'])['signedOut']:
        print('It could not sign out. Remove the device in the Tailscale admin console.')
    print('%s was removed.' % t['name'])


def status():
    cfg = load()
    live = json.loads(LIVE.read_text()) if LIVE.exists() else {'gateway': False, 'routes': [], 'idle': {}}
    print('Gateway %s: %s' % (cfg['gate'], 'connected' if live['gateway'] else 'not answering'))
    for t in ask(cfg, 'status')['tailnets']:
        print('\n%s: %s%s' % (t['name'], t['state'], ', ' + t['tailnet'] if t['tailnet'] else ''))
        for s in t['subnets']:
            print('  %-19s %s' % (s, 'routed' if s in live['routes'] else live['idle'].get(s, 'waiting')))
        rest = [s for s in t['available'] if s not in t['subnets']]
        if rest:
            print('  not allowed: ' + ' '.join(rest))


def check():
    cfg = load()
    print('Gateway address:', cfg['gate'], ' set up:', cfg['ready'])
    for args in (('/usr/bin/sw_vers',), ('/sbin/ifconfig', '-a'), ('/usr/sbin/netstat', '-rn', '-f', 'inet'),
                 ('/usr/sbin/arp', '-an')):
        print('\n== %s\n%s' % (' '.join(args), run(*args, check=False)))
    print('== ping:', 'answers' if answers(cfg['gate']) else 'no answer')
    for name in (VM + '.log', ROUTES + '.log', 'console.log'):
        if (ROOT / name).exists():
            print('\n== %s\n%s' % (name, '\n'.join((ROOT / name).read_text(errors='replace').splitlines()[-40:])))


def remove():
    if CONFIG.exists():
        cfg = load()
        if input('This removes the gateway VM and all its networks. Type yes: ') != 'yes':
            raise Problem('Nothing was changed.')
        try:
            for t in ask(cfg, 'status')['tailnets']:
                ask(cfg, 'remove', id=t['id'], confirm=t['name'])
        except Problem:
            print('The gateway did not answer. Remove its devices in the Tailscale admin console.')
        stop_services()
        apply(cfg['gate'], set())
        for name, card in interfaces().items():
            if any(str(i.ip) == host_of(cfg['gate']) for i in card['nets']):
                run('/sbin/ifconfig', name, '-alias', host_of(cfg['gate']), check=False)
    else:
        stop_services()
    if ROOT.exists():
        shutil.rmtree(ROOT)
    print('DualNet was removed from this Mac.')


COMMANDS = {'setup': (setup, 0, 0), 'keep': (keep, 0, 0), 'add': (add, 1, 1), 'allow': (allow, 1, 65),
            'on': (lambda n: switch('up', n), 1, 1), 'off': (lambda n: switch('down', n), 1, 1),
            'status': (status, 0, 0), 'forget': (forget, 1, 1), 'check': (check, 0, 0), 'remove': (remove, 0, 0)}


def main(args):
    call, least, most = COMMANDS.get(args[0] if args else '', (None, 0, 0))
    if not call or not least <= len(args) - 1 <= most:
        raise SystemExit(HELP)
    if sys.platform != 'darwin':
        raise SystemExit('This program is for macOS.')
    if os.geteuid():
        raise SystemExit('Run it with sudo.')
    try:
        call(*args[1:])
    except (Problem, subprocess.TimeoutExpired) as e:
        raise SystemExit('Stopped: %s' % e)
    except KeyboardInterrupt:
        raise SystemExit('\nStopped.')


if __name__ == '__main__':
    main(sys.argv[1:])
