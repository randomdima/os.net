using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OsNet.Runtime;

namespace OsNet.Samples.Greeting
{
    /// <summary>A service one app exports and others import, by reference.</summary>
    [ServiceContract]
    public interface IGreeter
    {
        string Greet(string name);

        Task<string> GreetAsync(string name, CancellationToken cancellationToken);

        /// <summary>An immutable object of a shared type, passed by reference.</summary>
        GreetingCard Card(string name);

        /// <summary>A mutable collection of a shared type, passed by reference: both apps see the same list.</summary>
        IList<string> Guests { get; }

        /// <summary>A callback from the importer: it must cross as a revocable proxy (<c>IServiceExports.Wrap</c>).</summary>
        void Subscribe(IGreetingListener listener);

        /// <summary>How many greetings so far.</summary>
        int Count { get; }
    }

    [ServiceContract]
    public interface IGreetingListener
    {
        void Greeted(GreetingCard card);
    }

    public sealed record GreetingCard(string To, string Text, DateTime At);
}
