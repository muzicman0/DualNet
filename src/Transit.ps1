function Get-DualNetTransit([string]$gateway, [switch]$VirtualBox) {
    $address = [ipaddress]::Parse($gateway)
    $bytes = $address.GetAddressBytes()
    if ($bytes.Length -ne 4 -or $address.ToString() -cne $gateway -or $bytes[3] % 4 -ne 2) {
        throw 'Use the second usable address of the private IPv4 /30 for Debian.'
    }
    $bytes[3]--
    $hostAddress = ([ipaddress]::new($bytes)).ToString()
    $interfaces = @(Get-NetIPAddress -AddressFamily IPv4 -IPAddress $hostAddress -PrefixLength 30 -ErrorAction SilentlyContinue)
    if ($interfaces.Count -ne 1) {
        throw "Assign $hostAddress/30 to exactly one Windows private gateway adapter."
    }
    $interface = $interfaces[0]
    $isHyperV = $interface.InterfaceAlias -eq 'vEthernet (DualNet-Transit)'
    if ($VirtualBox -or !$isHyperV) {
        $adapter = Get-NetAdapter -InterfaceIndex $interface.InterfaceIndex -ErrorAction Stop
        if ($adapter.InterfaceDescription -notmatch '^VirtualBox Host-Only (?:Ethernet )?Adapter(?: #\d+)?$') {
            throw "Use a dedicated VirtualBox host-only adapter for $hostAddress/30."
        }
    }
    $interface
}
