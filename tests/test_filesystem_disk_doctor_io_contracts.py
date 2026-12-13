"""I/O error-handling contracts for Disk Doctor and the FAT32 diagnostic helper.

Static source contracts only: no Cosmos build, no QEMU and no physical or
image disk access. Disk Doctor must stay read-only and fail closed (an
incomplete scan) on I/O and non-I/O scan failures alike.
"""
import pathlib
import unittest

ROOT = pathlib.Path(__file__).resolve().parents[1]
DOCTOR = ROOT / "source/Storage/DiskDoctor.cs"
HELPER = ROOT / "source/SystemCore/Diagnostics/Fat32DiagnosticHelper.cs"
CMD = ROOT / "source/Shell/Commands/CmdDiskDoctor.cs"


class DiskDoctorIoContracts(unittest.TestCase):
    def test_constructor_rejects_impossible_sector_geometry_before_buffers(self):
        source = DOCTOR.read_text(encoding="utf-8")
        start = source.index("internal DiskDoctor(")
        end = source.index("internal bool Run(", start)
        body = source[start:end]
        self.assertIn("sectorSize < 512 || sectorSize > 4096", body)
        self.assertIn("(sectorSize & (sectorSize - 1)) != 0", body)
        self.assertIn("throw new ArgumentOutOfRangeException(nameof(sectorSize)", body)
        self.assertIn("throw new ArgumentOutOfRangeException(nameof(blocks)", body)
        self.assertIn("read ?? throw new ArgumentNullException(nameof(read))", body)
        self.assertIn("output ?? throw new ArgumentNullException(nameof(output))", body)
        # Validation must precede the sector-buffer allocations.
        self.assertLess(body.index("ArgumentOutOfRangeException"),
                        body.index("fat = new byte[sectorSize]"))

    def test_run_fails_closed_on_io_and_non_io_scan_errors(self):
        source = DOCTOR.read_text(encoding="utf-8")
        start = source.index("internal bool Run(")
        end = source.index("private bool ReadGeometry()", start)
        body = source[start:end]
        io_catch = body.index("catch (IOException ex)")
        self.assertIn('Issue("READ_IO", ex.Message);', body[io_catch:])
        generic_catch = body.index("catch (Exception ex)", io_catch)
        self.assertLess(io_catch, generic_catch)
        self.assertIn('Issue("SCAN_ERROR"', body[generic_catch:])
        self.assertIn("return Finish(false);", body[generic_catch:])
        # The cluster map is released on every exit path, errors included.
        self.assertIn("finally", body)
        self.assertIn("clusterMap = null;", body)

    def test_read_errors_keep_partition_lba_area_and_inner_exception(self):
        source = DOCTOR.read_text(encoding="utf-8")
        self.assertIn("is outside the partition", source)
        self.assertIn('throw new IOException($"{area} at partition LBA {lba}: {ex.Message}", ex);', source)

    def test_allocation_progress_cannot_underflow_uint(self):
        source = DOCTOR.read_text(encoding="utf-8")
        self.assertNotIn("(first + count - 2)", source)
        self.assertIn("ulong completed = (ulong)first + count;", source)
        self.assertIn("completed >= 2 ? completed - 2 : 0UL", source)

    def test_doctor_has_no_write_path_and_keeps_ram_limit(self):
        source = DOCTOR.read_text(encoding="utf-8")
        self.assertNotIn("WriteBlock", source)
        self.assertNotIn("FileStream", source)
        self.assertIn("MaximumBitmapBytes = 8 * 1024 * 1024", source)
        self.assertIn('Issue("SCAN_LIMIT"', source)


class Fat32DiagnosticIoContracts(unittest.TestCase):
    def test_payload_is_verified_byte_for_byte_not_only_by_sum(self):
        source = HELPER.read_text(encoding="utf-8")
        start = source.index("uint actualSum = 0;")
        end = source.index('return (true, "4KB write, read & checksum OK"', start)
        body = source[start:end]
        self.assertIn("readBuf[i] != (byte)((i * 31 + 7) & 0xFF)", body)
        self.assertIn('"FAT32 checksum mismatch"', body)
        self.assertIn('"FAT32 data mismatch"', body)
        self.assertLess(body.index('"FAT32 checksum mismatch"'),
                        body.index('"FAT32 data mismatch"'))

    def test_io_errors_are_distinguished_from_other_failures(self):
        source = HELPER.read_text(encoding="utf-8")
        io_catch = source.index("catch (IOException ex)")
        generic_catch = source.index("catch (Exception ex)", io_catch)
        self.assertLess(io_catch, generic_catch)
        self.assertIn('"FAT32 I/O error: "', source[io_catch:generic_catch])
        self.assertIn('"io_error"', source[io_catch:generic_catch])
        self.assertIn('"FAT32 exception: "', source[generic_catch:])

    def test_verified_mount_and_no_overwrite_guards_remain_first(self):
        source = HELPER.read_text(encoding="utf-8")
        self.assertIn("Disk.IsVerifiedPersistentDataRootMounted", source)
        self.assertIn("FileMode.CreateNew", source)
        self.assertIn("Diagnostic directory already exists: refusing to overwrite", source)
        self.assertIn("fileCreated && File.Exists(testFile)", source)
        self.assertIn("directoryCreated && Directory.Exists(diagDir)", source)


class DiskDoctorCommandContracts(unittest.TestCase):
    def test_command_stays_root_only_and_read_only(self):
        source = CMD.read_text(encoding="utf-8")
        self.assertIn("SecurityContext.CurrentUid != 0", source)
        self.assertIn("partition.ReadBlock(lba, 1, buffer)", source)
        self.assertNotIn("WriteBlock", source)
        self.assertIn("read-only", source)


if __name__ == "__main__":
    unittest.main()
