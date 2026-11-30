# ZonderqOS Gen3 — Beta Readiness Status (`feat/beta-sprint2-files-storage`)

- **Current OS Version**: `v2.0.0-alfa` (`1.0.2`) — **NOT promoted to Beta** until physical ASUS X540LA verification gates are confirmed by the user.
- **Cosmos Kernel SDK**: Stock `Cosmos.Kernel` Gen3 `3.0.99` (unmodified; no experimental SMP/SMT).
- **Checkpoints**:
  - `checkpoint/p0-dualboot-183a5446` (`fix/p0-dualboot-uefi-stability-hardening`)
  - `checkpoint/beta-sprint1-658347bc` (`feat/beta-readiness-sprint1`)

## Beta Gate Summary

| Area | Verification Scope | Status | Evidence & Notes |
|---|---|---|---|
| **Build & Packaging** | Clean x64 + ARM64 builds + BootGuard hybrid ISO | **PASS** | `./verify-builds.sh && ./tools/patch-iso-bootguard.sh output-x64/ZonderqOS.iso` succeeded with exit code `0`. |
| **P0 Installer & UEFI Dual Boot (QEMU/OVMF)** | BootGuard -> Limine v10.8.5 -> Slot A, cross-partition GPT `guid(<PARTUUID>):` & MBR `boot(1):` chainload to Kali GRUB & `BOOTX64_PREV.EFI`, NVRAM rejection, foreign `BOOTX64.EFI` preservation, Legacy BIOS | **PASS** | `tests/test_dualboot_p0_p1_ovmf.py` (all 7 scenarios PASS) + `tests/UniversalInstallerSmoke` (Tests A–N PASS) + `tests/UpdateEngineSmoke` (PASS). |
| **P0 Installer & UEFI Dual Boot (ASUS X540LA)** | Physical dual boot of both Kali Linux and ZonderqOS on `/dev/sda` | **PENDING** | Physical SSD was never modified; awaiting user confirmation on ASUS X540LA hardware. |
| **Sprint 1: Ethernet & USB Networking Stack (QEMU)** | PCI/USB discovery, driver bind, DHCPv4, Static IPv4, ARP, ICMP, UDP/53 DNS + cache, TCP, disconnect/reconnect, reboot persistence | **PASS** | `tests/test_beta_network_qemu.py` (`e1000e`, `virtio-net-pci`, `usb-net` + 17 CLI checks + static IPv4 reboot persistence PASS). |
| **Sprint 1: Physical ASUS X540LA Networking** | USB Tethering (`UsbTetheringDriver`) vs built-in Realtek PCIe NICs | **PENDING / UNSUPPORTED PCI NIC** | Built-in `10EC:8136` (RTL810xE) and `10EC:B723` (RTL8723BE) are detected via PCI and marked `Unsupported Driver` / `NO DRIVER`. Live networking via phone USB Tethering is `PENDING` hardware confirmation. |
| **Sprint 2: File Manager (`FileManagerApp`)** | Grid & List views (`F3`/`Ctrl+L`), Back/Forward history (`Alt+Left/Right`), Sort Name/Size/Type (`F6`/`Ctrl+S`), New File/Folder, Rename (`F2`), Delete with confirmation (`Delete`), Properties (`F4`), Search/Filter, Context Menu, 16 KiB chunked copy with progress/cancel/disk-full/RO defense | **PASS** | `tests/GuiFileClipboardSmoke` (97 PASS), `tests/GuiFileNamePolicySmoke` (193 PASS), `pytest` (332 passed, 67 subtests), `tests/test_beta_sprint2_storage_qemu.py` (QEMU GUI launch + `F3`/`F6`/`F5` PASS). |
| **Sprint 2: Disk Manager (`DiskManagerApp`)** | SATA/USB/NVMe/VirtIO detection, hardware model, capacity, GPT/MBR partitions, FS/Label/UUID, FAT32 FSInfo & EXT4 free/used space, EFI/System/Foreign OS role classification, secondary FAT mount/unmount, honest SMART unavailable status, resize disabled, hard protection of active root/EFI/Kali EXT4 | **PASS** | `tests/UniversalInstallerSmoke` (Test N PASS), `tests/test_beta_sprint2_storage_qemu.py` (QEMU Disk Manager GUI launch + tabs/refresh PASS). |
| **Sprint 2: USB Mass Storage & Secondary FAT Mounts** | `UsbMassStorageDriver` detection, device-bound `FatFileSystemType` mount at `/mnt/usb0`, read/write persistence on `usb.img`, active-write unmount protection, safe unmount, detached mount eviction | **PASS (QEMU) / PENDING (ASUS X540LA)** | `tests/test_beta_sprint2_storage_qemu.py` (PASS in QEMU `qemu-xhci` + `usb-storage`; physical USB flash drive test on ASUS X540LA is `PENDING`). |
| **Sprint 2: Filesystem Safety Policy** | Path & filename validation, `..` traversal rejection, critical system dir/file protection (`/`, `/boot`, `/etc`, `/boot/limine/limine.conf`), RO media write denial, deterministic handle closing & partial target cleanup | **PASS** | `tests/GuiFileClipboardSmoke` (97 PASS) + `tests/test_beta_sprint2_storage_qemu.py` (`/boot` & `limine.conf` deletion blocked in QEMU). |

## Storage Drivers & Filesystem Limitations (Honest Capability Matrix)

| Capability | Status in ZonderqOS Gen3 (Stock Cosmos 3.0.99) | Notes |
|---|---|---|
| **FAT12 / FAT16 / FAT32 VFS Mount & Read/Write** | **Supported & Verified** | Active root (`/`) and device-bound secondary/USB volumes (`/mnt/usb0`, `/mnt/vol1`). FAT32 is non-journaling; ZonderqOS does NOT claim hardware-level atomic FAT32 transactions, and instead closes handles deterministically and removes partial targets on error/cancel. |
| **EXT2 / EXT3 / EXT4 Inspection** | **Read-Only Signature/Superblock Inspection Only** | Label/UUID/free-space superblock probing works read-only. EXT4 mounting and writing are **not supported** by stock Cosmos 3.0.99; Kali EXT4 partitions are strictly protected from modification. |
| **NTFS / exFAT Inspection** | **Read-Only Signature Inspection Only** | Detected in Disk Manager and protected as foreign OS volumes; mounting/writing not supported. |
| **Partition Resize (Shrink/Grow)** | **Explicitly Disabled** | Offline non-destructive filesystem resize is not implemented in ring-0 and is explicitly disabled in Disk Manager to prevent data loss. |
| **SMART Health Telemetry** | **Unavailable (Honest Status Shown)** | Stock Cosmos 3.0.99 `IBlockDevice` does not expose ATA `SMART READ DATA` or NVMe Health Log passthrough; Disk Manager explicitly displays `Unavailable`. |
| **USB Mass Storage Hot-Plug** | **Boot Enumeration + Manual Rescan (`F5` / `Rescan`)** | USB flash drives attached before boot or rescanned after reconnection are detected via `StorageManager` / `VolumeMountEngine`; background interrupt-driven xHCI hot-plug is NOT claimed without controller event delivery. |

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
