# ZonderqOS `v2.0.0-alfa` — Integrated Graphical Partition Manager Report

- **Branch:** `feat/v2-alpha-installer-partition-manager` (branched from `feat/v2-alpha-gui-redesign` @ `1c6e550b`)
- **Status:** `TESTED_QEMU` (host C# + real QEMU/OVMF verified on disposable virtual disks; physical ASUS X540LA SSD remains untouched and `NEEDS_HARDWARE_TEST`; NO merge/push to `main`)

---

## 1. Requirements Coverage Matrix (1–17)

| # | Requirement | Implementation & Verification | Status |
| :---: | :--- | :--- | :---: |
| 1 | User selects physical target disk | `ZonderqInstallerApp` Screen 3 (`selectedDiskIndex = -1`, never auto-selected; installation media, active root, read-only blocked) | `TESTED_QEMU` |
| 2 | Display all partitions (size, FS, type, status) | `DiskCatalog.cs` + `FilesystemSignatureProbe.cs` + `PartitionManagerEngine.InspectDiskLayout` (GPT/MBR, ESP, EXT2/3/4 + read-only free space, NTFS/exFAT, Linux Swap `SWAPSPACE2`, FAT32, Unallocated) | `TESTED_QEMU` |
| 3 | Choose existing partition, unallocated space, or create new | `PartitionOperationKind`: `CreateInFreeSpace`, `UseExistingPartition`, `DeleteAndCreateCustomSize`, `DeleteOnly`, `FormatFat32Only`, `EraseWholeDiskAutomatic` | `TESTED_QEMU` |
| 4 | Specify GiB size via slider or controls | Interactive GiB slider + `-1 GiB` / `+1 GiB` / `Min` / `Max` + `Left`/`Right` keys (`64 MiB .. region max`) | `TESTED_QEMU` |
| 5 | Shrink / repurpose existing partition for ZonderqOS | `CheckOfflineResizeCapability` + `DeleteAndCreateCustomSize` (e.g., carving user-chosen GiB from inactive Linux Swap while leaving remainder unallocated) | `TESTED_QEMU` |
| 6 | EXT4/NTFS shrink ONLY if safe offline resize exists (never fake GPT bounds!) | `PartitionManagerEngine.CheckOfflineResizeCapability` explicitly returns `IsBlocked = true` for EXT2/3/4 and NTFS/exFAT with honest technical reason | `TESTED_QEMU` |
| 7 | Never shrink mounted FS; block with reason if unavailable | Explicitly blocks mounted partitions (`IsMounted`) and unsupported FS with visible red status explanation | `TESTED_QEMU` |
| 8 | Create, delete, format partitions with confirmation | Full GPT (Primary + Backup CRC32) & MBR delete/create/format in `DiskFormattingEngine.PrepareDiskFromPartitionPlan` | `TESTED_QEMU` |
| 9 | Graphical disk layout Before & After | Proportional color-coded `BEFORE:` and `AFTER (PLAN):` visual bars rendered live in `ZonderqInstallerApp` | `TESTED_QEMU` |
| 10 | Handle GPT/MBR, UEFI/BIOS, ESP & foreign bootloaders | Reuses existing GPT/MBR ESP, preserves `/EFI/kali/grubx64.efi` & `/EFI/Microsoft/Boot/bootmgfw.efi`, backs up `BOOTX64.EFI -> BOOTX64_PREV.EFI`, generates Limine dual-boot entries | `TESTED_QEMU` |
| 11 | Single ZonderqOS volume when ESP exists (no unnecessary extra partitions) | On GPT/UEFI disks with an existing ESP, creates ONLY 1 `ZONDERQDATA` partition (or reuses selected partition in-place) | `TESTED_QEMU` |
| 12 | Preserve Kali, Windows & other existing OSes | Verified byte-for-byte via SHA-256 on Kali EXT4 before/after installation (`Test G` & `Test H`) | `TESTED_QEMU` |
| 13 | Detailed operation plan, data loss & boot impact before install | `PartitionPlanPreview` (`OperationsSummary`, `DataLossWarnings`, `BootImpactSummary`) rendered in live summary box & Review modal | `TESTED_QEMU` |
| 14 | True Dry Run (0 bytes written) | `PartitionManagerEngine.DryRunValidate` + `InstallationRequest.DryRun = true` — verified byte-for-byte SHA-256 unchanged in both Host C# & QEMU | `TESTED_QEMU` |
| 15 | Explicit confirmation for all destructive actions | Typed exact `DISK-N` confirmation + `UserConfirmedDestructiveAction = true` gate (tested negative in `Test H4` & `H5`) | `TESTED_QEMU` |
| 16 | Never auto-modify/overwrite existing ESP or foreign OS data | ESP deletion/format/overwrite hard-blocked in `PartitionManagerEngine` & `DiskFormattingEngine` (`Test H2`) | `TESTED_QEMU` |
| 17 | Test on disposable QEMU images (incl. interrupted write & wrong disk) | `UniversalInstallerSmoke` (`Tests A–H`) + `tools/test-installer-partition-manager-qemu.py` + `tools/test-dualboot-qemu-ovmf.py` | `TESTED_QEMU` |

---

## 2. ASUS X540LA Scenario Verification

Target scenario modeled on disposable virtual GPT disks (physical SSD untouched):
- **GPT Disk** with **EFI System Partition** (`/EFI/kali/grubx64.efi`) + **Kali Linux EXT4** (with read-only free space readout from EXT4 superblock) + **Inactive Linux Swap** (`0657FD6D-A4AB-43C4-84E5-0933C84B4F4F` + `SWAPSPACE2` signature) + optional unallocated space.
- **No forced choice:** Installer never assumes the user wants to use Swap or any specific size.
- **EXT4 shrink attempt:** Explicitly **BLOCKED** with clear explanation (`resize2fs` offline relocation not available in ring-0; zero writes).
- **Custom user-chosen size on confirmed inactive Swap (Test H6):** Carving `80 MiB` out of `104 MiB` Swap creates an exact `80 MiB` `ZONDERQDATA` GPT partition, leaves `24 MiB` unallocated, keeps **Kali EXT4 SHA-256 100% byte-identical** (`4bdcca60434d75331d1d42e69ed11ec018db7136c22387984d21daa73f5f5ab4`), and preserves the shared ESP + Kali GRUB.

---

## 3. Verified Screenshots (`docs/screenshots/gui-redesign-v2-alpha/`)

- `installer_partmgr_ext4_blocked_1360x768.png` — Live QEMU OVMF screenshot showing the Partition Manager with BEFORE/AFTER bars, GPT partition table (`P1 ESP`, `P2 EXT2/3/4 120 MiB (60 MiB free)`, `P3 Linux Swap`, `FREE`), GiB slider, toolbar, and red `BLOCKED: SAFE OFFLINE EXT2/3/4 SHRINK...` banner.
- `installer_partition_manager_1360x768.png` — Live QEMU OVMF screenshot showing `AFTER (PLAN):` with green `ZonderqOS 94 MiB`, shared UEFI ESP boot impact, and green `DRY RUN PASS (0 bytes written)`.
