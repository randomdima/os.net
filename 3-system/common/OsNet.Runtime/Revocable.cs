using System;
using System.Runtime.InteropServices;
using System.Threading;
using OsNet.Apps;

namespace OsNet.Runtime
{
    /// <summary>
    /// What a revocable proxy (OS-Plan.md §3.11) forwards to: an object of the app that exported or wrapped it, until that
    /// app stops. The proxy is of a shared type and the importer holds only it, so the exporting app's types and code stay
    /// unreferenced from outside, and it can be unloaded.
    /// </summary>
    public sealed class Revocable<T> : IRevocable where T : class
    {
        private T _target;
        private readonly IAppEnvironment _owner;

        public Revocable(T target, IAppEnvironment owner, string name)
        {
            _target = target;
            _owner = owner;
            Name = name;
        }

        public string Name { get; }

        /// <summary>The app whose object this is; null for the host's.</summary>
        public IAppEnvironment Owner => _owner;

        public bool IsRevoked => Volatile.Read(ref _target) == null;

        /// <exception cref="ServiceRevokedException">The owning app has stopped.</exception>
        public T Target => Volatile.Read(ref _target) ?? throw new ServiceRevokedException(Name);

        /// <summary>Cuts the proxy: calls in progress finish, later ones throw <see cref="ServiceRevokedException"/>.</summary>
        public void Revoke() => Volatile.Write(ref _target, null);

        /// <summary>For one call: the owner's scope, so what the call opens belongs to the owner.</summary>
        public App.Scope Enter() => App.Enter(_owner);

        object IRevocable.Target => Target;
    }

    /// <summary>A <see cref="Revocable{T}"/> whatever its contract: what a copying call (<see cref="CrossBroker"/>) dispatches to.</summary>
    public interface IRevocable
    {
        string Name { get; }

        IAppEnvironment Owner { get; }

        bool IsRevoked { get; }

        /// <exception cref="ServiceRevokedException">The owning app has stopped.</exception>
        object Target { get; }

        App.Scope Enter();

        void Revoke();
    }

    /// <summary>A revocable proxy (written by <c>OsNet.Generators</c>): what an app's <c>IServiceExports.Wrap</c> handed out.</summary>
    public interface IRevocableProxy
    {
        IRevocable Revocable { get; }
    }

    /// <summary>
    /// Names the revocable proxy of a contract interface, a class in the contract's own (shared) assembly with a constructor
    /// taking <see cref="Revocable{T}"/>. <c>OsNet.Generators</c> writes both for interfaces marked
    /// <see cref="ServiceContractAttribute"/>.
    /// </summary>
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class RevocableProxyAttribute(Type contract, Type proxy) : Attribute
    {
        public Type Contract => contract;
        public Type Proxy => proxy;
    }

    /// <summary>Marks an interface whose calls cross between apps: the proxy generator writes its revocable proxy.</summary>
    [AttributeUsage(AttributeTargets.Interface)]
    public sealed class ServiceContractAttribute : Attribute;

    /// <summary>The shared-type rule (OS-Plan.md §3.11): only types of shared assemblies cross between apps.</summary>
    public static unsafe class SharedTypes
    {
        [DllImport("osnet", EntryPoint = "OsNetApps_ObjectContext")]
        private static extern int ObjectContext(object obj);

        [DllImport("osnet", EntryPoint = "OsNetApps_TypeContext")]
        private static extern int TypeContext(nint methodTable);

        /// <summary>Whether <paramref name="type"/> comes from a shared assembly, not an app's own.</summary>
        public static bool IsShared(Type type) => TypeContext(type.TypeHandle.Value) == 0;

        /// <summary>The app whose private type <paramref name="value"/> has; 0 for a shared type or null.</summary>
        public static int OwnerOf(object value) => ObjectContext(value);

        /// <summary><paramref name="value"/>, if its type is shared.</summary>
        /// <exception cref="ArgumentException">Its type is private to an app.</exception>
        public static TValue Check<TValue>(TValue value)
        {
            if (value is object boxed && ObjectContext(boxed) != 0)
                throw new ArgumentException($"{boxed.GetType()} is private to an app: only shared types cross between apps; wrap the object in a revocable proxy (IServiceExports.Wrap)");
            return value;
        }
    }
}
