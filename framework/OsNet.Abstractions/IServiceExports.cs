using System;

namespace OsNet.Apps
{
    /// <summary>
    /// Services apps share by reference (OS-Plan.md §3.11). An app exports an object under a contract interface; others
    /// import a revocable proxy for it. When the exporting app stops, its proxies are cut: later calls throw
    /// <see cref="ServiceRevokedException"/>, and the importer keeps running.
    /// </summary>
    /// <remarks>
    /// Contracts, and every type an object passed through them may have, come from shared assemblies (the BCL, the ramdisk's
    /// <c>/system</c>, <c>/disk/shared</c>): an app's private types never cross. A private object that must cross, such as a
    /// callback, crosses as a proxy from <see cref="Wrap{TContract}"/>.
    /// </remarks>
    public interface IServiceExports
    {
        /// <summary>Exports <paramref name="service"/> as <paramref name="name"/>; it is revoked when the calling app stops.</summary>
        /// <exception cref="ArgumentException"><typeparamref name="TContract"/> is not an interface of a shared assembly, or it has no proxy.</exception>
        /// <exception cref="InvalidOperationException">The name is exported already.</exception>
        void Export<TContract>(string name, TContract service) where TContract : class;

        /// <summary>A proxy for the service exported as <paramref name="name"/>; null if none is.</summary>
        TContract Import<TContract>(string name) where TContract : class;

        /// <summary>A proxy for <paramref name="target"/>, cut when the calling app stops: how an app hands out one of its objects.</summary>
        TContract Wrap<TContract>(TContract target) where TContract : class;
    }

    /// <summary>The app behind a proxy (<see cref="IServiceExports"/>) has stopped, or the proxy was revoked.</summary>
    public sealed class ServiceRevokedException(string service) : ObjectDisposedException(service, "The app that provided this service has stopped.");
}
