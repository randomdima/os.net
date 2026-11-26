using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OsNet.Drivers.Display;
using OsNet.Platform;

namespace OsNet.Host
{
    /// <summary>
    /// Puts the console on the framebuffer while the host runs (Tech-Debt R12): the terminal draws there, and the nucleus
    /// log stays on serial. When the host stops, the framebuffer goes back to the nucleus for its recovery shell.
    /// </summary>
    internal sealed class TerminalService(Terminal terminal, ILogger<TerminalService> logger) : IHostedService
    {
        public const string FontPath = "/system/ter-v16n.psf";

        private FramebufferScreen _screen;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            byte[] font;
            try
            {
                font = File.ReadAllBytes(FontPath);
            }
            catch (IOException e)
            {
                logger.LogWarning("No console font ({Message}); the console stays on serial and the nucleus's screen", e.Message);
                return Task.CompletedTask;
            }
            _screen = FramebufferScreen.Claim(font);
            if (_screen == null)
            {
                logger.LogInformation("No framebuffer for the terminal; the console is serial only");
                return Task.CompletedTask;
            }
            terminal.Attach(_screen);
            logger.LogInformation("Terminal on the {Width}x{Height} framebuffer, {Columns}x{Rows} cells",
                _screen.PixelWidth, _screen.PixelHeight, _screen.Columns, _screen.Rows);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            if (_screen != null)
            {
                terminal.Detach(_screen);
                _screen.Dispose();
                _screen = null;
            }
            return Task.CompletedTask;
        }
    }
}
