namespace OsNet.Apps
{
    /// <summary>
    /// What a host service keeps per app beyond descriptors (OS-Plan.md D31), such as Vulkan instances: the app manager
    /// releases it when the app's scope ends, as it closes the app's descriptors.
    /// </summary>
    public interface IAppResources
    {
        /// <summary>What they are, for logs.</summary>
        string Kind { get; }

        int CountOwnedBy(int app);

        /// <summary>Releases what <paramref name="app"/> owns, whatever it was doing with it; returns how many.</summary>
        int ReleaseOwnedBy(int app);
    }
}
