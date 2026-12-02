using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace OsNet.Host
{
    /// <summary>
    /// A service that must stop its device before an in-place reload, and may hand the next boot words for its command
    /// line about what it left (GPU-Device-Plan.md §4.3: the AMD driver's <c>Gpu.Amd.Previous</c>). The host's stop
    /// runs after the image is prepared, too late to put anything on the new command line; this runs before.
    /// </summary>
    internal interface IReloadParticipant
    {
        /// <summary>A name for the log.</summary>
        string ReloadName { get; }

        /// <summary>Lower goes first; ties in name order.</summary>
        int ReloadOrder { get; }

        /// <summary>Stops the device and returns words for the new boot's command line, or null for none.</summary>
        string PrepareForReload(TextWriter output);
    }

    /// <summary>
    /// The host's reload participants, asked in <see cref="IReloadParticipant.ReloadOrder"/> before a reload's image is
    /// prepared. A participant that throws is logged and skipped: a reload is how a stuck machine is fixed, so no device
    /// may block it.
    /// </summary>
    internal sealed class ReloadParticipants(IEnumerable<IReloadParticipant> participants, ILogger<ReloadParticipants> logger)
    {
        /// <summary>Every participant's words, joined by spaces in order; empty when none has any.</summary>
        public string Prepare(TextWriter output)
        {
            var words = new List<string>();
            foreach (IReloadParticipant participant in participants.OrderBy(p => p.ReloadOrder).ThenBy(p => p.ReloadName, StringComparer.Ordinal))
            {
                try
                {
                    string given = participant.PrepareForReload(output)?.Trim();
                    if (!string.IsNullOrEmpty(given))
                        words.Add(given);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "reload: {Participant} did not prepare: {Reason}", participant.ReloadName, e.Message);
                    output?.WriteLine($"reload: {participant.ReloadName} did not prepare ({e.Message}); reloading anyway");
                }
            }
            return string.Join(' ', words);
        }
    }
}
