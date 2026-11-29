using System;
using System.Collections.Generic;
using System.Reflection;
using OsNet.Apps;
using OsNet.Runtime;

namespace OsNet.Host.Apps
{
    /// <summary>
    /// The registry behind <see cref="IServiceExports"/> (OS-Plan.md §3.11): exported services and wrapped objects, each
    /// behind one <see cref="Revocable{T}"/> that every proxy for it shares, revoked together when the owning app stops.
    /// </summary>
    internal sealed class ServiceExports
    {
        private sealed class Export(string name, Type contract, object revocable, Action revoke, int owner)
        {
            public string Name => name;
            public Type Contract => contract;
            public object Revocable => revocable;
            public int Owner => owner;
            public void Revoke() => revoke();
        }

        private readonly Dictionary<string, Export> _byName = new Dictionary<string, Export>();
        private readonly List<Export> _all = new List<Export>();
        private readonly object _gate = new object();

        public void Add<TContract>(IAppEnvironment owner, string name, TContract service) where TContract : class
        {
            ArgumentNullException.ThrowIfNull(service);
            Type proxy = ProxyType(typeof(TContract));
            var revocable = new Revocable<TContract>(service, owner, name);
            var export = new Export(name, typeof(TContract), revocable, revocable.Revoke, owner?.Id ?? 0);
            lock (_gate)
            {
                if (!_byName.TryAdd(name, export))
                    throw new InvalidOperationException($"a service named {name} is exported already");
                _all.Add(export);
            }
        }

        public TContract Import<TContract>(string name) where TContract : class
        {
            Export export;
            lock (_gate)
            {
                if (!_byName.TryGetValue(name, out export))
                    return null;
            }
            if (export.Contract != typeof(TContract))
                throw new InvalidCastException($"{name} is exported as {export.Contract}, not {typeof(TContract)}");
            return (TContract)Activator.CreateInstance(ProxyType(typeof(TContract)), export.Revocable);
        }

        /// <summary>
        /// Exports a service of an isolated app (OS-Plan.md §3.11): <paramref name="service"/> is a copying proxy to it, of
        /// <paramref name="contract"/>; importers get a revocable proxy over it, cut when the isolated app stops.
        /// </summary>
        public void AddRemote(IAppEnvironment owner, string name, Type contract, object service)
        {
            ArgumentNullException.ThrowIfNull(service);
            ProxyType(contract);
            var revocable = (IRevocable)Activator.CreateInstance(typeof(Revocable<>).MakeGenericType(contract), service, owner, name);
            var export = new Export(name, contract, revocable, revocable.Revoke, owner?.Id ?? 0);
            lock (_gate)
            {
                if (!_byName.TryAdd(name, export))
                    throw new InvalidOperationException($"a service named {name} is exported already");
                _all.Add(export);
            }
        }

        /// <summary>What <paramref name="name"/> is exported as, for a copying proxy in another universe; null if nothing is.</summary>
        /// <exception cref="InvalidCastException">It is exported under another contract.</exception>
        public IRevocable ImportRevocable(string name, Type contract)
        {
            Export export;
            lock (_gate)
            {
                if (!_byName.TryGetValue(name, out export))
                    return null;
            }
            if (export.Contract != contract)
                throw new InvalidCastException($"{name} is exported as {export.Contract}, not {contract}");
            return (IRevocable)export.Revocable;
        }

        public TContract Wrap<TContract>(IAppEnvironment owner, TContract target) where TContract : class
        {
            ArgumentNullException.ThrowIfNull(target);
            Type proxy = ProxyType(typeof(TContract));
            var revocable = new Revocable<TContract>(target, owner, typeof(TContract).Name);
            lock (_gate)
                _all.Add(new Export(null, typeof(TContract), revocable, revocable.Revoke, owner?.Id ?? 0));
            return (TContract)Activator.CreateInstance(proxy, revocable);
        }

        /// <summary>Revokes everything app <paramref name="owner"/> exported or wrapped: its proxies throw from now on.</summary>
        public int RevokeOwnedBy(int owner)
        {
            var revoked = new List<Export>();
            lock (_gate)
            {
                _all.RemoveAll(export =>
                {
                    if (export.Owner != owner)
                        return false;
                    revoked.Add(export);
                    if (export.Name != null)
                        _byName.Remove(export.Name);
                    return true;
                });
            }
            foreach (Export export in revoked)
                export.Revoke();
            return revoked.Count;
        }

        /// <summary>The names exported now, with their owners.</summary>
        public List<(string Name, Type Contract, int Owner)> Exported()
        {
            lock (_gate)
            {
                var result = new List<(string, Type, int)>();
                foreach (Export export in _byName.Values)
                    result.Add((export.Name, export.Contract, export.Owner));
                return result;
            }
        }

        /// <summary>The shared-type rule at the border: the contract is a shared interface, and its assembly names its proxy.</summary>
        private static Type ProxyType(Type contract)
        {
            if (!contract.IsInterface || !SharedTypes.IsShared(contract))
                throw new ArgumentException($"{contract} is not an interface of a shared assembly: only those cross between apps");
            foreach (RevocableProxyAttribute attribute in contract.Assembly.GetCustomAttributes<RevocableProxyAttribute>())
            {
                if (attribute.Contract == contract)
                    return attribute.Proxy;
            }
            throw new ArgumentException($"{contract} has no revocable proxy: mark it [ServiceContract] and reference OsNet.Generators");
        }
    }

    /// <summary>One app's view of <see cref="ServiceExports"/>: what it exports or wraps is its own, revoked when it stops.</summary>
    internal sealed class AppServiceExports(ServiceExports registry, IAppEnvironment app) : IServiceExports
    {
        public void Export<TContract>(string name, TContract service) where TContract : class => registry.Add(app, name, service);

        public TContract Import<TContract>(string name) where TContract : class => registry.Import<TContract>(name);

        public TContract Wrap<TContract>(TContract target) where TContract : class => registry.Wrap(app, target);
    }
}
