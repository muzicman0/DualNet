"""No root access required. No actual nftables or network calls."""
import runpy,pathlib,re,json
P=pathlib.Path
ls=runpy.run_path('src/lans.py')
api=ls['routes'].__globals__
network=ls['net']
blocked=[network('192.168.44.0/24'),network('172.29.239.0/30')]
nets=ls['parse']('10.16.0.0/16\n10.20.32.0/24\n',blocked)
assert len(nets)==2
for raw in ['8.8.8.0/24','10.0.1.0/16','192.168.44.0/25','172.29.239.0/24','100.64.0.0/10','10.0.0.0/8\n10.16.0.0/16','0.0.0.0/0','10.0.0.0/8;invalid']:
    try:ls['parse'](raw,blocked)
    except ValueError:continue
    raise AssertionError(raw)
api['run']=lambda *a: json.dumps([{'dst':str(n),'dev':'tailscale0'} for n in nets]+[{'dst':'100.100.100.100','dev':'tailscale0'},{'dst':'192.168.2.0/24','dev':'eth0'}])
assert ls['routes']()==set(nets)
rules=ls['rules']('172.29.239.1','eth1',nets,True)
assert '10.16.0.1-10.16.255.254' in rules and '10.20.32.1-10.20.32.254' in rules
assert 'ct state established,related' in rules and 'ip saddr 172.29.239.1' in rules
assert ls['rules']('172.29.239.1','eth1',[],False).strip()=='flush set inet dualnet_home dn_extra_lans'
source=P('src/home.check').read_text().replace('@IFACE@','eth1')
match=re.search(r'iifname "([a-zA-Z0-9_-]+)" oifname "tailscale0" ip saddr ([\d.]+) ip daddr ([\d./]+) tcp dport',source)
assert match.groups()==('eth1','172.29.239.1','192.168.44.0/24')
for file in ('devices.check','dualnet-policy.py'):
    code=P('src',file).read_text(encoding='utf-8-sig')
    compile(code,file,'exec')
print('Secondary route, filtering, overlap, nft generation, template and syntax checks passed.')

from unittest.mock import patch
connection=runpy.run_path('src/dualnet-policy.py')['connection']
with patch('subprocess.run') as execute:
    assert not connection(b'connection-up --reset')
    assert not connection(b'connection-down\\n')
    assert connection(b'connection-check')
    execute.assert_not_called()
    for action in ('up','down'):
        assert connection(('connection-'+action).encode())
        assert execute.call_args.args[0]==['/usr/bin/tailscale',action]
    assert execute.call_count==2
print('Restricted gateway controls passed.')
