# DualNet on a Mac (trial)

The gateway VM with Terminal commands instead of an app. It proves the parts that a Mac app would be built on: the VM, the private link, and the routes. The Mac's own Tailscale app keeps handling your primary network.

You need macOS 13 or newer, 12 GB of free space, and Apple's command line tools (`xcode-select --install`).

## Set up

From the repository folder:

~~~sh
sudo /usr/bin/python3 mac/dualnet.py setup
sudo /usr/bin/python3 mac/dualnet.py add Home
sudo /usr/bin/python3 mac/dualnet.py allow Home 10.1.0.0/24
sudo /usr/bin/python3 mac/dualnet.py status
~~~

`add` prints a sign-in link and then lists the subnets you can allow. Run the program without a command to see all of them. `remove` takes everything off the Mac again.

## What to check

1. SSH, a web page, a file share and remote desktop reach a secondary subnet while the primary network keeps working.
2. Both still work after the Mac sleeps for ten minutes, after changing Wi-Fi, and after a restart.
3. Turning a network off with `off Home` stops its traffic, and `on Home` brings it back.
4. On a local network that matches an allowed subnet, `status` says that the Mac already reaches it in another way, and the local devices respond. Arrive there with DualNet already running.

If something fails, run `check` right then, before changing anything.

## Not in this trial

Individual devices by their `100.x` address, device names, the home router choice, and an app. An exit node in the Mac's Tailscale app may block the gateway.

## How it works

`VM.swift` runs Debian with Apple's Virtualization framework. `dualnet.py` installs two background services that start with the Mac, one for the VM and one for the routes. Everything is in `/Library/Application Support/DualNet`. The gateway program is `src/gateway.py`, the same one that Windows uses.
