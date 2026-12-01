using System.Globalization;

namespace OsNet.Remote
{
    /// <summary>
    /// <c>log --follow</c>: the live log (<c>GET /log/live</c>, Server-Sent Events), resumed after a lost connection at the
    /// last event's id, so no line is lost or repeated; across a new boot (another <c>X-Boot-Id</c>) from that boot's start.
    /// </summary>
    internal sealed class LiveLog(AdminClient client, TextWriter output, TextWriter notes)
    {
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

        /// <summary>Only the errors' entries, as the admin service recognises them (<c>errors</c>, 4-apps/web/Admin's <c>LogErrors</c>).</summary>
        public bool ErrorsOnly { get; init; }

        /// <summary>A text that ends the follow once a line holds it; null to follow until cancelled.</summary>
        public string Until { get; init; }

        /// <summary>Follows from <paramref name="from"/> (null: what is logged next) until <see cref="Until"/> is seen or <paramref name="cancellationToken"/> fires.</summary>
        /// <returns>Whether <see cref="Until"/> was seen.</returns>
        public async Task<bool> FollowAsync(long? from, CancellationToken cancellationToken)
        {
            string boot = null;
            long? lastId = null;
            bool lost = false;
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    using HttpResponseMessage response = await client.OpenLiveLogAsync(from, lastId, ErrorsOnly, cancellationToken);
                    string answered = AdminClient.BootId(response);
                    if (boot != null && answered != boot)
                    {
                        notes.WriteLine($"log: a new boot, {answered}: following from its start");
                        (boot, lastId, from) = (answered, null, 0);
                        continue;
                    }
                    boot = answered;
                    notes.WriteLine($"log: following {client.Address} (boot {boot}) from {(lastId ?? from)?.ToString(CultureInfo.InvariantCulture) ?? "the next line"}");
                    lost = false;
                    using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken));
                    if (await ReadEventsAsync(reader, id => lastId = id, cancellationToken))
                        return true;
                }
                catch (Exception e) when (!cancellationToken.IsCancellationRequested && e is HttpRequestException or IOException)
                {
                    if (!lost)
                        notes.WriteLine($"log: {client.Address}: {e.Message}; trying again");
                    lost = true;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                try
                {
                    await Task.Delay(RetryDelay, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            return false;
        }

        /// <summary>Hands each event's lines on, and its id once the event is whole; true once a line held <see cref="Until"/>.</summary>
        private async Task<bool> ReadEventsAsync(StreamReader reader, Action<long> committed, CancellationToken cancellationToken)
        {
            string kind = null;
            long? id = null;
            var data = new List<string>();
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                if (line.Length != 0)
                {
                    if (line.StartsWith("data:", StringComparison.Ordinal))
                        data.Add(line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..]);
                    else if (line.StartsWith("id: ", StringComparison.Ordinal))
                        id = long.Parse(line.AsSpan(4), CultureInfo.InvariantCulture);
                    else if (line.StartsWith("event: ", StringComparison.Ordinal))
                        kind = line[7..];
                    continue;
                }
                bool found = false;
                switch (kind)
                {
                    case "missed":
                        notes.WriteLine($"log: {string.Concat(data)} characters were no longer kept");
                        break;
                    case "reset":
                        notes.WriteLine($"log: the position was another boot's; from {string.Concat(data)}");
                        break;
                    case "boot":                    // the boot ID, which the response's X-Boot-Id already gave
                        break;
                    default:                        // lines: unnamed, or an error's entry (warn, fail, crit)
                        foreach (string text in data)
                        {
                            output.WriteLine(text);
                            found |= Until != null && text.Contains(Until, StringComparison.Ordinal);
                        }
                        output.Flush();
                        break;
                }
                if (id is { } position)
                    committed(position);
                if (found)
                    return true;
                (kind, id) = (null, null);
                data.Clear();
            }
            return false;
        }
    }
}
