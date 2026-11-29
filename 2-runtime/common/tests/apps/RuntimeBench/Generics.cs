using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace OsNet.Apps.RuntimeBench
{
    public static class GenericCounter<T>
    {
        public static int Count;
    }

    public sealed class Holder<T> where T : class
    {
        private readonly T _value;

        public Holder(T value) => _value = value;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public bool Matches(T other) => EqualityComparer<T>.Default.Equals(_value, other);
    }

    public abstract class Visitor
    {
        public abstract int Visit<T>(T value) where T : class;
    }

    public sealed class LengthVisitor : Visitor
    {
        public override int Visit<T>(T value) => value is string text ? text.Length : 1;
    }

    /// <summary>
    /// Generic code over reference types. CoreCLR shares it between instantiations and finds what depends on T through
    /// the generic dictionary; os.net compiles every instantiation exactly, but resolves generic virtual methods through a
    /// lookup helper at each call.
    /// </summary>
    public static class Generics
    {
        public static Holder<string> TextHolder = new Holder<string>("holder");
        public static string[] Candidates = { "holder", "other", new string("holder".AsSpan()), "x" };
        public static Visitor AnyVisitor = new LengthVisitor();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Touch<T>() => ++GenericCounter<T>.Count;

        public static long SharedStatic(int n)
        {
            GenericCounter<string>.Count = 0;
            GenericCounter<object>.Count = 0;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += (i & 1) == 0 ? Touch<string>() : Touch<object>();
            return sum;
        }

        public static long SharedComparer(int n)
        {
            Holder<string> holder = TextHolder;
            string[] candidates = Candidates;
            long hits = 0;
            for (int i = 0; i < n; i++)
            {
                if (holder.Matches(candidates[i & 3]))
                    hits += i;
            }
            return hits;
        }

        public static long Virtual(int n)
        {
            Visitor visitor = AnyVisitor;
            string[] candidates = Candidates;
            long sum = 0;
            for (int i = 0; i < n; i++)
                sum += visitor.Visit(candidates[i & 3]);
            return sum;
        }
    }
}
