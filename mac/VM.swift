// Runs the gateway VM with Apple's Virtualization framework. launchd starts it as root.
// Usage: dualnet-vm <folder> <uplink MAC> <transit MAC>
import Foundation
import Virtualization

func fail(_ message: String) -> Never {
    FileHandle.standardError.write(Data((message + "\n").utf8))
    exit(1)
}

func card(_ mac: String) -> VZVirtioNetworkDeviceConfiguration {
    guard let address = VZMACAddress(string: mac) else { fail("Invalid MAC address: \(mac)") }
    let card = VZVirtioNetworkDeviceConfiguration()
    card.macAddress = address
    card.attachment = VZNATNetworkDeviceAttachment()
    return card
}

func disk(_ url: URL, readOnly: Bool) throws -> VZStorageDeviceConfiguration {
    // Explicit caching: the automatic mode has corrupted Linux disks.
    let image = try VZDiskImageStorageDeviceAttachment(
        url: url, readOnly: readOnly, cachingMode: .cached, synchronizationMode: .full)
    return VZVirtioBlockDeviceConfiguration(attachment: image)
}

func configure(_ folder: URL, _ macs: [String]) throws -> VZVirtualMachineConfiguration {
    let files = FileManager.default
    let config = VZVirtualMachineConfiguration()
    config.cpuCount = max(1, VZVirtualMachineConfiguration.minimumAllowedCPUCount)
    config.memorySize = 1024 * 1024 * 1024

    let platform = VZGenericPlatformConfiguration()
    let identity = folder.appendingPathComponent("machine-id")
    if let saved = try? Data(contentsOf: identity), let known = VZGenericMachineIdentifier(dataRepresentation: saved) {
        platform.machineIdentifier = known
    } else {
        try platform.machineIdentifier.dataRepresentation.write(to: identity)
    }
    config.platform = platform

    let boot = VZEFIBootLoader()
    let variables = folder.appendingPathComponent("efi")
    boot.variableStore = files.fileExists(atPath: variables.path)
        ? VZEFIVariableStore(url: variables)
        : try VZEFIVariableStore(creatingVariableStoreAt: variables, options: [])
    config.bootLoader = boot

    config.storageDevices = [try disk(folder.appendingPathComponent("disk.img"), readOnly: false)]
    let seed = folder.appendingPathComponent("seed.iso")   // Only there until the first start has finished.
    if files.fileExists(atPath: seed.path) { config.storageDevices.append(try disk(seed, readOnly: true)) }

    config.networkDevices = macs.map(card)
    config.entropyDevices = [VZVirtioEntropyDeviceConfiguration()]
    let console = VZVirtioConsoleDeviceSerialPortConfiguration()
    console.attachment = try VZFileSerialPortAttachment(url: folder.appendingPathComponent("console.log"), append: false)
    config.serialPorts = [console]
    try config.validate()
    return config
}

final class Runner: NSObject, VZVirtualMachineDelegate {
    let machine: VZVirtualMachine

    init(_ config: VZVirtualMachineConfiguration) {
        machine = VZVirtualMachine(configuration: config)   // Uses the main queue.
        super.init()
        machine.delegate = self
    }

    func start() {
        machine.start { result in
            if case .failure(let error) = result { fail("The VM did not start: \(error)") }
            print("The VM is running.")
        }
    }

    func stop() {
        do { try machine.requestStop() } catch { exit(0) }
        DispatchQueue.main.asyncAfter(deadline: .now() + 20) { exit(0) }
    }

    func guestDidStop(_ virtualMachine: VZVirtualMachine) { exit(0) }

    func virtualMachine(_ virtualMachine: VZVirtualMachine, didStopWithError error: Error) {
        fail("The VM stopped: \(error)")
    }
}

setvbuf(stdout, nil, _IOLBF, 0)
let arguments = CommandLine.arguments
guard arguments.count == 4 else { fail("Usage: dualnet-vm <folder> <uplink MAC> <transit MAC>") }
let config: VZVirtualMachineConfiguration
do {
    config = try configure(URL(fileURLWithPath: arguments[1], isDirectory: true), Array(arguments[2...3]))
} catch {
    fail("The VM could not be prepared: \(error)")
}
let runner = Runner(config)
signal(SIGTERM, SIG_IGN)
let ending = DispatchSource.makeSignalSource(signal: SIGTERM, queue: .main)
ending.setEventHandler { runner.stop() }
ending.resume()
runner.start()
RunLoop.main.run()
