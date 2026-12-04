using OsNet.Storage;

namespace OsNet.Platform
{
    /// <summary>
    /// What the BCL's OS ABI runs on: one file namespace, one terminal and one descriptor table for the whole system. The
    /// entry points are bound statically, so this state is static too; the host registers these same objects as its
    /// services and mounts its file systems here.
    /// </summary>
    /// <remarks>
    /// Usable before the host runs and after it stops (tests, the recovery shell): the ramdisk is mounted from the start,
    /// and the terminal falls back to the nucleus log.
    /// </remarks>
    public static class SystemAbi
    {
        public static Vfs FileSystem { get; } = CreateFileSystem();

        public static Terminal Terminal { get; } = new Terminal();

        public static DescriptorTable Descriptors { get; } = new DescriptorTable(Terminal);

        private static Vfs CreateFileSystem()
        {
            var vfs = new Vfs();
            foreach (VfsNode directory in RamdiskFileSystem.Directories())
                vfs.Mount(directory);
            vfs.Mount(EtcFileSystem.Directory());
            return vfs;
        }
    }
}
