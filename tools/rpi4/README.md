# ZonderqOS on the Raspberry Pi 4 Model B (ARM64)

ZonderqOS ARM64 runs on a Raspberry Pi 4 Model B (BCM2711) booted through the
pftf EDK2 UEFI firmware (`RPI_EFI.fd`) and Limine (`BOOTAA64.EFI`).

## What works

- Stable `EL1h` (`SP_EL1`) boot path and full 64 MiB BCM2711 MMIO `Device-nGnRnE` mapping (`0xFC000000..0xFFFFFFFF`)
- Boot to the ZonderqOS desktop on HDMI (1280x720, both micro-HDMI ports, automatic cache flush if VRAM is WB-mapped)
- Real ARMv8-A CPU/ISA/cache detection (`MIDR_EL1`, `CLIDR`/`CCSIDR`), BCM2711 VideoCore Property Mailbox (board revision, serial, clocks, temperature, under-voltage/throttling flags)
- BCM2711 Arasan EMMC2 (`0xFE340000`) SDHCI v3.0 microSD block driver (`mmcblk0`, strictly 32-bit MMIO, PIO) supporting both Live (1-partition) and Persistent (`--persistent`, 2-partition `ZQRPI4` + `ZONDERQDATA`) microSD layouts
- Safe BCM2711 PM Watchdog reboot (`0xFE100000`) and WFI shutdown park without faulting on `HVC #0`
- USB keyboard and mouse on the four USB-A ports (VL805 xHCI, on-board hub)
- Early serial console on GPIO 14 (TX, pin 8) / GPIO 15 (RX, pin 10) at 115200 8N1 with automatic PL011 (`ALT0`) vs Mini-UART (`ALT5`) detection

## Limitations / Not yet supported

- Single-core BSP execution only (no SMP/SMT)
- No BCM54213PE Genet Ethernet, Wi-Fi, Bluetooth, or HDMI/analog audio yet
- No battery-backed RTC on stock Pi 4B hardware (monotonic Generic Timer fallback unless an I2C RTC HAT is supported by UEFI)
- UEFI firmware defaults to **Limit RAM to 3 GB** on 4 GB / 8 GB boards. Keeping the 3 GiB cap enabled is recommended when using USB devices behind the VL805 PCIe xHCI controller (BCM2711 inbound PCIe DMA window is 0..3 GiB; ZonderqOS logs `[RPI4-DMA-WARN]` if a DMA page >= 3 GiB is allocated)

## Write the microSD card (Linux)

Needs a microSD card of 1 GB or more. **The whole card is erased.**

```bash
lsblk -o NAME,SIZE,RM,TRAN,MODEL                      # find the card (e.g. /dev/sdb or /dev/mmcblk0)
sudo ./make-rpi4-sd.sh /dev/sdX                        # dry run (1-partition Live)
sudo ./make-rpi4-sd.sh /dev/sdX --apply                # Live 1-partition card (ZQRPI4)
sudo ./make-rpi4-sd.sh /dev/sdX --persistent --apply   # Persistent 2-partition card (ZQRPI4 + ZONDERQDATA)
```

The script refuses non-removable disks, disks over 256 GB, and disks with mounted system paths.

## Diagnostics on physical Raspberry Pi 4B

- **UART serial console (115200 8N1)**: Connect USB-TTL adapter to **GND (pin 6)**, **GPIO 14 TXD -> RX (pin 8)**, **GPIO 15 RXD -> TX (pin 10)**. `config.txt.append` enables `enable_uart=1` and `uart_2ndstage=1` for full boot telemetry from `start4.elf` through UEFI, Limine, and ZonderqOS.
- **Headless ACT LED fault code (GPIO 42)**: If an unrecoverable synchronous exception occurs during early boot in the RPi4 diagnostic build (`zbuild rpi4`), `__rpi4_sync_dump` prints `ESR`, decoded `EC`/`ISS`, `ELR`, `FAR`, `SPSR`, `SP`, and `SP_EL0` on UART and blinks the green **ACT LED in bursts of 4 short pulses**.
- **Runtime shell commands**:
  - `platdiag` (or alias `rpi4diag`): displays board/firmware, `MIDR_EL1`, cache/ISA, `CurrentEL`/`SPSel`/`VBAR`, GIC, Generic Timer + BCM2711 1 MHz cross-check, memory split, framebuffer PTE cache policy, PCIe, EMMC2 storage, UART pin mux, SoC temperature, and under-voltage flags. Pass `--serial` to mirror the report to UART.
  - `sysdoctor`: runs kernel + ARM64/RPi4 health checks (`arm64-el`, `arm64-timer`, `arm64-gic`, `arm64-fb`, `rpi4-mailbox`, `rpi4-power`, `rpi4-thermal`, `rpi4-ram-cap`, `rpi4-sdhci`).
  - `displayinfo`, `lscpu`, `lspci`, `lsblk`.
