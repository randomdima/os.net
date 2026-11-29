using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OsNet.Devices;
using OsNet.Storage;

namespace OsNet.Host
{
    /// <summary>The file systems to mount (configuration section <c>Storage</c>): directory name to block device name.</summary>
    /// <example><c>Storage.Mounts.data=disk1</c> on the kernel command line mounts the second disk at <c>/data</c>.</example>
    public sealed class StorageOptions
    {
        public const string Section = "Storage";

        public Dictionary<string, string> Mounts { get; set; } = new Dictionary<string, string> { ["disk"] = "disk0" };
    }

    /// <summary>
    /// Mounts the FAT file systems on the configured disks into the system's file namespace when the host starts, and
    /// unmounts them when it stops. A disk that is missing or holds no FAT volume is logged and skipped.
    /// </summary>
    internal sealed class StorageService(IServiceProvider services, Vfs files, IOptions<StorageOptions> options, ILogger<StorageService> logger)
        : IHostedService
    {
        /// <summary>stat's device numbers for mounted volumes start here (1 is the ramdisk).</summary>
        private const long FirstDeviceNumber = 2;

        private readonly List<string> _mounted = new List<string>();

        public Task StartAsync(CancellationToken cancellationToken)
        {
            long deviceNumber = FirstDeviceNumber;
            foreach ((string directory, string deviceName) in options.Value.Mounts)
            {
                try
                {
                    IBlockDevice device = services.GetKeyedService<IBlockDevice>(deviceName);
                    if (device == null)
                    {
                        logger.LogWarning("No block device {Device} for /{Directory}", deviceName, directory);
                        continue;
                    }
                    FatVolume volume = FatVolume.Mount(device);
                    if (volume == null)
                    {
                        logger.LogWarning("{Device} holds no FAT volume; /{Directory} is not mounted", deviceName, directory);
                        continue;
                    }
                    var fileSystem = new FatFileSystem(volume, directory, deviceNumber++);
                    if (files.Mount(fileSystem.Root) != 0)
                    {
                        logger.LogWarning("/{Directory} is taken; {Device} is not mounted", directory, deviceName);
                        continue;
                    }
                    _mounted.Add(directory);
                    logger.LogInformation("/{Directory} is the {Kind} file system on {Device} ({Size} MiB)", directory,
                        volume.IsFat32 ? "FAT32" : "FAT16", deviceName, device.SectorCount * (ulong)device.SectorSize / (1024 * 1024));
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Cannot mount {Device} at /{Directory}", deviceName, directory);
                }
            }
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            foreach (string directory in _mounted)
                files.Unmount(directory);
            _mounted.Clear();
            return Task.CompletedTask;
        }
    }
}
