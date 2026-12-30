# DualNet 0.5.0 preview

DualNet lets Windows applications reach two Tailscale networks at once. The Windows client stays signed in to the primary network. A Debian VM in Hyper-V connects to the secondary network and forwards traffic for selected subnets and devices.

Use the dashboard to name both networks, check routes, and choose TCP and UDP ports for individual devices. Shared devices appear in the same list. Closing the dashboard leaves the tray monitor running. Exiting the monitor leaves routing active.

## Connection controls in 0.5.0

Use either card or the tray menu to connect or disconnect one tailnet. Disconnecting the secondary network pauses its managed Windows routes and runs Tailscale down in the VM. The VM and private management link stay available. Local LAN paths are independent.

**Upgrading from 0.4.x** — Run Setup, open DualNet, then select **Menu → Update gateway helper** once. Review the new connection permissions before typing UPDATE. Read the [guide](src/Guide.txt) for recovery and testing.

## Getting started

Read the [setup and removal guide](src/Guide.txt) before installing. You need Windows 11 Pro x64, Hyper-V, two Tailscale accounts with the required access, and non-overlapping routed subnets. The preview requires manual Debian setup and Tailscale sign-in.

## Development

Build on Windows 11 Pro x64 with the .NET Framework 4.x compiler and Windows PowerShell 5.1. The app and installer use only framework assemblies. No NuGet restore is needed. See src/Guide.txt for deployment, networking assumptions and cleanup.

## Build

From a clean extracted source directory run:

    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\Build.ps1

The outputs are Setup.exe and SHA256.txt. Only the explicitly listed resources go into Setup.exe. The Windows payload includes templates to render on the destination PC. No end-user keys or local settings should ever be included. Rebuilds are not byte-for-byte deterministic.

For a signed release, configure Microsoft Artifact Signing locally, including the x64 signing client, Windows SDK SignTool, an approved certificate profile, and your own metadata file outside this tree. Pass -SignTool, -SigningDlib and -SigningMetadata paths to Build.ps1. The script signs the desktop app before packaging and the installer afterward. Confirm the expected signer, timestamp and approval before sharing. The script files and templates do not receive separate Authenticode signatures. This build does not support an AllSigned policy for generated PowerShell scripts.

## Read-only and simulated checks

    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\src\Assistant.ps1 Test
    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\src\Subnets.ps1 Test
    powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\ConnectionTests.ps1
    python GatewayTests.py
    (Start-Process .\Setup.exe -ArgumentList /verify -Wait -PassThru).ExitCode

Assistant Test renders synthetic profiles as .check files beside the templates. GatewayTests requires Python 3.9+ and uses simulated Linux command results. Setup verification extracts resources into a temporary folder, checks the data and loads the app assembly metadata without installing.

## Required release testing

1. On a disposable clean Windows 11 Pro x64 system, verify elevation, Start menu, repair and uninstall. Confirm that no route changes happen until the assistant is run.
2. Provision a Debian 13 guest and authorize it to a separate test tailnet. Confirm boot recovery, host-key verification, gateway input validation, route withdrawal and no forwarding to the primary tailnet.
3. Exercise two additional subnet selections. Verify TCP, UDP and ICMP. Remove a route from the tailnet and check that forwarding stops. Test sleep and Wi-Fi transitions, duplicate routes and expired sessions.
4. Verify existing paired installation import and legacy gateway upgrade, preserving peer policies. Confirm cleanup of all test tasks, VM and credentials.
5. Test with the signed release binaries on a second machine before publishing.

This preview has no auto-updater. VM setup is guided and still requires Debian installation and Tailscale authentication. One primary Windows user should manage each host. Review the elevated scripts and backup network settings before using on a production endpoint.
