# DualNet design plan for several tailnets in one Debian VM

**Status** · The gateway program (`src/gateway.py`) is written and tested on a Hyper-V VM with two tailnets. One-click setup installs it, and the app can add, connect and remove more tailnets through `src/Networks.ps1`. Adding a tailnet from the app has not yet been tested with a real sign-in. Manually created gateways still use the earlier single-network setup.

## Goal

Let ordinary Windows applications reach three or more Tailscale networks through system routes. Windows keeps its native Tailscale client for the primary tailnet. One Debian VM runs a separate Tailscale instance for each additional tailnet. Each secondary tailnet can be connected, disconnected, or reauthenticated independently.

The first milestone is one Windows tailnet plus two secondary tailnets in a single VM. Keep the existing single-secondary setup available while validating the new design.

## Network design

~~~mermaid
flowchart LR
    W["Windows apps"] --> P["Native Tailscale<br/>Primary tailnet"]
    W --> T["Private Windows–VM link<br/>One gateway IP and SSH entry point"]
    subgraph D["Debian VM"]
        T --> R["Debian host namespace<br/>Approved destination routing"]
        R --> A["Namespace A<br/>Tailscale instance A"]
        R --> B["Namespace B<br/>Tailscale instance B"]
        A -. "Tailscale transport" .-> U["VM uplink"]
        B -. "Tailscale transport" .-> U
    end
    A --> N1["Tailnet A destinations"]
    B --> N2["Tailnet B destinations"]
~~~

- **Debian host namespace.** Keep the existing VM uplink, private Windows adapter, and SSH service here. Use one virtual Ethernet pair per secondary tailnet. The host routes approved destinations toward the appropriate pair. NAT on the VM uplink provides internet access for Tailscale transport.
- **One Linux network namespace per secondary tailnet.** Each namespace gets its own IP routing tables, firewall rules, TUN device, and Tailscale daemon. Give each daemon a private persistent state directory and a distinct Unix control socket. Enroll each instance independently and record its expected device and tailnet identity. Manage namespace creation and daemon startup with ordered systemd units.
- **Windows.** Keep one VM next hop. Build routes from the approved destinations across all secondary tailnets. Debian makes the final selection by destination. Keep the existing native Windows client and its routing behavior.
- **Shared components.** Debian, the virtual machine, the uplink, and the Tailscale package version are shared. A guest reboot or Tailscale package upgrade can briefly affect all secondary tailnets. Namespaces isolate routing within a shared VM and kernel. Deploy separate VMs where policy requires a stronger isolation boundary.

Technical references for the prototype include [Linux network namespaces](https://man7.org/linux/man-pages/man7/network_namespaces.7.html), [virtual Ethernet pairs](https://man7.org/linux/man-pages/man4/veth.4.html), [systemd network namespace attachment](https://man7.org/linux/man-pages/man5/systemd.exec.5.html), and the [Tailscale daemon options](https://tailscale.com/docs/reference/tailscaled).

## Route ownership and isolation

| Traffic or condition | First-release behavior |
| --- | --- |
| An approved subnet | Route it to its assigned namespace. Keep the current subnet protocol support. |
| An approved Tailscale peer | Install a host route for its IPv4 address and enforce the selected TCP and UDP ports in the gateway. |
| Exact or partial prefix overlap | Flag the overlap before enabling the conflicting route. Include native Windows Tailscale routes, directly connected LANs, and the gateway's private link in conflict checks. Require an explicit choice of one owner for a conflicting range. |
| Same peer IP on two tailnets | Allow one owner for that IP. Show both peers by tailnet in the inventory. |
| Namespace unavailable or manually disconnected | Stop forwarding to it and withdraw its managed Windows routes. Prevent fallback through another secondary namespace or through the VM's internet uplink. Leave unrelated routes active. |
| A competing route appears after a dock or Wi-Fi change | Withdraw the affected managed route and report the conflict. Windows can still use a valid independent LAN route. |
| Default routes, IPv6, MagicDNS, or overlapping networks that must both be reachable | Keep out of the first release. Revisit split DNS and address translation separately if someone needs them. |

On Debian, allow Windows transit traffic only to explicitly approved destinations. Restrict forwarding to the selected namespace interface, and allow that namespace to forward this traffic only through its Tailscale interface. If the Tailscale route disappears, drop the traffic inside the namespace even if it has an uplink default route. Keep namespace-to-namespace forwarding disabled. Verify these rules with packet captures during failure tests, including checks that private traffic never escapes through the VM uplink.

Keep management on the existing private SSH link. Extend the restricted helper with the minimum fixed operations for a configured tailnet ID, such as reading status, validating approved routes, and setting the connection state. Keep its registry and systemd definitions root-owned. Give the Windows app no direct access to the daemon sockets or credential files. Do not put enrollment credentials or Tailscale state into the Windows profile, logs, or repository.

## Implementation phases

1. **Prove the Linux data path in a disposable VM.** Run two independent Tailscale daemons in two namespaces. Confirm each uses its own identity, socket, and state. Use two non-overlapping test tailnets and reach test SSH and HTTPS endpoints from ordinary Windows apps. Verify UDP, ICMP, and that the daemons stay enrolled after a Debian reboot. Keep the existing root-namespace Tailscale service out of this test.
2. **Build the gateway controller.** Store stable IDs and the approved destinations per tailnet. Create namespace, veth, daemon, and firewall configuration in a repeatable order. Validate a new route map as a whole before committing it. Tie route readiness to the expected identity and verified route presence. Exercise login expiry, unavailable routes, and packages updating under systemd.
3. **Extend Windows routing and UI.** Replace the fixed Work and Home pair with one primary entry and a list of secondaries. Show a card for each, group the device table by tailnet, and keep a single Windows route coordinator to prevent duplicate ownership. Add independent Connect and Disconnect actions. Persist manual disconnects across both Windows and Debian reboots. Count VM reboot and Debian updates once, alongside each tailnet's own connection status.
4. **Validate on both VM providers.** The Linux implementation should be shared. Test the Windows private link on Hyper-V and on one manually prepared VirtualBox gateway. Test sleep, Wi-Fi and Ethernet transitions, reconnect after outage, and local LAN route changes.
5. **Migrate only after the prototype passes.** Keep today's profile and gateway untouched while the disposable VM is tested. For an existing installation, back up the route policies and keep the old gateway available. Prefer enrolling a new namespaced identity first. Preserve the old identity and approved routes until the new path is verified. Transfer ownership of Windows routes during a maintenance window. Roll back by withdrawing the new routes and restoring the previous gateway. Never run two instances against copies of the same active Tailscale state.

## Acceptance tests

- With all three connections up, reach an SSH or HTTPS destination on each using its normal IP from Windows. Exercise approved UDP and deny an unapproved port.
- Disconnect either secondary while a transfer is running on the other. The unaffected secondary and primary continue to work. Reboot Windows and then Debian and verify the manual disconnect remains in effect.
- Stop a daemon, remove a subnet advertisement, and inject a conflicting route. Confirm that the intended traffic stops and does not appear on the VM uplink or the other secondary namespace.
- Repeat with duplicate subnet prefixes and duplicate Tailscale peer addresses. Confirm the UI reports the collision instead of changing the winner silently.
- Measure assigned memory, CPU, and throughput with one, two, and several daemons in the same VM. Compare with a separate VM per secondary. The current one-daemon VM used 532 MiB of assigned RAM during an idle sample. Treat that as a baseline, not a scaling estimate.

**First decision point:** proceed past the disposable prototype only if both secondaries route full application traffic and one can fail or disconnect without disrupting the other. That is the part worth proving before investing in setup automation or UI changes.
