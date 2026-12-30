#!/usr/bin/python3
import json,subprocess,sys,ipaddress,re,os,shutil,pathlib,tempfile
P=pathlib.Path
app=P('/usr/local/sbin/dualnet-devices')
cfg=P('/etc/dualnet-devices.tsv')
base=P('/etc/systemd/system')
unit='dualnet-devices'
def run(*args,data=None):
    return subprocess.run(args,input=data,text=True,stdout=subprocess.PIPE,check=True).stdout
def parse(text):
    result={}
    for line in text.splitlines():
        if not line.strip(): continue
        fields=line.split('\t')
        if len(fields)==3: fields.append('-')
        ident,ip,ports,udp=fields
        addr=ipaddress.IPv4Address(ip)
        if not re.fullmatch('[a-zA-Z0-9_-]{1,80}',ident) or addr not in ipaddress.ip_network('100.64.0.0/10') or ip.startswith(('100.100.100.','100.100.0.','100.115.92.','100.115.93.')) or ip=='@SELF@' or ip in result: raise ValueError('Invalid or reserved peer')
        def numbers(raw):
            if raw=='-': return set()
            nums={int(v) for v in raw.split(',')}
            if min(nums)<1 or max(nums)>65535 or len(nums)>32: raise ValueError('Invalid ports')
            return nums
        result[ip]=(ident,numbers(ports),numbers(udp))
        if not any(result[ip][1:]): raise ValueError('Choose at least one port')
    return result
def active(entries,status,proto=1):
    if status.get('BackendState')!='Running' or '@SELF@' not in status['Self']['TailscaleIPs']: raise ValueError('Check gateway identity')
    peers={(p['ID'],ip) for p in status['Peer'].values() for ip in p.get('TailscaleIPs',[])}
    return [ip+' . '+str(n) for ip,item in entries.items() if (item[0],ip) in peers for n in sorted(item[proto])]
def sync(text,strict=False):
    entries=parse(text)
    status=json.loads(run('/usr/bin/tailscale','status','--json')) if entries else None
    pairs=active(entries,status) if entries else []
    udp=active(entries,status,2) if entries else []
    if strict and len(pairs)+len(udp)!=sum(len(v[1])+len(v[2]) for v in entries.values()): raise ValueError('Peer identity changed. Refresh first.')
    if not re.search(r'\bset dn_devices_v1\s*\{',run('/usr/sbin/nft','list','table','inet','dualnet_home')):
        run('/usr/sbin/nft','-f','-',data="""create set inet dualnet_home dn_devices_v1 { type ipv4_addr . inet_service; flags timeout; timeout 5m; }
add rule inet dualnet_home guard iifname "eth1" oifname "tailscale0" ip saddr @HOST@ ip daddr . tcp dport @dn_devices_v1 tcp flags & (syn | rst) == syn tcp option maxseg size > 1200 tcp option maxseg size set 1200
add rule inet dualnet_home guard iifname "tailscale0" oifname "eth1" ip daddr @HOST@ ip saddr . tcp sport @dn_devices_v1 tcp flags & (syn | rst) == syn tcp option maxseg size > 1200 tcp option maxseg size set 1200
add rule inet dualnet_home guard iifname "eth1" oifname "tailscale0" ip saddr @HOST@ ip daddr . tcp dport @dn_devices_v1 ct state new,established counter accept
add rule inet dualnet_home guard iifname "tailscale0" oifname "eth1" ip daddr @HOST@ ip saddr . tcp sport @dn_devices_v1 ct state established counter accept
add rule inet dualnet_home natout iifname "eth1" oifname "tailscale0" ip saddr @HOST@ ip daddr . tcp dport @dn_devices_v1 counter masquerade
""")
    batch=''
    if not re.search(r'\bset dn_udp_v2\s*\{',run('/usr/sbin/nft','list','table','inet','dualnet_home')):
        batch="""create set inet dualnet_home dn_udp_v2 { type ipv4_addr . inet_service; flags timeout; timeout 5m; }
add rule inet dualnet_home guard iifname "eth1" oifname "tailscale0" ip saddr @HOST@ ip daddr @RANGE@ udp dport 1-65535 ct state new,established counter accept comment "DualNet UDP LAN"
add rule inet dualnet_home guard iifname "eth1" oifname "tailscale0" ip saddr @HOST@ ip daddr . udp dport @dn_udp_v2 ct state new,established counter accept
add rule inet dualnet_home guard iifname "tailscale0" oifname "eth1" ip daddr @HOST@ ip saddr . udp sport @dn_udp_v2 ct state established counter accept
add rule inet dualnet_home natout iifname "eth1" oifname "tailscale0" ip saddr @HOST@ ip daddr . udp dport @dn_udp_v2 counter masquerade
"""
    for name,items in [('dn_devices_v1',pairs),('dn_udp_v2',udp)]:
        batch+='flush set inet dualnet_home '+name+'\n'
        if items: batch+='add element inet dualnet_home '+name+' { '+', '.join(items)+' }\n'
    run('/usr/sbin/nft','-f','-',data=batch)
def main():
    import fcntl
    if os.geteuid(): raise SystemExit('Requires sudo')
    lock=open('/run/dualnet-devices.lock','w')
    fcntl.flock(lock,fcntl.LOCK_EX)
    if sys.argv[1]=='sync':
        sync(cfg.read_text())
        return
    text=P(sys.argv[1]).read_text(encoding='utf-8-sig')
    svc=base/(unit+'.service')
    timer=base/(unit+'.timer')
    for file in (app,cfg,svc,timer):
        if file.exists() and not (cfg.exists() and svc.exists() and 'Description=DualNet devices v1' in svc.read_text()): raise ValueError('Existing file: '+str(file))
    sync(text,True)
    if not app.exists():
        shutil.copyfile(__file__,app)
        app.chmod(0o755)
    with tempfile.NamedTemporaryFile(dir='/etc',mode='w',delete=False) as f: f.write(text)
    os.replace(f.name,cfg)
    svc.write_text('[Unit]\nDescription=DualNet devices v1\nAfter=dualnet-home.service tailscaled.service\n[Service]\nType=oneshot\nExecStart=/usr/bin/python3 -I /usr/local/sbin/dualnet-devices sync\nTimeoutStartSec=40\n')
    timer.write_text('[Timer]\nOnActiveSec=15s\nOnUnitActiveSec=60s\nAccuracySec=5s\n[Install]\nWantedBy=timers.target\n')
    run('/usr/bin/systemctl','daemon-reload')
    run('/usr/bin/systemctl','enable','--now',unit+'.timer')
    print('Gateway policy updated.')
if __name__=='__main__':main()
