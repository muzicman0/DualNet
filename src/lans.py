"""Restricted RFC1918 subnet policy for a dedicated DualNet gateway."""
import ipaddress,sys,os,subprocess,pathlib,json,tempfile
P=pathlib.Path
program=P('/usr/local/sbin/dualnet-subnets')
state=P('/etc/dualnet-subnets.conf')
settings=P('/etc/dualnet-subnets.base')
net=ipaddress.IPv4Network
private=[net(x) for x in ('10.0.0.0/8','172.16.0.0/12','192.168.0.0/16')]
def allowed(x):
    return 8<=x.prefixlen<=30 and any(x.subnet_of(p) for p in private)
def parse(text,exclude):
    rows=[net(line) for line in text.splitlines() if line]
    if len(rows)>32:raise ValueError('Maximum 32 additional subnets')
    for i,r in enumerate(rows):
        if not allowed(r) or any(r.overlaps(other) for other in exclude+rows[:i]):raise ValueError('Invalid, overlapping or reserved subnet')
    return rows
def run(*args,data=None):
    return subprocess.run(args,input=data,text=True,stdout=subprocess.PIPE,check=True,timeout=12).stdout
def routes():
    result=set()
    for r in json.loads(run('/usr/sbin/ip','-j','-4','route','show','table','52')):
        if r.get('dev')!='tailscale0' or 'dst' not in r or '/' not in r['dst']:continue
        n=net(r['dst'])
        if allowed(n):result.add(n)
    return result
def write(path,content,mode=0o600):
    with tempfile.NamedTemporaryFile(dir=path.parent,delete=False) as f:
        f.write(content);os.fchmod(f.fileno(),mode)
    os.replace(f.name,path)
def rules(host,iface,active,init):
    import re
    if not re.fullmatch('[a-zA-Z0-9_-]+',iface):raise ValueError('Invalid interface')
    addr=str(ipaddress.IPv4Address(host))
    name='dn_extra_lans'
    out='iifname "'+iface+'" oifname "tailscale0" ip saddr '+addr+' ip daddr @'+name
    back='iifname "tailscale0" oifname "'+iface+'" ip daddr '+addr+' ip saddr @'+name
    lines=[]
    if init:
        lines.append('create set inet dualnet_home '+name+' { type ipv4_addr; flags interval,timeout; timeout 5m; }')
        guard='add rule inet dualnet_home guard '
        for path in (out,back):
            lines.append(guard+path+' tcp flags & (syn | rst) == syn tcp option maxseg size > 1200 tcp option maxseg size set 1200')
        lines += [guard+out+' meta l4proto { tcp, udp } ct state new,established counter accept',
                  guard+out+' icmp type echo-request counter accept',
                  guard+back+' ct state established,related counter accept',
                  'add rule inet dualnet_home natout '+out+' counter masquerade']
    lines.append('flush set inet dualnet_home '+name)
    if active:
        ranges=', '.join(str(n.network_address+1)+'-'+str(n.broadcast_address-1) for n in active)
        lines.append('add element inet dualnet_home '+name+' { '+ranges+' }')
    return '\n'.join(lines)+'\n'
def sync(raw=None):
    import fcntl
    with open('/run/dualnet-subnets.lock','w') as lock:
        fcntl.flock(lock,fcntl.LOCK_EX)
        host,iface,home=settings.read_text().splitlines()
        req=parse(raw if raw is not None else state.read_text(),[net(home),net(host+'/30',strict=False)])
        known=routes() if req else set()
        if raw is not None and not set(req)<=known:raise ValueError('Only exact active gateway routes are supported')
        active=[n for n in req if n in known]
        table=run('/usr/sbin/nft','list','table','inet','dualnet_home')
        if 'policy drop' not in table:raise ValueError('Home firewall unavailable')
        run('/usr/sbin/nft','-f','-',data=rules(host,iface,active,'set dn_extra_lans {' not in table))
        if raw is not None:write(state,''.join(str(n)+'\n' for n in req).encode())
def install():
    import re
    engine=P('/usr/local/sbin/dualnet-home').read_text()
    m=re.search(r'iifname "([a-zA-Z0-9_-]+)" oifname "tailscale0" ip saddr ([\d.]+) ip daddr ([\d./]+) tcp dport',engine)
    if not m:raise ValueError('Unrecognized DualNet gateway')
    iface,host,home=m.groups()
    if not allowed(net(home)):raise ValueError('Unexpected primary LAN')
    write(settings,(host+'\n'+iface+'\n'+home+'\n').encode())
    if not state.exists():write(state,b'')
    write(program,P(__file__).read_bytes(),0o755)
    base=P('/etc/systemd/system')
    write(base/'dualnet-subnets.service',b'[Unit]\nDescription=DualNet additional LANs\nAfter=dualnet-home.service tailscaled.service\n[Service]\nType=oneshot\nExecStart=/usr/bin/python3 -I /usr/local/sbin/dualnet-subnets sync\n',0o644)
    write(base/'dualnet-subnets.timer',b'[Timer]\nOnActiveSec=15s\nOnUnitActiveSec=60s\nAccuracySec=5s\n[Install]\nWantedBy=timers.target\n',0o644)
    sync()
    run('/usr/bin/systemctl','daemon-reload')
    run('/usr/bin/systemctl','enable','--now','dualnet-subnets.timer')
    policy=P(__file__).with_name('dualnet-policy.py')
    run('/usr/bin/python3','-I',str(policy),'setup')
if __name__=='__main__':
    if os.geteuid():raise SystemExit('Use sudo')
    if sys.argv[1]=='sync':sync()
    elif sys.argv[1]=='install':install()
    else:raise SystemExit('Unsupported command')
