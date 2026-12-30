#!/bin/bash
set -euo pipefail
umask 077
cd "$HOME"
mkdir -p .ssh
touch .ssh/authorized_keys
if [[ ${1:-} == remove ]]; then
  sudo /usr/local/sbin/dualnet-policy remove
  sed -i '/ DualNet-Policy-v1$/d' .ssh/authorized_keys
  exit
fi
read -r type public rest < DualNet-Policy-v1.pub
public=${public%$'\r'}
[[ $type == ssh-ed25519 && $public =~ ^[a-zA-Z0-9+/]{68}$ ]] || { echo 'Invalid public key';exit 1; }
sudo /usr/bin/python3 -I ./dualnet-policy.py setup
line="from=\"@HOST@\",restrict,command=\"/usr/local/sbin/dualnet-policy dispatch\" ssh-ed25519 $public DualNet-Policy-v1"
if ! grep -Fqx "$line" .ssh/authorized_keys; then
  if grep -q ' DualNet-Policy-v1$' .ssh/authorized_keys; then echo 'Existing key differs. Revoke it first.'; exit 1; fi
  printf '\n%s\n' "$line" >> .ssh/authorized_keys
fi
echo 'Restricted key installed.'
