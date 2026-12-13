# Beta stabilization progress

- Branch: stabilization/beta-audit, based on a578d1e9.
- Audit logs backed up in ~/.local/state/zonderqos/beta-audit-a578d1e9.
- P0: replacement USB preflight and signed HTTPS staging implemented in tools/flash-clean-to-usb.* and tools/zupdate-cloud-sync.*. 14 targeted tests passed. USB now writes the selected complete ISO without the legacy hard-coded partition layout. OTA requires a configured HTTPS release directory and an explicit mounted ZONDERQDATA volume.
- P1/P2: pending.
