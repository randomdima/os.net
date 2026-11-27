using OsNet.Network;

namespace OsNet.Platform
{
    /// <summary>
    /// The network the socket ABI runs on: one stack and one resolver for the whole system, as <see cref="SystemAbi"/>
    /// holds the files. Loopback works from the start; the host attaches the interface it finds and configures it.
    /// </summary>
    /// <remarks>Apart from <see cref="SystemAbi"/>, so the file ABI's first use does not start the network's timers.</remarks>
    public static class SystemNetwork
    {
        public static NetworkStack Stack { get; } = new NetworkStack();

        public static DnsResolver Resolver { get; } = new DnsResolver(Stack);
    }
}
