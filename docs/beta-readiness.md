# ZonderqOS Gen3 — Beta Readiness Status (`feat/beta-readiness-sprint1`)

- **Current OS Version**: `v2.0.0-alfa` (`1.0.2`) — **NOT promoted to Beta** until physical ASUS X540LA verification gates are confirmed by the user.
- **Cosmos Kernel SDK**: Stock `Cosmos.Kernel` Gen3 `3.0.99` (unmodified; no experimental SMP/SMT).
- **Base Dual-Boot Checkpoint**: `checkpoint/p0-dualboot-183a5446` (`fix/p0-dualboot-uefi-stability-hardening`, pushed to `origin`).

## Beta Gate Summary

| Area | Verification Scope | Status | Evidence & Notes |
|---|---|---|---|
| **Build & Packaging** | Clean x64 + ARM64 builds + BootGuard hybrid ISO | **PASS** | `./verify-builds.sh && ./tools/patch-iso-bootguard.sh output-x64/ZonderqOS.iso` succeeded with exit code `0`. |
| **P0 Installer & UEFI Dual Boot (QEMU/OVMF)** | BootGuard -> Limine v10.8.5 -> Slot A, cross-partition GPT `guid(<PARTUUID>):` & MBR `boot(1):` chainload to Kali GRUB & `BOOTX64_PREV.EFI`, NVRAM rejection, foreign `BOOTX64.EFI` preservation, Legacy BIOS | **PASS** | `tests/test_dualboot_p0_p1_ovmf.py` (all 7 scenarios PASS) + `tests/UniversalInstallerSmoke` (Tests A–M PASS) + `tests/UpdateEngineSmoke` (PASS). |
| **P0 Installer & UEFI Dual Boot (ASUS X540LA)** | Physical dual boot of both Kali Linux and ZonderqOS on `/dev/sda` | **PENDING** | Physical SSD was never modified; awaiting user confirmation on ASUS X540LA hardware. |
| **Ethernet & USB Networking Stack (QEMU)** | PCI/USB discovery, driver bind, DHCPv4 (`DISCOVER/OFFER/REQUEST/ACK/RENEW/RELEASE`), Static IPv4, ARP, ICMP Echo, UDP/53 DNS + 32-slot TTL cache, TCP, disconnect/reconnect, reboot config persistence | **PASS** | `tests/test_beta_network_qemu.py` (`e1000e`, `virtio-net-pci`, `usb-net` + all 17 CLI checks + static IPv4 `10.0.2.20` reboot persistence PASS) + `tests/UsbTetheringSmoke` (PASS). |
| **Physical ASUS X540LA Networking** | USB Tethering (`UsbTetheringDriver`) vs built-in Realtek PCIe NICs | **PENDING / UNSUPPORTED PCI NIC** | Built-in `10EC:8136` (Realtek RTL810xE Fast Ethernet) and `10EC:B723` (Realtek RTL8723BE Wi-Fi) are detected via PCI enumeration and explicitly reported as `Unsupported Driver` / `NO DRIVER` because stock Cosmos `3.0.99` provides no Realtek PCIe NIC driver. Live networking on ASUS X540LA is supported via phone USB Tethering (`RNDIS`/`CDC-ECM`/`CDC-NCM`), pending physical user test. |
| **Network Manager GUI (`NetworkCenterApp`)** | Interface inventory (bound + unbound PCI NICs), hardware model/MAC/IPv4/GW/DNS, DHCP/Static editor & persistence, Connect/Disconnect/Renew DHCP, Ping & DNS Lookup, RX/TX counters, theme/notification integration | **PASS** | Verified via `tests/test_beta_network_qemu.py` (QEMU GUI launch via Command Palette) and `tests/test_network_https_ota_contracts.py` + `tests/test_alpha_en_us_ui_contracts.py` (195 pytest checks PASS). |
| **Terminal Network Tools** | `ipconfig`, `ping`, `nslookup`, `netstat`, `route`, `dhcp`, `net`, `dns` | **PASS** | All 17 E2E command outputs verified in QEMU (`docs/benchmarks/beta-network/t_*.txt`), including flag validation and invalid argument error handling. |
| **System Settings & Device Manager Integration** | `SettingsApp` (`NETWORK & INTERNET` live status, DHCP/Static toggle, quick launch to Network Manager & Device Manager), `DeviceManagerApp` (bound + unbound PCI NICs), persistence across restart | **PASS** | Verified in QEMU (`persisted_settings.conf` + reboot auto-apply of `10.0.2.20/24`) and host contract tests. |
| **P1 Fault Isolation & Recovery** | Crash recovery of all 3 `limine.conf` copies, ELF64 validation before OTA staging, disk-space write probe, `settings.conf.bak` fallback, fault-isolated GUI app launch | **PASS** | Verified via `tests/UpdateEngineSmoke`, `tests/test_stage3_fault_isolation.py`, and `tests/UniversalInstallerSmoke`. |

## Supported Network Drivers & Hardware Matrix

| Driver | Hardware / Protocol | PCI / USB IDs | Status in ZonderqOS Gen3 (Cosmos 3.0.99) |
|---|---|---|---|
| `E1000EDriver` (Cosmos stock) | Intel 82574L Gigabit Ethernet | PCI `8086:10D3` | **Supported & Verified (QEMU `e1000e`)** |
| `VirtioNetDriver` (Cosmos stock) | Red Hat VirtIO-Net Ethernet | PCI `1AF4:1000`, `1AF4:1041` | **Supported & Verified (QEMU `virtio-net-pci`)** |
| `UsbTetheringDriver` (ZonderqOS) | Android / iOS USB Tethering (`RNDIS`, `CDC-ECM`, `CDC-NCM`) | USB Class `02/06`, `02/0D`, `E0/01/03`, `EF/04/01` | **Supported & Verified (QEMU `usb-net` + host smoke; physical phone `PENDING`)** |
| *(None in stock Cosmos 3.0.99)* | Realtek RTL810xE PCIe Fast Ethernet (ASUS X540LA) | PCI `10EC:8136` | **Detected via PCI, explicitly marked `Unsupported Driver` / `NO DRIVER`** |
| *(None in stock Cosmos 3.0.99)* | Realtek RTL8723BE PCIe Wi-Fi (ASUS X540LA) | PCI `10EC:B723` | **Detected via PCI, explicitly marked `Unsupported Driver` / `NO DRIVER`** |

## Key Engineering Fixes Included

1. **Non-RDRAND DHCP Crash Fix (`ZonderqDhcpClient.cs`)**: Guarded `CryptoRandom.AddEntropy(ack.OfferedIp)` behind `CryptoRandom.HasHardwareRngInstruction(out _)` so DHCP lease acquisition/renewal never throws `CSPRNG blocked` on CPUs/VMs without `RDRAND`/`RDSEED`, while preserving fail-closed TLS CSPRNG security.
2. **Cosmos AOT Link Fix (`BootSlotManager.cs`)**: Replaced `System.IO.DriveInfo` (which pulled unplugged `SystemNative_GetSpaceInfoForMountPoint`) with a Cosmos-safe 4 KiB FAT32 write/flush/delete space probe + injectable `FreeSpaceBytesProvider`.
3. **Link-Loss & Cable-Replug Auto-Reconnect (`Network.cs`)**: Detecting link transitions triggers automatic lease/static cleanup on drop and one-shot background reconnection when link returns (unless manually disconnected by the user).
4. **Honest PCI Hardware Reporting (`Network.cs`, `NetworkCenterApp.cs`, `DeviceManagerApp.cs`)**: Unbound PCI Class `0x02` controllers are surfaced alongside bound adapters with clear `Unsupported Driver` / `NO DRIVER` status rather than silently disappearing or faking connectivity.

## Remaining Work for Next Beta Sprint

1. Physical hardware verification on ASUS X540LA (dual boot with Kali + USB Tethering live test).
2. Native Realtek RTL810xE (`10EC:8136`) / RTL8168 (`10EC:8168`) PCIe Ethernet driver in ZonderqOS (without modifying stock Cosmos SDK) for wired LAN on ASUS X540LA.
3. Extended HTTP/HTTPS client & OTA update end-to-end validation over real TLS endpoints with hardware RNG.
4. Additional desktop applications and end-user polish prior to Beta version bump.
