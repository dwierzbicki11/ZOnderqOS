# ZonderqOS on the Raspberry Pi 4 (ARM64, experimental)

ZonderqOS Live runs from RAM on a Raspberry Pi 4 Model B, booted through the
pftf UEFI firmware and Limine. Tested on a Pi 4B 4 GB.

## What works

- Boot to the ZonderqOS desktop on HDMI (1280x720, both micro-HDMI ports)
- USB keyboard and mouse on the four USB-A ports (VL805 xHCI, on-board hub)
- Kernel log on the serial console: GPIO 14 (TX, pin 8) / GPIO 15 (RX, pin 10), 115200 8N1

## Not yet

- No storage: the SD card and USB drives are not used as disks (Live mode only,
  nothing is saved across reboots)
- No Ethernet, Wi-Fi, Bluetooth or audio
- At most 3 GB of RAM is used (UEFI firmware default)
- No OTA updates for this build

## Write the SD card (Linux)

Needs a microSD card of 1 GB or more. **The whole card is erased.**

```
lsblk -o NAME,SIZE,RM,TRAN,MODEL      # find the card, e.g. sdb or mmcblk0
sudo ./make-rpi4-sd.sh /dev/sdX          # dry run: shows the card, writes nothing
sudo ./make-rpi4-sd.sh /dev/sdX --apply  # erase and write
```

The script refuses non-removable disks, disks over 256 GB and disks with a
mounted system path.

Manual alternative (any OS): format the card as one FAT32 partition, copy the
contents of `fw/` to its root, then copy `BOOTAA64.EFI` to `EFI/BOOT/`,
`ZonderqOS.elf` to `boot/` and `limine.conf` to `boot/limine/`.

## Boot

1. Connect the monitor (micro-HDMI, HDMI0 is next to the USB-C power port),
   keyboard and mouse, then power on.
2. UEFI starts, then the Limine menu, which boots ZonderqOS after 10 seconds.

Check the files with `sha256sum -c SHA256SUMS`.
