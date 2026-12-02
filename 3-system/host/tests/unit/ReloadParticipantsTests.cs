using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Logging.Abstractions;
using OsNet.Host;

namespace OsNet.Kernel.HostTests
{
    /// <summary>The host's reload participants: asked in their order, their words joined, a throwing one skipped.</summary>
    public class ReloadParticipantsTests
    {
        private sealed class Participant(string name, int order, string words, List<string> asked, bool throws = false) : IReloadParticipant
        {
            public string ReloadName => name;
            public int ReloadOrder => order;

            public string PrepareForReload(TextWriter output)
            {
                asked.Add(name);
                return throws ? throw new InvalidOperationException($"{name} is stuck") : words;
            }
        }

        [Fact]
        public void AsksInOrderAndJoinsTheWords()
        {
            var asked = new List<string>();
            var reload = new ReloadParticipants(
                [new Participant("c", 5, "C=3", asked), new Participant("b", 0, null, asked), new Participant("a", 0, " A=1 ", asked), new Participant("d", -1, "", asked)],
                NullLogger<ReloadParticipants>.Instance);
            Assert.Equal("A=1 C=3", reload.Prepare(TextWriter.Null));
            Assert.Equal(["d", "a", "b", "c"], asked);
        }

        [Fact]
        public void AThrowingParticipantDoesNotStopTheReload()
        {
            var asked = new List<string>();
            var output = new StringWriter();
            var reload = new ReloadParticipants(
                [new Participant("first", 0, "X=1", asked, throws: true), new Participant("second", 1, "Y=2", asked)],
                NullLogger<ReloadParticipants>.Instance);
            Assert.Equal("Y=2", reload.Prepare(output));
            Assert.Equal(["first", "second"], asked);
            Assert.Contains("reload: first did not prepare (first is stuck); reloading anyway", output.ToString());
        }

        [Fact]
        public void NoParticipantsNoWords()
            => Assert.Equal("", new ReloadParticipants([], NullLogger<ReloadParticipants>.Instance).Prepare(null));
    }
}
