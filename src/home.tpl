#!/bin/bash
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
[[ $EUID == 0 ]] || { echo "Run with sudo"; exit 1; }
unit=/etc/systemd/system/dualnet-home.service
app=/usr/local/sbin/dualnet-home
case "${1:-install}" in
start)
  [[ $(sysctl -n net.ipv4.ip_forward) == 0 ]] || { echo 'Forwarding already enabled'; exit 1; }
  nft -f - <<'RULES'
create table inet dualnet_home
add chain inet dualnet_home guard { type filter hook forward priority -10; policy drop; }
add rule inet dualnet_home guard ip saddr @HOST@ ip daddr @LAN@ tcp flags & (syn | rst) == syn tcp option maxseg size > 1200 tcp option maxseg size set 1200
add rule inet dualnet_home guard ip daddr @HOST@ ip saddr @LAN@ tcp flags & (syn | rst) == syn tcp option maxseg size > 1200 tcp option maxseg size set 1200
add rule inet dualnet_home guard iifname "@IFACE@" oifname "tailscale0" ip saddr @HOST@ ip daddr @LAN@ tcp dport { 1-65535 } ct state new,established counter accept
add rule inet dualnet_home guard iifname "@IFACE@" oifname "tailscale0" ip saddr @HOST@ ip daddr @PROBE@ icmp type echo-request counter accept
add rule inet dualnet_home guard iifname "tailscale0" oifname "@IFACE@" ip saddr @LAN@ ip daddr @HOST@ ct state established,related counter accept
add chain inet dualnet_home natout { type nat hook postrouting priority 95; policy accept; }
add rule inet dualnet_home natout iifname "@IFACE@" oifname "tailscale0" ip saddr @HOST@ ip daddr @LAN@ counter masquerade
RULES
  sysctl -qw net.ipv4.ip_forward=1 || { nft delete table inet dualnet_home; exit 1; }
  ;;
stop)
  sysctl -qw net.ipv4.ip_forward=0
  nft delete table inet dualnet_home
  ;;
remove)
  grep -qx '# Managed by DualNet v1' "$unit"
  systemctl disable --now dualnet-home.service
  rm -- "$unit" "$app"
  systemctl daemon-reload
  ;;
install)
  if [[ -e $app || -e $unit ]]; then echo 'Already installed or name in use. Check systemctl status dualnet-home'; exit 1; fi
  [[ $(sysctl -n net.ipv4.ip_forward) == 0 ]] || { echo 'Stop the temporary trial first.'; exit 1; }
  ip route get @PROBE@ | grep 'dev tailscale0'
  ip route get @HOST@ | grep 'dev @IFACE@'
  sed -n '/^create table inet dualnet_home$/,/^RULES$/p' "$0" | sed '$d' | nft -c -f -
  install -o root -g root -m 0755 "$0" "$app"
  cat > "$unit" <<'UNIT'
# Managed by DualNet v1
[Unit]
Description=DualNet home TCP forwarding
After=network.target nftables.service tailscaled.service
Wants=tailscaled.service
PartOf=nftables.service
[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=/usr/local/sbin/dualnet-home start
ExecStop=/usr/local/sbin/dualnet-home stop
[Install]
WantedBy=multi-user.target
UNIT
  systemctl daemon-reload
  systemctl enable --now dualnet-home.service
  systemctl is-active dualnet-home
  nft list table inet dualnet_home
  ;;
*) exit 2 ;;
esac
