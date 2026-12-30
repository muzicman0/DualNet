#!/bin/bash
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
cd "$(dirname "$0")"
[[ $EUID == 0 && $SUDO_USER == dualnet ]] || exit 1
. /etc/os-release
[[ $ID == debian && $VERSION_CODENAME == trixie ]] || { echo 'Use Debian 13 amd64.'; exit 1; }
wan=$(ip -4 route show default | awk 'NR==1{print $5}')
iface=$(ip -o -4 addr | awk '$4=="@GATE@/30" {print $2}')
[[ -n $wan && $iface =~ ^[a-zA-Z0-9_-]+$ && $wan != "$iface" ]] || { echo 'Check transit interface and default route'; exit 1; }
if [[ ! -e /etc/network/interfaces.d/dualnet ]]; then
  printf 'auto %s\niface %s inet static\n    address @GATE@/30\n' "$iface" "$iface" >/etc/network/interfaces.d/dualnet
fi
apt-get update
apt-get install -y curl ca-certificates nftables python3
if ! command -v tailscale >/dev/null;then
  base=https://pkgs.tailscale.com/stable/debian
  curl -fsSL "$base/trixie.noarmor.gpg" -o /usr/share/keyrings/tailscale-archive-keyring.gpg
  curl -fsSL "$base/trixie.tailscale-keyring.list" -o /etc/apt/sources.list.d/tailscale.list
  apt-get update
  apt-get install -y tailscale
fi
systemctl enable --now tailscaled
echo 'Open the link in a private browser window. Sign in to your SECONDARY network.'
tailscale up --hostname=dualnet-gateway --accept-routes=true --accept-dns=false --shields-up
self=$(tailscale ip -4)
[[ $self =~ ^100\.[0-9]+\.[0-9]+\.[0-9]+$ ]]
ip -4 route show table 52 | awk '$1=="@LAN@" && $3=="tailscale0"{ok=1}END{exit !ok}' || { echo 'Check that the exact secondary subnet route is approved. Then retry.';exit 1; }
if [[ ! -e /usr/local/sbin/dualnet-home ]];then
  sed "s/@IFACE@/$iface/g" home.tpl >home.sh
  bash home.sh
fi
systemctl start dualnet-home
if [[ ! -e /usr/local/sbin/dualnet-devices ]];then
  sed -e "s/@SELF@/$self/g" -e "s/\\beth1\\b/$iface/g" devices.tpl >devices.py
  : >empty.tsv
  python3 -I devices.py empty.tsv
fi
systemctl enable --now dualnet-devices.timer
systemctl start dualnet-devices.service
python3 -I lans.py install
printf 'Gateway ready. Address %s\n' "$self"

