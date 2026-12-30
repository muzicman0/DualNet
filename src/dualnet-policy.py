#!/usr/bin/python3 -I
import os,sys,subprocess,runpy,stat,tempfile,re,json
from pathlib import Path
helper=Path('/usr/local/sbin/dualnet-policy')
engine=Path('/usr/local/sbin/dualnet-devices')
sudoers=Path('/etc/sudoers.d/dualnet-policy')
marker='# DualNet restricted policy v1'
def check(path):
    st=path.lstat()
    if not stat.S_ISREG(st.st_mode) or st.st_uid!=0 or st.st_mode & 0o022:
        raise ValueError('Untrusted file '+str(path))
def write_atomic(path,data,mode):
    with tempfile.NamedTemporaryFile(dir=path.parent,delete=False) as f:
        f.write(data)
        os.fchmod(f.fileno(),mode)
    os.replace(f.name,path)
def validate(raw):
    if len(raw)>65536: raise ValueError('Policy too large')
    text=raw.decode('ascii')
    lines=text.splitlines()
    if not lines or lines[0] not in ('DUALNET-V1','DUALNET-V2') or lines[-1]!='END' or len(lines)>258:
        raise ValueError('Incomplete policy')
    port=r'(?:-|[0-9]{1,5}(?:,[0-9]{1,5}){0,31})'
    pattern=r'[A-Za-z0-9_-]{1,80}\t100\.\d{1,3}\.\d{1,3}\.\d{1,3}\t'+port
    if lines[0]=='DUALNET-V2':pattern+=r'\t'+port
    for line in lines[1:-1]:
        if not re.fullmatch(pattern,line): raise ValueError('Invalid entry')
    return ''.join(x+'\n' for x in lines[1:-1])
def connection(raw):
    if raw in (b'connection-up',b'connection-down',b'connection-check'):
        if raw!=b'connection-check':
            args=['up'] if raw==b'connection-up' else ['down']
            subprocess.run(['/usr/bin/tailscale']+args,check=True,timeout=22,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        print('OK')
        return True
    return False
def apply():
    import fcntl
    raw=sys.stdin.buffer.read(65537)
    if connection(raw):return
    if raw.splitlines()[:1]==[b'DUALNET-LANS-1']:
        lines=raw.decode('ascii').splitlines()
        if len(raw)>2048 or lines[-1]!='END':raise ValueError('Incomplete subnet policy')
        target=Path('/usr/local/sbin/dualnet-subnets')
        check(target)
        runpy.run_path(str(target))['sync']('\n'.join(lines[1:-1]))
        return
    text=validate(raw)
    oldclient=raw.startswith(b'DUALNET-V1')
    check(engine)
    with open('/run/dualnet-devices.lock','w') as lock:
        fcntl.flock(lock,fcntl.LOCK_EX)
        mod=runpy.run_path(str(engine))
        if mod['cfg'].exists() and sys.stdin is not None and oldclient:
            if any(len(row.split('\t'))==4 for row in mod['cfg'].read_text().splitlines()): raise ValueError('Use the UDP-capable client')
        mod['sync'](text,True)
        write_atomic(mod['cfg'],text.encode('ascii'),0o600)
    print('Gateway policy updated.')
def setup():
    if os.environ.get('SUDO_USER')!='dualnet':raise ValueError('Run as dualnet using sudo')
    check(engine)
    if sudoers.exists() and not sudoers.read_text().startswith(marker):raise ValueError('Name in use')
    if helper.exists() and marker not in helper.read_text():raise ValueError('Helper name in use')
    rule=marker+'\ndualnet ALL=(root) NOPASSWD: /usr/local/sbin/dualnet-policy apply\n'
    subprocess.run(['/usr/sbin/visudo','-cf','-'],input=rule,text=True,check=True)
    write_atomic(helper,Path(__file__).read_bytes(),0o755)
    write_atomic(sudoers,rule.encode(),0o440)

def maintenance():
    """Read-only status. Runs as the SSH user and uses cached APT metadata."""
    def apt(*args):
        try:
            return subprocess.check_output(args, text=True, timeout=6,
                                           env={'LC_ALL':'C'}, stderr=subprocess.DEVNULL)
        except (OSError, subprocess.SubprocessError):
            return None

    packages = apt('/usr/bin/apt-get', '-s', '--no-remove', 'upgrade')
    upgrades = None if packages is None else re.findall(r'^Inst (\S+)', packages, re.M)
    policy = apt('/usr/bin/apt-cache', 'policy', 'tailscale')
    installed = re.search(r'^\s*Installed: ([^\s]+)', policy or '', re.M)
    candidate = re.search(r'^\s*Candidate: ([^\s]+)', policy or '', re.M)
    running_kernel = os.uname().release
    next_kernel = Path('/vmlinuz').resolve().name
    kernel_pending = (Path('/vmlinuz').is_file() and next_kernel.startswith('vmlinuz-')
                      and next_kernel != 'vmlinuz-' + running_kernel)
    print(json.dumps({
        'helperVersion': '0.7.0',
        'rebootRequired': Path('/run/reboot-required').exists(),
        'runningKernel': running_kernel,
        'differentBootKernel': kernel_pending,
        'bootKernel': next_kernel.removeprefix('vmlinuz-') if kernel_pending else None,
        'debianUpdates': (sum(package.split(':')[0] != 'tailscale' for package in upgrades)
                          if upgrades is not None else None),
        'tailscaleInstalled': installed[1] if installed and installed[1] != '(none)' else None,
        'tailscaleCandidate': (candidate[1] if candidate and candidate[1] != '(none)' else None),
        'tailscaleUpdate': bool(upgrades is not None and
                               any(package.split(':')[0] == 'tailscale' for package in upgrades)),
    }))

def main(mode):
    if mode=='dispatch':
        cmd=os.environ.get('SSH_ORIGINAL_COMMAND','')
        if cmd=='maintenance':
            maintenance()
            return
        if cmd=='networks' and Path('/usr/local/sbin/dualnet-subnets').exists():
            os.execv('/usr/sbin/ip',['ip','-j','-4','route','show','table','52'])
        if cmd in ('connection-up','connection-down','connection-check'):
            subprocess.run(['/usr/bin/sudo','-n',str(helper),'apply'],input=cmd.encode('ascii'),check=True)
            return
        if cmd=='inventory': os.execv('/usr/bin/tailscale',['tailscale','status','--json'])
        if cmd=='policy': os.execv('/usr/bin/sudo',['sudo','-n',str(helper),'apply'])
        raise SystemExit('Unsupported DualNet operation')
    if os.geteuid()!=0:raise SystemExit('Requires sudo')
    if mode=='setup':setup()
    elif mode=='apply':apply()
    elif mode=='remove':
        check(sudoers)
        if not sudoers.read_text().startswith(marker): raise ValueError('Unexpected sudoers file')
        sudoers.unlink()
        helper.unlink()
    else:raise SystemExit('Unknown action')
if __name__=='__main__':main(sys.argv[1])
