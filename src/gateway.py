#!/usr/bin/python3 -I
"""DualNet gateway: one network namespace and Tailscale instance per tailnet.

Windows sends approved destinations to this VM. Traffic that arrives on the
private link uses routing table 77 only. That table holds the active approved
destinations and ends in an unreachable default, and the firewall drops any
forwarding that is not listed. A missing tailnet therefore never falls back to
another tailnet or to the internet uplink.

Windows talks to this program through one restricted SSH key. Each request is
a JSON object on standard input, for example {"op": "status"}. Desktop versions
that know one gateway network send the older named commands instead.
"""
import concurrent.futures, contextlib, ipaddress, json, os, re, shutil, socket, struct, subprocess, sys, \
    tempfile, threading, time
from pathlib import Path

VERSION = '1.2.1'
OLD_API = '0.7.0'     # Version of the single-network helper whose commands are also answered.
PROGRAM = Path('/usr/local/sbin/dualnet-gateway')
CONFIG = Path('/etc/dualnet/gateway.json')
STATE = Path('/var/lib/dualnet')
UPDATES = STATE / 'updates.json'
NAMES = Path('/run/dualnet-names.json')
UNITS = Path('/etc/systemd/system')
SUDOERS = Path('/etc/sudoers.d/dualnet-gateway')
MARK = '# Managed by DualNet gateway'
USER = 'dualnet'
TABLE = 77
MAX_TAILNETS = 8
LEASE = '2m'          # Approvals expire if the service stops renewing them.
INTERVAL = 15
LINKS = ipaddress.ip_network('198.18.77.0/24')   # Test range, never a real LAN.
PRIVATE = [ipaddress.ip_network(x) for x in ('10.0.0.0/8', '172.16.0.0/12', '192.168.0.0/16')]
PEERS = ipaddress.ip_network('100.64.0.0/10')
RESERVED = [ipaddress.ip_network(x) for x in ('100.100.0.0/24', '100.100.100.0/24', '100.115.92.0/23')]


class Refused(Exception):
    """A request that is invalid. The message is safe to show in Windows."""


def run(*args, data=None, timeout=12, check=True):
    return subprocess.run(args, input=data, text=True, stdout=subprocess.PIPE,
                          stderr=subprocess.PIPE, check=check, timeout=timeout).stdout


# --- Configuration -------------------------------------------------------

def load():
    return json.loads(CONFIG.read_text())


def write(path, text, mode):
    with tempfile.NamedTemporaryFile('w', dir=path.parent, delete=False, newline='\n') as f:
        f.write(text)
        f.flush()
        os.fsync(f.fileno())
    os.chmod(f.name, mode)
    os.replace(f.name, path)


def save(cfg):
    write(CONFIG, json.dumps(cfg, indent=1) + '\n', 0o600)


@contextlib.contextmanager
def locked():
    import fcntl
    with open('/run/dualnet-gateway.lock', 'w') as f:
        fcntl.flock(f, fcntl.LOCK_EX)
        yield


def slot(ident):
    return int(ident[1:])


def outer(ident):
    return 'dn%dh' % slot(ident)


def inner(ident):
    return 'dn%dn' % slot(ident)


def link(ident):
    """The /30 between the host and one namespace: (network, host, namespace)."""
    net = ipaddress.ip_network((int(LINKS.network_address) + 4 * slot(ident), 30))
    return net, net[1], net[2]


def transit(cfg):
    return ipaddress.ip_interface(cfg['gate'] + '/30').network


# --- Request validation --------------------------------------------------

def clean_name(raw):
    if not isinstance(raw, str) or not re.fullmatch(r'[\w .&()\'-]{1,40}', raw) or not raw.strip():
        raise Refused('Use a name of 1 to 40 letters, numbers or spaces.')
    return raw.strip()


def ports(raw):
    if not isinstance(raw, list) or len(raw) > 32 or any(type(p) is not int or not 1 <= p <= 65535 for p in raw):
        raise Refused('Invalid ports.')
    return sorted(set(raw))


def address(raw, kind):
    if not isinstance(raw, str):
        raise Refused('Invalid address.')
    try:
        return kind(raw)
    except ValueError:
        raise Refused('Invalid address: ' + raw[:50]) from None


def validate(cfg, wanted):
    """Check a complete map of approvals. Every address has exactly one owner."""
    known = {t['id'] for t in cfg['tailnets']}
    if not isinstance(wanted, dict) or set(wanted) != known:
        raise Refused('The list of networks changed. Refresh and try again.')
    owned, result = [], {}
    for ident, item in wanted.items():
        if not isinstance(item, dict) or set(item) != {'subnets', 'peers'} or \
                not isinstance(item['subnets'], list) or not isinstance(item['peers'], list):
            raise Refused('Incomplete approvals.')
        if len(item['subnets']) > 64 or len(item['peers']) > 256:
            raise Refused('Too many approvals for one network.')
        nets, peers = [], []
        for raw in item['subnets']:
            net = address(raw, ipaddress.IPv4Network)
            if net.prefixlen < 8 or not any(net.subnet_of(p) for p in PRIVATE):
                raise Refused('%s is not a private subnet.' % net)
            if net.overlaps(transit(cfg)):
                raise Refused('%s overlaps the private link to the gateway.' % net)
            owned.append((net, ident))
            nets.append(str(net))
        for p in item['peers']:
            if not isinstance(p, dict) or set(p) != {'id', 'ip', 'tcp', 'udp'} or \
                    not isinstance(p['id'], str) or not re.fullmatch('[A-Za-z0-9_-]{1,80}', p['id']):
                raise Refused('Invalid device.')
            ip = address(p['ip'], ipaddress.IPv4Address)
            if ip not in PEERS or any(ip in r for r in RESERVED):
                raise Refused('%s is not a Tailscale device address.' % ip)
            tcp, udp = ports(p['tcp']), ports(p['udp'])
            if not tcp and not udp:
                raise Refused('Choose at least one port for %s.' % ip)
            owned.append((ipaddress.ip_network(ip), ident))
            peers.append({'id': p['id'], 'ip': str(ip), 'tcp': tcp, 'udp': udp})
        result[ident] = {'subnets': nets, 'peers': peers}
    owned.sort(key=lambda x: (int(x[0].network_address), x[0].prefixlen))
    names = {t['id']: t['name'] for t in cfg['tailnets']}
    widest = None
    for net, ident in owned:
        if widest and net.overlaps(widest[0]):
            raise Refused('%s (%s) overlaps %s (%s). Choose one.' %
                          (net, names[ident], widest[0], names[widest[1]]))
        if not widest or net.broadcast_address > widest[0].broadcast_address:
            widest = net, ident
    return result


# --- Live state ----------------------------------------------------------

def tailscale(ident, *args, **kw):
    return run('/usr/bin/tailscale', '--socket=/run/dualnet-%s/s' % ident, *args, **kw)


def read_tailnet(t):
    """Status and routes of one tailnet. Never raises, so one cannot block another."""
    try:
        status = json.loads(tailscale(t['id'], 'status', '--json', timeout=6))
        # The table does not exist before the first sign-in, and ip reports that as an error.
        rows = json.loads(run('/usr/sbin/ip', '-j', '-n', t['id'], '-4', 'route', 'show', 'table', '52',
                              timeout=6, check=False) or '[]')
        routes = {r['dst'] for r in rows if r.get('dev') == 'tailscale0' and 'dst' in r}
        return status, routes
    except (OSError, ValueError, subprocess.SubprocessError):
        return {'BackendState': 'Unavailable'}, set()


def read_all(cfg):
    nets = cfg['tailnets']
    with concurrent.futures.ThreadPoolExecutor(MAX_TAILNETS) as pool:
        return dict(zip([t['id'] for t in nets], pool.map(read_tailnet, nets)))


def identity(status):
    net = status.get('CurrentTailnet') or {}
    return {'name': net.get('Name') or '', 'suffix': net.get('MagicDNSSuffix') or ''}


def dns_suffix(t, status):
    """The ending of this tailnet's device names. Only Tailscale's own domains count, because Windows
    sends every lookup below it here."""
    seen, known = identity(status), t.get('tailnet') or {}
    name = seen['suffix'] if not known or same_tailnet(known, seen) else ''
    name = (name or known.get('suffix') or '').strip('.').lower()
    return name if re.fullmatch(r'([a-z0-9-]{1,63}\.){1,6}(ts|tailscale)\.net', name) else ''


def same_tailnet(known, seen):
    return any(known.get(k) and known.get(k) == seen.get(k) for k in ('name', 'suffix'))


def decide(t, status, routes):
    """Return (active approvals, {destination: reason it is inactive})."""
    active, idle = {'subnets': [], 'peers': []}, {}
    items = [(n, n) for n in t['subnets']] + [(p['ip'], p) for p in t['peers']]
    reason = None
    if status.get('BackendState') != 'Running':
        reason = 'disconnected'
    elif not t.get('tailnet') or not same_tailnet(t['tailnet'], identity(status)):
        reason = 'different-account'
    peers = {(p.get('ID'), ip) for p in (status.get('Peer') or {}).values() for ip in p.get('TailscaleIPs') or []}
    for key, item in items:
        if reason:
            idle[key] = reason
        elif isinstance(item, str):
            plain = item[:-3] if item.endswith('/32') else item
            if plain in routes or item in routes:
                active['subnets'].append(item)
            else:
                idle[key] = 'not-advertised'
        elif (item['id'], item['ip']) in peers:
            active['peers'].append(item)
        else:
            idle[key] = 'device-missing'
    return active, idle


# --- Firewall and routes -------------------------------------------------

def host_rules(cfg, active):
    """The complete host firewall. Loaded in one transaction, so it is never partial."""
    wan, lan, pc = cfg['uplink'], cfg['transit'], cfg['host']
    sets, forward = [], []
    for ident in [t['id'] for t in cfg['tailnets']]:
        on = active.get(ident) or {'subnets': [], 'peers': []}
        groups = [('nets', 'ipv4_addr; flags interval,timeout', on['subnets'])]
        for proto in ('tcp', 'udp'):
            groups.append((proto, 'ipv4_addr . inet_service; flags timeout',
                           ['%s . %d' % (p['ip'], n) for p in on['peers'] for n in p[proto]]))
        for kind, spec, items in groups:
            body = ' elements = { %s };' % ', '.join('%s timeout %s' % (x, LEASE) for x in items) if items else ''
            sets.append(' set %s_%s { type %s;%s }' % (ident, kind, spec, body))
        h = outer(ident)
        out = '  iifname "%s" oifname "%s" ip saddr %s ' % (lan, h, pc)
        forward += [
            '  iifname "%s" oifname "%s" ip saddr %s accept' % (h, wan, link(ident)[0]),
            '  iifname "%s" oifname "%s" ct state established,related accept' % (wan, h),
            out + 'ip daddr @%s_nets meta l4proto { tcp, udp } accept' % ident,
            out + 'ip daddr @%s_nets icmp type echo-request accept' % ident,
            out + 'ip daddr . tcp dport @%s_tcp accept' % ident,
            out + 'ip daddr . udp dport @%s_udp accept' % ident,
            '  iifname "%s" oifname "%s" ip daddr %s ct state established,related accept' % (h, lan, pc),
        ]
    return '\n'.join([
        'table inet dualnet { }', 'delete table inet dualnet', 'table inet dualnet {', *sets,
        ' chain forward {', '  type filter hook forward priority -10; policy drop;', *forward, ' }',
        ' chain input {', '  type filter hook input priority -10; policy drop;',
        '  iifname "lo" accept', '  ct state established,related accept',
        '  iifname "%s" ip saddr %s tcp dport 22 accept' % (lan, pc),
        '  iifname "%s" ip saddr %s udp dport 53 accept' % (lan, pc),
        '  iifname "%s" ip saddr %s icmp type echo-request accept' % (lan, pc),
        '  iifname "%s" udp sport 67 udp dport 68 accept' % wan, ' }',
        ' chain nat {', '  type nat hook postrouting priority 95;',
        '  oifname "%s" ip saddr %s masquerade' % (wan, LINKS), ' }', '}', ''])


def namespace_rules(cfg, ident):
    g, pc = inner(ident), cfg['host']
    return '\n'.join([
        'table inet dualnet { }', 'delete table inet dualnet', 'table inet dualnet {',
        ' chain forward {', '  type filter hook forward priority -10; policy drop;',
        '  tcp flags & (syn | rst) == syn tcp option maxseg size > 1200 tcp option maxseg size set 1200',
        '  iifname "%s" oifname "tailscale0" ip saddr %s accept' % (g, pc),
        '  iifname "tailscale0" oifname "%s" ip daddr %s ct state established,related accept' % (g, pc), ' }',
        ' chain nat {', '  type nat hook postrouting priority 95;',
        '  iifname "%s" oifname "tailscale0" masquerade' % g, ' }', '}', ''])


def wanted_routes(active):
    result = {}
    for ident, on in active.items():
        for dst in on['subnets'] + [p['ip'] for p in on['peers']]:
            result[dst[:-3] if dst.endswith('/32') else dst] = (outer(ident), str(link(ident)[2]))
    return result


def apply_routes(cfg, active):
    ip = '/usr/sbin/ip'
    if not re.search(r'iif %s lookup %d\b' % (re.escape(cfg['transit']), TABLE), run(ip, '-4', 'rule')):
        run(ip, '-4', 'rule', 'add', 'iif', cfg['transit'], 'lookup', str(TABLE), 'pref', str(TABLE))
    run(ip, '-4', 'route', 'replace', 'unreachable', 'default', 'table', str(TABLE))
    have = {}
    for r in json.loads(run(ip, '-j', '-4', 'route', 'show', 'table', str(TABLE)) or '[]'):
        if r.get('dst') != 'default':
            have[r['dst']] = (r.get('dev'), r.get('gateway'))
    want = wanted_routes(active)
    for dst in set(have) - set(want):
        run(ip, '-4', 'route', 'del', dst, 'table', str(TABLE), check=False)
    for dst, (dev, via) in want.items():
        if have.get(dst) != (dev, via):
            run(ip, '-4', 'route', 'replace', dst, 'via', via, 'dev', dev, 'table', str(TABLE))


def enforce(cfg, active):
    run('/usr/sbin/nft', '-f', '-', data=host_rules(cfg, active))
    apply_routes(cfg, active)
    run('/usr/sbin/sysctl', '-qw', 'net.ipv4.ip_forward=1')   # Only after the firewall is loaded.


def resolvers(cfg):
    """Give each namespace the DNS servers that the uplink currently uses."""
    found = []
    for name in ('/run/systemd/resolve/resolv.conf', '/etc/resolv.conf'):
        with contextlib.suppress(OSError):
            found = [m for m in re.findall(r'^nameserver\s+([\d.]+)\s*$', Path(name).read_text(), re.M)
                     if not m.startswith('127.')]
        if found:
            break
    text = ''.join('nameserver %s\n' % x for x in found[:3] or ['1.1.1.1', '9.9.9.9'])
    for t in cfg['tailnets']:
        path = Path('/etc/netns', t['id'], 'resolv.conf')
        path.parent.mkdir(parents=True, exist_ok=True)
        # Written in place: the running daemon sees this file through a bind mount.
        if not path.exists() or path.read_text() != text:
            path.write_text(text)


# --- Device names --------------------------------------------------------

def device_names(t, status, active):
    """Addresses by full name, only for the devices that Windows may reach."""
    end, allowed = '.' + dns_suffix(t, status), {(p['id'], p['ip']) for p in active['peers']}
    found = {}
    for p in (status.get('Peer') or {}).values():
        name = (p.get('DNSName') or '').rstrip('.').lower()
        for ip in p.get('TailscaleIPs') or []:
            if (p.get('ID'), ip) in allowed and len(end) > 1 and name.endswith(end):
                found[name] = ip
    return found


def save_names(cfg, live, result):
    zones = {}
    for t in cfg['tailnets']:
        suffix = dns_suffix(t, live[t['id']][0])
        if suffix:
            zones.setdefault(suffix, {}).update(device_names(t, live[t['id']][0], result[t['id']][0]))
    write(NAMES, json.dumps(zones), 0o600)


def dns_reply(query, zones):
    """Answer one lookup from the saved names. Nothing is forwarded, so other names are refused."""
    if len(query) < 12:
        return None
    ident, flags, count = struct.unpack('>HHH', query[:6])
    if flags & 0x8000:
        return None                     # An answer, not a question.

    def reply(code, question=b'', answer=b''):
        head = struct.pack('>HHHHHH', ident, 0x8480 | flags & 0x7900 | code, bool(question), bool(answer), 0, 0)
        return head + question + answer
    if flags & 0x7800:
        return reply(4)
    at, labels = 12, []
    while at < len(query) and 0 < query[at] < 64:
        labels.append(query[at + 1:at + 1 + query[at]])
        at += 1 + query[at]
    if count != 1 or at + 5 > len(query) or query[at] or at - 11 > 255:
        return reply(1)
    question = query[12:at + 5]
    kind, group = struct.unpack('>HH', query[at + 1:at + 5])
    name = b'.'.join(labels).decode('ascii', 'replace').lower()
    zone = next((z for z in zones if name == z or name.endswith('.' + z)), None)
    if zone is None or group != 1:
        return reply(5, question)
    ip = zones[zone].get(name)
    if not ip and name != zone:
        return reply(3, question)
    if not ip or kind not in (1, 255):
        return reply(0, question)       # The name exists, but has no record of this type.
    return reply(0, question, struct.pack('>HHHIH', 0xC00C, 1, 1, 60, 4) + ipaddress.IPv4Address(ip).packed)


def answer_names():
    """Runs beside the routing loop. The firewall lets only the Windows host ask."""
    while True:
        try:
            cfg = load()
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
                s.bind((cfg['gate'], 53))
                while True:
                    query, who = s.recvfrom(4096)
                    answer = who[0] == cfg['host'] and dns_reply(query, json.loads(NAMES.read_text()))
                    if answer:
                        s.sendto(answer, who)
        except Exception as e:          # A bad packet or a missing address must not end this.
            print('Device names: %r' % e, flush=True)
            time.sleep(2)


def sync(cfg):
    """Make the firewall and routes match the approvals that are usable now."""
    resolvers(cfg)
    live = read_all(cfg)
    learned = False
    for t in cfg['tailnets']:
        status = live[t['id']][0]
        if status.get('BackendState') == 'Running' and not t.get('tailnet') and any(identity(status).values()):
            t['tailnet'] = identity(status)
            learned = True
    if learned:
        save(cfg)
    result = {t['id']: decide(t, *live[t['id']]) for t in cfg['tailnets']}
    enforce(cfg, {k: v[0] for k, v in result.items()})
    save_names(cfg, live, result)
    return live, result


# --- Namespaces and services ---------------------------------------------

def namespace_down(ident):
    run('/usr/sbin/ip', 'netns', 'del', ident, check=False)
    run('/usr/sbin/ip', 'link', 'del', outer(ident), check=False)


def namespace_up(cfg, ident):
    ip = '/usr/sbin/ip'
    namespace_down(ident)
    resolvers(cfg)
    net, host, guest = link(ident)
    h, g = outer(ident), inner(ident)
    run(ip, 'netns', 'add', ident)
    inside = (ip, 'netns', 'exec', ident)
    run(*inside, '/usr/sbin/nft', '-f', '-', data=namespace_rules(cfg, ident))
    run(ip, 'link', 'add', h, 'type', 'veth', 'peer', 'name', g, 'netns', ident)
    run(ip, 'addr', 'add', '%s/30' % host, 'dev', h)
    run(ip, 'link', 'set', h, 'up')
    run(ip, '-n', ident, 'addr', 'add', '%s/30' % guest, 'dev', g)
    run(ip, '-n', ident, 'link', 'set', 'lo', 'up')
    run(ip, '-n', ident, 'link', 'set', g, 'up')
    run(ip, '-n', ident, 'route', 'add', 'default', 'via', str(host))
    # Replies must not follow a range that the tailnet advertises (table 52).
    for pref, dst in ((100, net), (101, transit(cfg))):
        run(ip, '-n', ident, 'rule', 'add', 'to', str(dst), 'lookup', 'main', 'pref', str(pref))
    run(*inside, '/usr/sbin/sysctl', '-qw', 'net.ipv4.ip_forward=1')
    give_up_sooner(ident)


def give_up_sooner(ident):
    """Drop a dead connection in about half a minute instead of 15.

    After the PC sleeps or changes networks, Tailscale keeps using its old
    connection, and stays offline until Linux gives up on it. This covers only
    Tailscale's own connections. Forwarded traffic is not affected.
    """
    run('/usr/sbin/ip', 'netns', 'exec', ident, '/usr/sbin/sysctl', '-qw', 'net.ipv4.tcp_retries2=6', check=False)


def systemctl(*args, **kw):
    return run('/usr/bin/systemctl', *args, timeout=40, **kw)


def daemon(ident):
    return 'dualnet-tailscaled@%s.service' % ident


def space(ident):
    return 'dualnet-net@%s.service' % ident


class Uplink:
    """Renews the internet side when its gateway disappears.

    Hyper-V can move the Default Switch to another range while this VM still
    holds a lease for the old one. The lease alone would not be checked for
    hours.
    """
    def __init__(self, clock=time.monotonic):
        self.clock, self.misses, self.after = clock, 0, 0

    def seen(self, name):
        rows = json.loads(run('/usr/sbin/ip', '-j', '-4', 'route', 'show', 'default', 'dev', name, check=False) or '[]')
        gate = next((r['gateway'] for r in rows if 'gateway' in r), None)
        if not gate:
            return False
        run('/usr/sbin/ip', 'neigh', 'flush', 'to', gate, 'dev', name, check=False)
        run('/usr/bin/ping', '-c1', '-W1', '-I', name, gate, check=False)
        return 'lladdr' in run('/usr/sbin/ip', 'neigh', 'show', 'to', gate, 'dev', name, check=False)

    def check(self, name):
        if self.seen(name):
            self.misses = 0
            return False
        self.misses += 1
        if self.misses < 2 or self.clock() < self.after:
            return False
        self.misses, self.after = 0, self.clock() + 45
        print('The uplink gateway does not answer. Renewing the address.', flush=True)
        run('/usr/bin/networkctl', 'reconfigure', name, check=False)
        return True


# --- Automatic updates ---------------------------------------------------

NIGHT = 4                               # Hours in which an update may also restart the gateway.


def history():
    try:
        return json.loads(UPDATES.read_text())
    except (OSError, ValueError):
        return {}


def at_night(cfg, now):
    plan = cfg.get('updates')
    return bool(plan) and (time.gmtime(now).tm_hour - plan['hour']) % 24 < NIGHT


def update_due(cfg, past, now):
    """Once a night. A PC that sleeps every night updates after three days instead, whenever it is on."""
    plan = cfg.get('updates')
    if not plan or 0 <= now - past.get('tried', 0) < 3600:
        return False
    wait = now - max(past.get('done', 0), plan['since'])
    return wait > 72 * 3600 or (wait > 6 * 3600 and at_night(cfg, now))


def auto_update():
    if update_due(load(), history(), time.time()):
        run('/usr/bin/systemctl', 'start', '--no-block', 'dualnet-update.service')


def newer_kernel():
    """The installed kernel that the next start would use, if it isn't the running one."""
    image = os.path.basename(os.path.realpath('/vmlinuz'))
    return image if image.startswith('vmlinuz-') and image != 'vmlinuz-' + os.uname().release else None


def restart_needed():
    return Path('/run/reboot-required').exists() or bool(newer_kernel())


def refresh_daemons(cfg):
    """The package restarts only its own instance, so the ones here would keep the old program."""
    installed = run('/usr/bin/tailscale', 'version').split()[0]
    for t in cfg['tailnets']:
        version = read_tailnet(t)[0].get('Version')
        if version and version.split('-')[0] != installed:
            systemctl('restart', daemon(t['id']), check=False)


def upgrade(alone):
    """Update Debian and Tailscale. alone means that nobody is waiting, so it may restart the VM at night."""
    past = {**history(), 'tried': int(time.time())}
    write(UPDATES, json.dumps(past), 0o600)
    apt = ('/usr/bin/env', 'DEBIAN_FRONTEND=noninteractive', 'LC_ALL=C', '/usr/bin/apt-get', '-y',
           '-o', 'DPkg::Lock::Timeout=300', '-o', 'Dpkg::Options::=--force-confold')
    try:
        # Without this option apt-get reports success even if a package list could not be read.
        run(*apt, '-o', 'APT::Update::Error-Mode=any', 'update', timeout=900)
        run(*apt, '--with-new-pkgs', 'upgrade', timeout=3000)
        with locked():
            refresh_daemons(load())
    except (OSError, subprocess.SubprocessError) as e:
        write(UPDATES, json.dumps({**past, 'failed': True}), 0o600)
        print('Update failed: %r %s' % (e, getattr(e, 'stderr', '') or ''), file=sys.stderr)
        return 1
    past.update(done=int(time.time()), failed=False)
    kernel = newer_kernel()
    again = alone and at_night(load(), time.time()) and restart_needed() and \
        (not kernel or past.get('kernel') != kernel)   # Once per kernel, in case the VM keeps starting another.
    if again:
        past['kernel'] = kernel
    write(UPDATES, json.dumps(past), 0o600)
    if again:
        systemctl('reboot')
    return 0


def serve():
    uplink = Uplink()
    threading.Thread(target=answer_names, daemon=True).start()
    with contextlib.suppress(OSError, ValueError, KeyError, subprocess.SubprocessError):
        for t in load()['tailnets']:   # For namespaces that an older version created.
            give_up_sooner(t['id'])
    while True:
        for job in (lambda: uplink.check(load()['uplink']), tick, auto_update):
            try:
                job()
            except (OSError, ValueError, KeyError, subprocess.SubprocessError) as e:
                print('Retrying: %s %s' % (e, (getattr(e, 'stderr', '') or '').strip()), flush=True)
        time.sleep(INTERVAL)


def tick():
    with locked():
        sync(load())


# --- Requests from Windows -----------------------------------------------

def find(cfg, req):
    for t in cfg['tailnets']:
        if t['id'] == req.get('id'):
            return t
    raise Refused('That network no longer exists. Refresh and try again.')


def login_url(status):
    url = status.get('AuthURL') or ''
    return url if re.fullmatch(r'https://[A-Za-z0-9.-]+/[A-Za-z0-9/_-]+', url) else None


def op_status(cfg, req):
    live, result = sync(cfg)
    rows = []
    for t in cfg['tailnets']:
        status, routes = live[t['id']]
        me = status.get('Self') or {}
        seen = identity(status)
        rows.append({
            'id': t['id'], 'name': t['name'], 'state': status.get('BackendState'),
            'tailnet': seen['name'] or (t.get('tailnet') or {}).get('name'), 'suffix': dns_suffix(t, status),
            'address': next((ip for ip in me.get('TailscaleIPs') or [] if '.' in ip), None),
            'online': bool(me.get('Online')), 'loginUrl': login_url(status),
            'health': (status.get('Health') or [])[:5],
            'available': sorted(r if '/' in r else r + '/32' for r in routes
                                if any(ipaddress.ip_network(r).subnet_of(p) for p in PRIVATE)),
            'main': t.get('main'), 'subnets': t['subnets'], 'peers': t['peers'],
            'inactive': result[t['id']][1]})
    return {'version': VERSION, 'autoUpdate': bool(cfg.get('updates')), 'tailnets': rows}


def op_inventory(cfg, req):
    t = find(cfg, req)
    status = read_tailnet(t)[0]
    if status.get('BackendState') != 'Running':
        raise Refused('%s is not connected.' % t['name'])
    suffix = identity(status)['suffix']
    rows = []
    for p in (status.get('Peer') or {}).values():
        ip = next((x for x in p.get('TailscaleIPs') or [] if '.' in x), None)
        if ip and not p.get('ShareeNode'):
            dns = (p.get('DNSName') or '').rstrip('.')
            rows.append({'id': p['ID'], 'ip': ip, 'host': p.get('HostName'), 'dns': dns, 'os': p.get('OS'),
                         'online': bool(p.get('Online')),
                         'shared': bool(p.get('AltSharerUserID') or (suffix and dns and not dns.endswith('.' + suffix)))})
    return {'id': t['id'], 'peers': rows}


def op_add(cfg, req):
    name = clean_name(req.get('name'))
    if any(t['name'].lower() == name.lower() for t in cfg['tailnets']):
        raise Refused('That name is already used.')
    used = {t['id'] for t in cfg['tailnets']}
    ident = next(('t%d' % n for n in range(1, MAX_TAILNETS + 1) if 't%d' % n not in used), None)
    if not ident:
        raise Refused('This gateway supports %d networks.' % MAX_TAILNETS)
    if (STATE / ident).exists():
        raise Refused('Old sign-in data exists for this slot. Remove it on the gateway first.')
    cfg['tailnets'].append({'id': ident, 'name': name, 'tailnet': None, 'subnets': [], 'peers': []})
    save(cfg)
    sync(cfg)
    systemctl('enable', '--now', daemon(ident))
    return {'id': ident}


def op_rename(cfg, req):
    t, name = find(cfg, req), clean_name(req.get('name'))
    if any(x is not t and x['name'].lower() == name.lower() for x in cfg['tailnets']):
        raise Refused('That name is already used.')
    t['name'] = name
    save(cfg)
    return {'id': t['id']}


def op_login(cfg, req):
    """Start a browser sign-in and return its link."""
    t = find(cfg, req)
    ident = t['id']
    systemctl('enable', '--now', daemon(ident))
    state = read_tailnet(t)[0].get('BackendState')
    if req.get('change') is True:
        # Another account may reach different machines, so its approvals start empty.
        t.update(tailnet=None, subnets=[], peers=[])
        t.pop('main', None)
        save(cfg)
        sync(cfg)
        tailscale(ident, 'logout', timeout=20, check=False)
    elif state == 'Running':
        return {'id': ident, 'state': state, 'loginUrl': None}
    unit = 'dualnet-login-%s' % ident
    systemctl('stop', unit + '.service', check=False)
    run('/usr/bin/systemd-run', '-q', '--collect', '--unit=' + unit, '--property=RuntimeMaxSec=900',
        '/usr/bin/tailscale', '--socket=/run/dualnet-%s/s' % ident, 'up', '--hostname=' + cfg['hostname'],
        '--accept-routes=true', '--accept-dns=false', '--shields-up')
    for _ in range(40):
        status = read_tailnet(t)[0]
        if status.get('BackendState') == 'Running' or login_url(status):
            return {'id': ident, 'state': status['BackendState'], 'loginUrl': login_url(status)}
        time.sleep(0.5)
    raise Refused('Tailscale did not return a sign-in link. Check the gateway internet connection.')


def op_up(cfg, req):
    t = find(cfg, req)
    if read_tailnet(t)[0].get('BackendState') == 'NeedsLogin':
        raise Refused('%s needs a new sign-in.' % t['name'])
    # No options: Tailscale refuses 'up' with any option unless all settings are repeated.
    with contextlib.suppress(subprocess.TimeoutExpired):
        tailscale(t['id'], 'up', timeout=15)
    return {'id': t['id'], 'connected': sync(cfg)[0][t['id']][0].get('BackendState') == 'Running'}


def op_down(cfg, req):
    t = find(cfg, req)
    tailscale(t['id'], 'down', timeout=22)
    sync(cfg)
    return {'id': t['id']}


def op_remove(cfg, req):
    t = find(cfg, req)
    if req.get('confirm') != t['name']:
        raise Refused('Removal was not confirmed.')
    ident = t['id']
    t.update(subnets=[], peers=[])
    t.pop('main', None)
    save(cfg)
    sync(cfg)              # Withdraw access first, but keep its internet path: signing out needs it.
    signed_out = True
    try:
        tailscale(ident, 'logout', timeout=20)
    except (OSError, subprocess.SubprocessError):
        signed_out = False  # Offline: the user can delete the device in the admin console.
    cfg['tailnets'].remove(t)
    save(cfg)
    sync(cfg)
    systemctl('disable', '--now', daemon(ident), check=False)
    systemctl('stop', space(ident), check=False)
    namespace_down(ident)
    shutil.rmtree(STATE / ident, ignore_errors=True)
    shutil.rmtree(Path('/etc/netns', ident), ignore_errors=True)
    return {'id': ident, 'signedOut': signed_out}


def op_policy(cfg, req):
    wanted = validate(cfg, req.get('networks'))
    for t in cfg['tailnets']:
        t.update(wanted[t['id']])
    save(cfg)
    result = sync(cfg)[1]
    return {'inactive': {k: v[1] for k, v in result.items()}}


def op_main(cfg, req):
    """Choose the subnet that the older commands leave out of their lists."""
    t = find(cfg, req)
    chosen = str(address(req.get('subnet'), ipaddress.IPv4Network))
    if chosen not in read_tailnet(t)[1]:
        raise Refused('%s does not offer %s right now.' % (t['name'], chosen))
    change(cfg, t, subnets=[chosen] + [n for n in t['subnets'] if n not in (chosen, t.get('main'))])
    t['main'] = chosen
    save(cfg)
    return {'id': t['id'], 'inactive': sync(cfg)[1][t['id']][1]}


def change(cfg, t, **new):
    """Replace part of one network's approvals after checking them against all the others."""
    wanted = {x['id']: {'subnets': x['subnets'], 'peers': x['peers']} for x in cfg['tailnets']}
    wanted[t['id']].update(new)
    t.update(validate(cfg, wanted)[t['id']])


def op_updates(cfg, req):
    """Turn automatic updates on or off. hour is when the night starts at the PC, in UTC."""
    if type(req.get('on')) is not bool:
        raise Refused('Choose on or off.')
    if req['on']:
        if type(req.get('hour')) is not int or not 0 <= req['hour'] < 24:
            raise Refused('Invalid hour.')
        cfg['updates'] = {'hour': req['hour'], 'since': int(time.time())}
    else:
        cfg.pop('updates', None)
    save(cfg)
    return {'autoUpdate': req['on']}


def op_maintenance(cfg, req):
    """Read-only, from cached package data."""
    def ask(*args):
        try:
            return subprocess.check_output(args, text=True, timeout=8, env={'LC_ALL': 'C'}, stderr=subprocess.DEVNULL)
        except (OSError, subprocess.SubprocessError):
            return None
    past = history()
    plan = ask('/usr/bin/apt-get', '-s', '--no-remove', '--with-new-pkgs', 'upgrade')
    names = None if plan is None else [n.split(':')[0] for n in re.findall(r'^Inst (\S+)', plan, re.M)]
    policy = ask('/usr/bin/apt-cache', 'policy', 'tailscale') or ''
    def field(label):
        m = re.search(r'^\s*%s: (\S+)' % label, policy, re.M)
        return m[1] if m and m[1] != '(none)' else None
    return {'version': VERSION, 'rebootRequired': restart_needed(),
            'autoUpdate': bool(cfg.get('updates')), 'lastUpdate': past.get('done'), 'updateFailed': bool(past.get('failed')),
            'debianUpdates': None if names is None else sum(n != 'tailscale' for n in names),
            'tailscaleInstalled': field('Installed'), 'tailscaleCandidate': field('Candidate'),
            'tailscaleUpdate': bool(names and 'tailscale' in names)}


OPS = {'status': op_status, 'inventory': op_inventory, 'add': op_add, 'rename': op_rename, 'login': op_login,
       'up': op_up, 'down': op_down, 'remove': op_remove, 'policy': op_policy, 'main': op_main,
       'maintenance': op_maintenance, 'updates': op_updates}


def request(raw):
    try:
        if len(raw) > 65536:
            raise Refused('Request too large.')
        try:
            req = json.loads(raw.decode('utf-8-sig'))
        except ValueError:
            raise Refused('Invalid request.') from None
        if not isinstance(req, dict) or not isinstance(req.get('op'), str) or req['op'] not in OPS:
            raise Refused('Unsupported DualNet operation.')
        with locked():
            return {'ok': True, **OPS[req['op']](load(), req)}
    except Refused as e:
        return {'ok': False, 'error': str(e)}
    except (OSError, ValueError, KeyError, subprocess.SubprocessError) as e:
        print('Request failed: %r %s' % (e, getattr(e, 'stderr', '')), file=sys.stderr)
        return {'ok': False, 'error': 'The gateway could not finish that. Check its status and try again.'}


# --- Commands of the single-network desktop -------------------------------

def old_policy(cfg, t, raw):
    try:
        lines = raw.decode('ascii').splitlines()
    except ValueError:
        raise Refused('Invalid policy.') from None
    if len(raw) > 65536 or len(lines) < 2 or lines[-1] != 'END':
        raise Refused('Incomplete policy.')
    kind, rows = lines[0], [x for x in lines[1:-1] if x]
    if kind == 'DUALNET-LANS-1':
        main = [t['main']] if t.get('main') else []
        if not set(rows) <= read_tailnet(t)[1]:
            raise Refused('Only subnets that the network offers now can be allowed.')
        change(cfg, t, subnets=main + [n for n in rows if n not in main])
    elif kind == 'DUALNET-V2':
        port = r'(-|[0-9]{1,5}(?:,[0-9]{1,5})*)'
        peers = []
        for row in rows:
            m = re.fullmatch(r'([A-Za-z0-9_-]{1,80})\t([0-9.]{7,15})\t' + port + r'\t' + port, row)
            if not m:
                raise Refused('Invalid device.')
            tcp, udp = [[] if x == '-' else [int(n) for n in x.split(',')] for x in m.group(3, 4)]
            peers.append({'id': m[1], 'ip': m[2], 'tcp': tcp, 'udp': udp})
        change(cfg, t, peers=peers)
    else:
        raise Refused('Unsupported policy.')
    save(cfg)
    sync(cfg)
    return 'Gateway policy updated.'


def old_command(cfg, command, raw=b''):
    """Answer one older command for the network that holds the main subnet."""
    if command == 'maintenance':
        report = op_maintenance(cfg, {})
        return json.dumps({**report, 'helperVersion': OLD_API, 'gatewayVersion': report['version']})
    if not cfg['tailnets']:
        raise Refused('No network has been added yet.')
    t = next((x for x in cfg['tailnets'] if x.get('main')), cfg['tailnets'][0])
    if command == 'policy':
        return old_policy(cfg, t, raw)
    if command == 'connection-check':
        return 'OK'
    if command in ('connection-up', 'connection-down'):
        (op_up if command == 'connection-up' else op_down)(cfg, {'id': t['id']})
        return 'OK'
    status, routes = read_tailnet(t)
    if status.get('BackendState') == 'Unavailable':
        raise Refused('%s is not running.' % t['name'])
    if command == 'inventory':
        return json.dumps(status)
    return json.dumps([{'dst': n, 'dev': 'tailscale0'} for n in sorted(routes)])


OLD_COMMANDS = ('inventory', 'networks', 'policy', 'connection-up', 'connection-down', 'connection-check', 'maintenance')


def old_request(command, read):
    """Return (succeeded, text). Only 'policy' reads input, because the others may leave it open."""
    try:
        if command not in OLD_COMMANDS:
            raise Refused('Unsupported DualNet operation.')
        raw = read() if command == 'policy' else b''
        with locked():
            return True, old_command(load(), command, raw)
    except Refused as e:
        return False, str(e)
    except (OSError, ValueError, KeyError, subprocess.SubprocessError) as e:
        print('Request failed: %r %s' % (e, getattr(e, 'stderr', '')), file=sys.stderr)
        return False, 'The gateway could not finish that. Check its status and try again.'


# --- Installation --------------------------------------------------------

SERVICES = {
    'dualnet-gateway.service': '''[Unit]
Description=DualNet gateway routing
After=network.target
[Service]
ExecStart=/usr/local/sbin/dualnet-gateway serve
Restart=always
RestartSec=5
[Install]
WantedBy=multi-user.target
''',
    'dualnet-net@.service': '''[Unit]
Description=DualNet network space %i
[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=/usr/local/sbin/dualnet-gateway net-up %i
ExecStop=/usr/local/sbin/dualnet-gateway net-down %i
''',
    'dualnet-tailscaled@.service': '''[Unit]
Description=DualNet Tailscale instance %i
Requires=dualnet-net@%i.service
After=dualnet-net@%i.service network-online.target
Wants=network-online.target
[Service]
Type=notify
NotifyAccess=all
StateDirectory=dualnet/%i
StateDirectoryMode=0700
RuntimeDirectory=dualnet-%i
ExecStart=/usr/sbin/ip netns exec %i /usr/sbin/tailscaled --statedir=/var/lib/dualnet/%i --state=/var/lib/dualnet/%i/tailscaled.state --socket=/run/dualnet-%i/s --tun=tailscale0 --port=0
Restart=on-failure
RestartSec=3
[Install]
WantedBy=multi-user.target
''',
    'dualnet-update.service': '''[Unit]
Description=DualNet automatic update
After=network-online.target
[Service]
Type=oneshot
ExecStart=/usr/local/sbin/dualnet-gateway upgrade alone
''',
    'dualnet-finalize.service': '''[Unit]
Description=DualNet removal of first-boot secrets
After=cloud-final.service
[Service]
Type=oneshot
ExecStart=/usr/local/sbin/dualnet-gateway finalize
'''}


def interface(raw):
    if not re.fullmatch('[a-zA-Z0-9_.-]{1,15}', raw):
        raise Refused('Invalid interface name.')
    return raw


def install(uplink, lan, gate, hostname, key):
    """Install or reinstall. Existing tailnets and approvals are kept."""
    gate = address(gate, ipaddress.IPv4Address)
    net = ipaddress.ip_interface('%s/30' % gate).network
    if gate != net[2] or not any(gate in p for p in PRIVATE):
        raise Refused('Use the second address of a private /30 for the gateway.')
    if not re.fullmatch('[a-z0-9]([a-z0-9-]{0,40}[a-z0-9])?', hostname):
        raise Refused('Invalid device name.')
    if not re.fullmatch(r'ssh-ed25519 [A-Za-z0-9+/]{68}', key):
        raise Refused('Invalid public key.')
    if Path('/usr/local/sbin/dualnet-home').exists():
        raise Refused('This VM runs the older single-network gateway. Use a new VM.')
    import pwd
    user = pwd.getpwnam(USER)
    cfg = load() if CONFIG.exists() else {'tailnets': []}
    cfg.update(uplink=interface(uplink), transit=interface(lan), gate=str(gate), host=str(net[1]), hostname=hostname)
    CONFIG.parent.mkdir(mode=0o755, exist_ok=True)
    STATE.mkdir(mode=0o700, exist_ok=True)
    save(cfg)
    ssh = Path(user.pw_dir, '.ssh')
    ssh.mkdir(mode=0o700, exist_ok=True)
    keys = ssh / 'authorized_keys'
    old = keys.read_text().splitlines() if keys.exists() else []
    line = 'from="%s",restrict,command="sudo -n %s request" %s DualNet-Gateway' % (net[1], PROGRAM, key)
    write(keys, '\n'.join([x for x in old if x.strip() and not x.endswith(' DualNet-Gateway')] + [line]) + '\n', 0o600)
    for path in (ssh, keys):
        os.chown(path, user.pw_uid, user.pw_gid)
    deploy()


def deploy():
    """Put this version of the program in place. Also used alone to update it."""
    load()
    write(PROGRAM, Path(__file__).read_text(), 0o755)
    for name, text in SERVICES.items():
        write(UNITS / name, MARK + '\n' + text, 0o644)
    rule = MARK + '\nDefaults!%s env_keep += "SSH_ORIGINAL_COMMAND"\n%s ALL=(root) NOPASSWD: %s request\n' % (
        PROGRAM, USER, PROGRAM)
    run('/usr/sbin/visudo', '-cf', '-', data=rule)
    write(SUDOERS, rule, 0o440)
    # The packaged instance would share the host's routes, so it stays off.
    systemctl('disable', '--now', 'tailscaled.service', check=False)
    systemctl('mask', 'tailscaled.service', check=False)
    systemctl('daemon-reload')
    systemctl('enable', 'dualnet-gateway.service')
    systemctl('restart', 'dualnet-gateway.service')
    systemctl('start', '--no-block', 'dualnet-finalize.service')
    print('DualNet gateway %s installed.' % VERSION)


def finalize():
    """First boot leaves copies of the SSH host key in cloud-init's cache."""
    base = Path('/var/lib/cloud')
    if Path('/etc/cloud').is_dir():
        Path('/etc/cloud/cloud-init.disabled').touch()
    for path in [*base.glob('instances/*'), *base.glob('seed/*'), base / 'instance', Path('/run/cloud-init')]:
        if path.is_symlink() or path.is_file():
            path.unlink()
        elif path.is_dir():
            shutil.rmtree(path)
    write(STATE / 'ready', VERSION + '\n', 0o644)


def main(args):
    if os.geteuid():
        raise SystemExit('Requires root')
    mode, rest = (args or [''])[0], args[1:]
    if mode == 'request' and not rest:
        old = os.environ.get('SSH_ORIGINAL_COMMAND', '').strip()
        if old:
            good, text = old_request(old, lambda: sys.stdin.buffer.read(65537))
            print(text, file=sys.stdout if good else sys.stderr)
            return 0 if good else 1
        answer = request(sys.stdin.buffer.read(65537))
        print(json.dumps(answer))
        return 0 if answer['ok'] else 1
    if mode == 'serve' and not rest:
        serve()
    elif mode in ('net-up', 'net-down') and len(rest) == 1 and re.fullmatch('t[1-8]', rest[0]):
        namespace_up(load(), rest[0]) if mode == 'net-up' else namespace_down(rest[0])
    elif mode == 'finalize' and not rest:
        finalize()
    elif mode == 'update' and not rest:
        deploy()
    elif mode == 'upgrade' and rest in ([], ['alone']):
        return upgrade(bool(rest))
    elif mode == 'install' and len(rest) == 5:
        try:
            install(*rest)
        except Refused as e:
            raise SystemExit(str(e))
    else:
        raise SystemExit('Unknown action')
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv[1:]))
