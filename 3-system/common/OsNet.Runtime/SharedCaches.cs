using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OsNet.Runtime
{
    /// <summary>
    /// What shared libraries cache about an unloading context's types (Tech-Debt R41, Desktop-Plan.md DT3): on os.net
    /// ASP.NET Core's Blazor (<c>Microsoft.AspNetCore.Components*</c>) is a shared framework, whose static caches keep
    /// component types, their reflection and their apps' services for the process's life, and so keep every Blazor app's
    /// context loaded. A context's unload (an app's, or one app code made) removes the entries that name its types, and
    /// empties the caches that singletons keep, which name them only through their apps' assemblies.
    /// </summary>
    /// <remarks>Caches only: the next render rebuilds what it needs.</remarks>
    public static unsafe class SharedCaches
    {
        [DllImport("osnet", EntryPoint = "OsNetApps_TypeContext")]
        private static extern int TypeContext(nint methodTable);

        [DllImport("osnet", EntryPoint = "OsNetApps_StaticsInUse")]
        private static extern int StaticsInUse(IntPtr methodTable);

        [DllImport("osnet", EntryPoint = "OsNetApps_ObjectContext")]
        private static extern int ObjectContext(object obj);

        private const BindingFlags Statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags Instances = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        /// <summary>Removes context <paramref name="context"/>'s entries from Blazor's static caches; the number removed.</summary>
        public static int ForgetBlazor(int context)
        {
            int removed = 0;
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.GetName().Name?.StartsWith("Microsoft.AspNetCore.Components", StringComparison.Ordinal) != true)
                    continue;
                Type[] types;
                try
                {
                    types = assembly.GetTypes();
                }
                catch (Exception)
                {
                    continue;                                           // not on this image
                }
                foreach (Type type in types)
                {
                    // A type whose statics nobody touched caches nothing, and reading them would run its class constructor.
                    if (type.ContainsGenericParameters || StaticsInUse(type.TypeHandle.Value) == 0)
                        continue;
                    foreach (FieldInfo field in type.GetFields(Statics))
                    {
                        if (field.IsLiteral || field.FieldType.ContainsGenericParameters)
                            continue;
                        object value = field.GetValue(null);
                        if (value is IDictionary dictionary)
                            removed += Remove(dictionary, context);
                        else if (value != null && value.GetType().Assembly == assembly)
                            removed += ForgetInstanceCaches(value, context);    // a singleton's caches (RouteTableFactory.Instance)
                    }
                }
            }
            return removed;
        }

        private static int Remove(IDictionary dictionary, int context)
        {
            var stale = new List<object>();
            foreach (DictionaryEntry entry in dictionary)
            {
                if (Of(entry.Key, context) || Of(entry.Value, context))
                    stale.Add(entry.Key);
            }
            foreach (object key in stale)
                dictionary.Remove(key);
            return stale.Count;
        }

        /// <summary>The entries of a singleton's dictionaries that name the context, its keys' fields looked into once (RouteKey's app assembly).</summary>
        private static int ForgetInstanceCaches(object singleton, int context)
        {
            int removed = 0;
            foreach (FieldInfo field in singleton.GetType().GetFields(Instances))
            {
                if (field.GetValue(singleton) is not IDictionary { Count: > 0 } cache)
                    continue;
                var stale = new List<object>();
                foreach (DictionaryEntry entry in cache)
                {
                    if (Of(entry.Key, context) || OfFields(entry.Key, context))
                        stale.Add(entry.Key);
                }
                foreach (object key in stale)
                    cache.Remove(key);
                removed += stale.Count;
            }
            return removed;
        }

        private static bool OfFields(object value, int context)
        {
            if (value == null)
                return false;
            foreach (FieldInfo field in value.GetType().GetFields(Instances))
            {
                if (!field.FieldType.IsValueType && Of(field.GetValue(value), context))
                    return true;
            }
            return false;
        }

        [DllImport("osnet", EntryPoint = "OsNetApps_ContextHasAssembly")]
        private static extern int ContextHasAssembly(int context, char* name, int length);

        private static bool Of(object value, int context) => value switch
        {
            null => false,
            Type type => OfType(type, context),
            MemberInfo member => member.DeclaringType is { } declaring && OfType(declaring, context),
            Assembly assembly => OfAssembly(assembly, context),
            ITuple tuple => AnyOf(tuple, context),
            _ => ObjectContext(value) == context,
        };

        /// <summary>Whether the context, live or unloading, loaded an assembly of this one's name (an app's own assembly, by its unique name).</summary>
        private static bool OfAssembly(Assembly assembly, int context)
        {
            string name = assembly.GetName().Name;
            if (string.IsNullOrEmpty(name))
                return false;
            fixed (char* chars = name)
                return ContextHasAssembly(context, chars, name.Length) != 0;
        }

        private static bool OfType(Type type, int context)
            => !type.ContainsGenericParameters && TypeContext(type.TypeHandle.Value) == context;

        private static bool AnyOf(ITuple tuple, int context)
        {
            for (int i = 0; i < tuple.Length; i++)
            {
                if (Of(tuple[i], context))
                    return true;
            }
            return false;
        }
    }
}
