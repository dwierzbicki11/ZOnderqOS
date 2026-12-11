using System;
using Cosmos.Kernel.System.Storage;
using ZonderqOS.Storage;

namespace ZonderqOS.Commands
{
    public sealed class CmdDiskDoctor : ICommand
    {
        public string Name => "diskdoctor";
        public string Description => "Inspect or scan a FAT32 partition in read-only mode";

        public void Execute(string[] args, ref string currentPath)
        {
            CommandIO.LastCommandSuccess = false;
            if (!SecurityContext.IsAuthenticated || SecurityContext.CurrentUid != 0)
            {
                CommandIO.WriteLine("diskdoctor: root authentication required.");
                return;
            }

            bool info = args.Length >= 2 && args[1] == "info";
            bool scan = args.Length >= 2 && args[1] == "scan";
            bool readData = scan && args.Length == 4 && args[3] == "--read-data";
            if ((!info && !scan) || (args.Length != 3 && !readData) ||
                !int.TryParse(args[2], out int index) || index < 0)
            {
                CommandIO.WriteLine("Usage: diskdoctor info <partition-index> | diskdoctor scan <partition-index> [--read-data]");
                CommandIO.WriteLine("Use lsblk to find the partition index (partN).");
                return;
            }

            try
            {
                var partitions = StorageManager.Partitions;
                if (partitions == null || index >= partitions.Count)
                {
                    CommandIO.WriteLine($"diskdoctor: partition {index} not found.");
                    return;
                }

                var partition = partitions[index];
                ulong blockSize = (ulong)partition.BlockSize;
                if (blockSize != 512 && blockSize != 1024 && blockSize != 2048 && blockSize != 4096)
                {
                    CommandIO.WriteLine($"diskdoctor: unsupported logical block size {blockSize}.");
                    return;
                }

                CommandIO.WriteLine($"Disk Doctor | part{index} | read-only | {(info ? "information" : readData ? "metadata and data reads" : "metadata scan")}");
                if (scan)
                    CommandIO.WriteLine("Keep the volume idle during this scan. Concurrent writes can invalidate results.");
                var doctor = new DiskDoctor((int)blockSize, partition.BlockCount,
                    (lba, buffer) => partition.ReadBlock(lba, 1, buffer),
                    line => CommandIO.WriteLine(line), readData);
                CommandIO.LastCommandSuccess = doctor.Run(info);
            }
            catch (Exception ex)
            {
                CommandIO.WriteLine("diskdoctor: " + ex.Message);
            }
        }
    }
}
