# Cloud-image test scripts

These scripts built the Hyper-V test VM for the multi-tailnet gateway. They are the starting point for one-click setup, not part of the installer.

Each takes `-W` with the full path of a work folder outside this repository. Create its `dl`, `x` and `vm` subfolders first. The folder will hold private SSH keys.

1. `image.ps1` downloads Debian 13, checks its SHA-512 hash and converts it to a VHDX.
2. `seed.ps1` creates the SSH keys and the first-boot settings disc.
3. `vm.ps1` creates the VM. It needs Hyper-V permission.

The Windows side of the private link (172.30.77.1/30 on `DualNet-Proof-Transit`) is set by hand.

`seed.ps1` still installs its own uplink check. `src/gateway.py` replaces it, so remove `dualnet-uplink-check.timer` before installing the gateway.
