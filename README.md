# DualNet for Windows

DualNet lets Windows apps use two Tailscale networks at the same time. The native Windows Tailscale client handles your primary network. A Debian VM in Hyper-V or VirtualBox connects to your secondary network and forwards traffic for the subnets and devices you select.

The current version is in [version.txt](version.txt), and the [changelog](CHANGELOG.md) lists what changed.

## What you can do

- Name your networks and connect or disconnect each one from the Overview page or tray.
- Add more Tailscale networks to a one-click gateway, up to eight in one VM. If a subnet overlaps another network, only that subnet stays off.
- View configured subnets and route status for each network.
- Recognize your home router and show when you're at home instead of reporting the networks as offline.
- Optionally let your home router carry the secondary subnets while you're at home, and return to the gateway VM when you leave.
- Allow selected TCP and UDP ports for individual secondary devices. Shared devices appear in the same list.
- Disconnect the secondary tailnet while keeping the Debian VM available on its private management link. The secondary connection stays off across reboots until you reconnect.
- Update the Windows app and resume where you left it. If Setup closed a visible dashboard or a tray-only instance, it reopens in the same mode after a successful update.

## Updates

The installed app looks for a new version every two hours, shows what changed, and installs it when you choose **Install and restart**. Automatic installation is an option in Settings. Every update is signed with DualNet's own key, and the app ignores anything that isn't. Versions before 0.8.0 can't do this, so install 0.8.0 by hand.

To publish a version:

1. Write what changed under **Unreleased** in [CHANGELOG.md](CHANGELOG.md), and commit and push everything else.
2. Run `scripts\bump-version.ps1`. It raises the version, then commits and pushes it.
3. Run `scripts\release.ps1`. It builds, tests, signs and publishes. With `-Unsigned` it skips Azure signing, and Windows shows an unknown publisher.

`updates.json` holds the address where the app looks, and the public key. The private key is in `~\.dualnet\updater.key`, which `scripts\updater-key.ps1` makes once. Back it up. If it's lost, every PC needs one update by hand.

## Requirements

- Windows 11 x64 with the Windows OpenSSH Client. On Pro, DualNet creates the Hyper-V gateway for you, or you can prepare a VirtualBox VM. On Home, use a prepared VirtualBox VM.
- A Debian 13 guest dedicated to DualNet. One-click setup downloads and creates it. You only sign in to Tailscale. The VM reserves 1 GB of memory and one virtual processor and starts with Windows. Setup needs 12 GB of free disk space, and the VM then uses about 2 GB.
- Access to two or more tailnets and permission to route the selected networks. Subnets that are in use at the same time must not overlap.
- Administrator approval for Windows setup and sudo access in the gateway during provisioning or helper upgrades.

## Maintenance status

**Settings > Updates and maintenance** compares the Windows and Debian Tailscale versions, checks for available updates, and reports gateway reboot signals. The DualNet tray icon turns purple when maintenance needs attention. Setup updates the helper of a one-click gateway when it updates DualNet. If the gateway was unreachable, the app offers the update later. For a gateway you set up yourself, run **Update gateway helper** once if it uses an older helper. The Debian check reads cached APT lists.

## Install or upgrade

For a new install, sign in to your primary tailnet in Windows, build the installer as shown below, and run Setup.exe. Open DualNet and choose **Set up**. DualNet creates the gateway VM, opens the Tailscale sign-in page for the other network, and asks which of its subnets to use. If Hyper-V is off, DualNet offers to turn it on first. See the [setup and removal guide](src/Guide.txt) for VM provisioning, pairing, routing, and cleanup.

For VirtualBox, prepare Debian with NAT and a dedicated host-only adapter, then choose **Set up manually** and **Use an existing VirtualBox Debian VM**. Start the VM manually before connecting. This path has simulated test coverage and awaits an end-to-end test on Windows 11 Home. See the [VirtualBox instructions](src/Guide.txt).

For an existing install, choose **Update / repair** in Setup. If you are upgrading from 0.4.x, open **Settings > Update gateway helper** once to enable the restricted connection commands. Installations with the updated helper can keep using it.

Disconnecting a tailnet can interrupt active SSH tunnels or other sessions. If you are directly attached to a local LAN, its devices may remain reachable with the corresponding tailnet disconnected.

## Build from source

Use Windows PowerShell 5.1 and the x64 .NET Framework 4.x compiler on Windows. The app uses framework assemblies and requires no NuGet restore.

~~~powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\Build.ps1
~~~

The build produces Setup.exe and SHA256.txt. The default installer is unsigned. To sign it with Microsoft Artifact Signing, supply **-SignTool**, **-SigningDlib**, and **-SigningMetadata** to Build.ps1. Keep the signing metadata outside the repository. The script signs the app before packaging it and signs the installer afterward. Generated PowerShell scripts do not support an AllSigned policy.

## Verify a build

Run these commands from the repository root. The Python tests require Python 3.9 or newer.

~~~powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\src\Assistant.ps1 Test
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\src\Subnets.ps1 Test
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\ConnectionTests.ps1
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\SetupTests.ps1
python GatewayTests.py
python TailnetTests.py
python MacTests.py
(Start-Process .\Setup.exe -ArgumentList /verify -Wait -PassThru).ExitCode
~~~

These checks render sample templates, simulate routing, at-home and connection changes, and extract the installer payload to verify it without installing. On the existing installation, the 0.5 series was also tested by disconnecting and reconnecting each tailnet independently and rebooting Windows with the secondary tailnet disconnected.

The preview still needs broader testing on a clean Windows machine, including provisioning and removal, Wi-Fi and Ethernet transitions, and a signed build on a second machine.
