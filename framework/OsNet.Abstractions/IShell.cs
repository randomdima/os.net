using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OsNet.Apps
{
    /// <summary>The host's command shell for an app that shows one (System-UI-Plan.md U5.1): the text console's commands, in a session of the caller's.</summary>
    public interface IShell
    {
        /// <summary>
        /// Runs a session on a thread of the host's: it writes its prompt and replies to <paramref name="output"/> and reads a
        /// command line at a time from <paramref name="input"/>, until <c>exit</c>, the end of input (a null line), or
        /// <paramref name="cancellationToken"/>, which is seen between commands. The apps it runs or starts print to
        /// <paramref name="output"/>, not the console.
        /// </summary>
        /// <returns>A task that completes when the session ends; faulted if a command failed it.</returns>
        Task RunSessionAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default);
    }
}
