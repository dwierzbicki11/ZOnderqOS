# Release trust root

`zonderq-release-ed25519.pub` is the **public** Ed25519 key that signs ZonderqOS
OTA update manifests. `ZonderqOS.csproj` compiles it into every kernel
(target `ZonderqProvisionReleaseKey`), so all builds of a given commit trust
the same signer. `zupdate status` shows the compiled-in key id.

- Create the key pair once with `tools/release-keygen.sh`. The private key goes
  to `~/.config/zonderqos/release/` and must never be committed or copied into
  an ISO. Back it up offline.
- Without this file the kernel builds with a warning and refuses every update
  package (fail-closed). `tools/release.sh` refuses to build without it.
- Rotating the key means installed systems stop accepting updates until they
  are reinstalled with a kernel that trusts the new key.
