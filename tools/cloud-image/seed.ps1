param([string]$W)
$ErrorActionPreference='Stop'
$null=New-Item -ItemType Directory -Force "$W\seed","$W\key"
foreach($k in 'login','host'){ if(!(Test-Path "$W\key\$k")){ & ssh-keygen.exe -q -t ed25519 -N '""' -C "proof-$k" -f "$W\key\$k"; if($LASTEXITCODE){throw 'keygen'} } }
$login=(Get-Content "$W\key\login.pub" -Raw).Trim(); $hpub=(Get-Content "$W\key\host.pub" -Raw).Trim()
$hkey=((Get-Content "$W\key\host") | ForEach-Object {"    $_"}) -join "`n"
"172.30.77.2 "+(($hpub -split ' ')[0..1] -join ' ') | Set-Content "$W\key\known_hosts"
function Save($n,$x){[IO.File]::WriteAllText("$W\seed\$n",($x -replace "`r",''),[Text.UTF8Encoding]::new($false))}
Save 'meta-data' "instance-id: dualnet-proof-1`nlocal-hostname: dualnet-proof`n"
Save 'network-config' @"
version: 2
ethernets:
  uplink:
    match: {macaddress: "00:15:5d:77:00:01"}
    set-name: uplink
    dhcp4: true
    dhcp6: false
  transit:
    match: {macaddress: "00:15:5d:77:00:02"}
    set-name: transit
    dhcp4: false
    dhcp6: false
    addresses: [172.30.77.2/30]
"@
Save 'user-data' @"
#cloud-config
users:
  - name: dualnet
    shell: /bin/bash
    lock_passwd: true
    sudo: "ALL=(ALL) NOPASSWD:ALL"
    ssh_authorized_keys: ["$login"]
disable_root: true
ssh_pwauth: false
ssh_deletekeys: true
ssh_keys:
  ed25519_private: |
$hkey
  ed25519_public: $hpub
write_files:
  - path: /usr/local/sbin/dualnet-firstboot
    permissions: '0755'
    content: |
      #!/bin/bash
      set -euo pipefail
      export DEBIAN_FRONTEND=noninteractive
      base=https://pkgs.tailscale.com/stable/debian
      curl -fsSL --retry 5 --retry-connrefused `$base/trixie.noarmor.gpg -o /usr/share/keyrings/tailscale-archive-keyring.gpg
      curl -fsSL --retry 5 `$base/trixie.tailscale-keyring.list -o /etc/apt/sources.list.d/tailscale.list
      apt-get update
      apt-get install -y nftables tailscale
      systemctl enable --now tailscaled
      cut -d' ' -f1 /proc/uptime > /var/lib/dualnet-ready
  - path: /usr/local/sbin/dualnet-uplink-check
    permissions: '0755'
    content: |
      #!/bin/bash
      # Renew the uplink when its gateway stops answering at the link layer.
      seen() {
        gw=`$(ip -4 route show default dev uplink | awk 'NR==1{print `$3}')
        [[ -n `$gw ]] || return 1
        ip neigh flush to "`$gw" dev uplink 2>/dev/null
        ping -c1 -W1 -I uplink "`$gw" >/dev/null 2>&1
        ip neigh show to "`$gw" dev uplink | grep -q lladdr
      }
      for n in 1 2 3; do seen && exit 0; sleep 2; done
      echo "uplink gateway missing; renewing address"
      networkctl reconfigure uplink
  - path: /etc/systemd/system/dualnet-uplink-check.service
    content: |
      [Service]
      Type=oneshot
      ExecStart=/usr/local/sbin/dualnet-uplink-check
  - path: /etc/systemd/system/dualnet-uplink-check.timer
    content: |
      [Timer]
      OnBootSec=20s
      OnUnitActiveSec=20s
      AccuracySec=1s
      [Install]
      WantedBy=timers.target
runcmd:
  - [systemctl, daemon-reload]
  - [systemctl, enable, --now, dualnet-uplink-check.timer]
  - [/usr/local/sbin/dualnet-firstboot]
"@
# Build the ISO with Windows' built-in IMAPI2
Add-Type -TypeDefinition @"
using System;using System.IO;using System.Runtime.InteropServices;using System.Runtime.InteropServices.ComTypes;
public static class IsoOut{public static void Save(object s,string p,int block,int total){IStream i=(IStream)s;byte[] b=new byte[block];IntPtr n=Marshal.AllocHGlobal(4);
try{using(FileStream o=File.Create(p)){for(int k=0;k<total;k++){i.Read(b,block,n);o.Write(b,0,Marshal.ReadInt32(n));}}}finally{Marshal.FreeHGlobal(n);}}}
"@
$fs=New-Object -ComObject IMAPI2FS.MsftFileSystemImage
$fs.FileSystemsToCreate=3; $fs.VolumeName='CIDATA'
$fs.Root.AddTree("$W\seed",$false)
$r=$fs.CreateResultImage()
[IsoOut]::Save($r.ImageStream,"$W\seed.iso",$r.BlockSize,$r.TotalBlocks)
"seed.iso $((Get-Item "$W\seed.iso").Length) bytes"
