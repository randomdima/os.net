using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using OsNet.GpuHarness;
using OsNet.Qemu;

namespace OsNet.SystemTest
{
    /// <summary>The image QEMU last sent for the guest's cursor: its hot spot, size and pixels as 0xAARRGGBB.</summary>
    internal sealed class VncCursor
    {
        public bool Received { get; set; }
        public int HotX { get; set; }
        public int HotY { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public uint[] Pixels { get; set; }

        public uint Pixel(int x, int y) => Pixels[y * Width + x];
    }

    /// <summary>A client of QEMU's VNC server (RFB 3.8, no authentication) on its Unix socket.</summary>
    internal static class Vnc
    {
        private const int AlphaCursor = -314;
        private const int ExtendedDesktopSize = -308;

        private static byte[] Receive(Socket vnc, int count)
        {
            var data = new byte[count];
            int have = 0;
            while (have < count)
            {
                int n = vnc.Receive(data, have, Math.Min(count - have, 1 << 20), SocketFlags.None);
                if (n == 0)
                    throw new IOException("the VNC server closed the connection");
                have += n;
            }
            return data;
        }

        /// <summary>The version and the 'None' security type, and ClientInit (shared); returns the server's init: its size.</summary>
        private static (int Width, int Height) Handshake(Socket vnc, Func<string, Exception> fail)
        {
            Receive(vnc, 12);
            vnc.SendAll("RFB 003.008\n"u8);
            byte[] types = Receive(vnc, Receive(vnc, 1)[0]);
            if (!types.Contains((byte)1))
                throw fail($"no 'None' security type in [{string.Join(", ", types)}]");
            vnc.SendAll([1]);
            if (BinaryPrimitives.ReadUInt32BigEndian(Receive(vnc, 4)) != 0)
                throw fail("security handshake failed");
            vnc.SendAll([1]);                                       // ClientInit: shared
            byte[] size = Receive(vnc, 4);
            Receive(vnc, 16);                                       // pixel format
            Receive(vnc, (int)BinaryPrimitives.ReadUInt32BigEndian(Receive(vnc, 4)));     // name
            return (BinaryPrimitives.ReadUInt16BigEndian(size), BinaryPrimitives.ReadUInt16BigEndian(size.AsSpan(2)));
        }

        /// <summary>
        /// The screen as QEMU's VNC server has it. With egl-headless, QEMU reads a GL scanout (a texture, or a dma-buf it
        /// imported: a blob scanned out in place) back into the console's surface on every flush, so this sees what a
        /// display would, where screendump cannot ("no surface").
        /// </summary>
        /// <remarks>
        /// The guest's cursor is not in it: QEMU sends the cursor's image apart, to clients that ask for it, and never its
        /// position. With <paramref name="cursor"/> the client asks (the alpha-cursor pseudo-encoding), and gets the image
        /// QEMU last sent.
        /// </remarks>
        public static Image Framebuffer(Machine machine, VncCursor cursor = null)
        {
            using Socket vnc = UnixSocket.Connect(machine.VncPath);
            (int width, int height) = Handshake(vnc, message => new IOException(message));
            // 32-bit little-endian pixels, red in bits 16-23, green 8-15, blue 0-7; raw encoding only.
            byte[] format = new byte[20];
            format[4] = 32;
            format[5] = 24;
            format[6] = 0;
            format[7] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(format.AsSpan(8), 255);
            BinaryPrimitives.WriteUInt16BigEndian(format.AsSpan(10), 255);
            BinaryPrimitives.WriteUInt16BigEndian(format.AsSpan(12), 255);
            format[14] = 16;
            format[15] = 8;
            format[16] = 0;
            vnc.SendAll(format);
            vnc.SendAll(SetEncodings(cursor == null ? [0] : [0, AlphaCursor]));
            byte[] request = new byte[10];
            request[0] = 3;
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(6), (ushort)width);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(8), (ushort)height);
            vnc.SendAll(request);
            var pixels = new byte[width * height * 3];
            long covered = 0;
            while (covered < (long)width * height)
            {
                byte kind = Receive(vnc, 1)[0];
                if (kind != 0)
                    throw new IOException($"VNC: unexpected message {kind}");
                Receive(vnc, 1);
                int rectangles = BinaryPrimitives.ReadUInt16BigEndian(Receive(vnc, 2));
                for (int i = 0; i < rectangles; i++)
                {
                    byte[] header = Receive(vnc, 12);
                    int x = BinaryPrimitives.ReadUInt16BigEndian(header), y = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2));
                    int w = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4)), h = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6));
                    int encoding = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8));
                    if (encoding == AlphaCursor && cursor != null)
                    {
                        if (BinaryPrimitives.ReadInt32BigEndian(Receive(vnc, 4)) != 0)
                            throw new IOException("VNC: the cursor's pixels are not raw");
                        byte[] image = Receive(vnc, w * h * 4);
                        cursor.Received = true;
                        cursor.HotX = x;
                        cursor.HotY = y;
                        cursor.Width = w;
                        cursor.Height = h;
                        cursor.Pixels = Enumerable.Range(0, w * h).Select(p => BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(p * 4))).ToArray();
                        continue;
                    }
                    if (encoding != 0)
                        throw new IOException($"VNC: unexpected encoding {encoding}");
                    byte[] data = Receive(vnc, w * h * 4);
                    for (int row = 0; row < h; row++)
                    {
                        for (int column = 0; column < w; column++)
                        {
                            int from = (row * w + column) * 4, at = ((y + row) * width + x + column) * 3;
                            pixels[at] = data[from + 2];
                            pixels[at + 1] = data[from + 1];
                            pixels[at + 2] = data[from];
                        }
                    }
                    covered += (long)w * h;
                }
            }
            return new Image(width, height, pixels);
        }

        private static byte[] SetEncodings(int[] encodings)
        {
            byte[] message = new byte[4 + 4 * encodings.Length];
            message[0] = 2;
            BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2), (ushort)encodings.Length);
            for (int i = 0; i < encodings.Length; i++)
                BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(4 + 4 * i), encodings[i]);
            return message;
        }

        private sealed class HandshakeFailure(string message) : Exception(message);

        /// <summary>
        /// Asks for a new screen size through QEMU's VNC server: a client that supports the ExtendedDesktopSize
        /// pseudo-encoding sends SetDesktopSize, which QEMU passes to the display as a resized window would.
        /// </summary>
        public static Hook Resize(int width, int height) => machine =>
        {
            try
            {
                using Socket vnc = UnixSocket.Connect(machine.VncPath);
                Handshake(vnc, message => new HandshakeFailure(message));
                vnc.SendAll(SetEncodings([0, ExtendedDesktopSize]));        // raw, ExtendedDesktopSize
                byte[] size = new byte[24];
                size[0] = 251;
                BinaryPrimitives.WriteUInt16BigEndian(size.AsSpan(2), (ushort)width);
                BinaryPrimitives.WriteUInt16BigEndian(size.AsSpan(4), (ushort)height);
                size[6] = 1;
                BinaryPrimitives.WriteUInt16BigEndian(size.AsSpan(16), (ushort)width);
                BinaryPrimitives.WriteUInt16BigEndian(size.AsSpan(18), (ushort)height);
                vnc.SendAll(size);
                Thread.Sleep(1000);                                         // let QEMU read it before the connection closes
            }
            catch (HandshakeFailure e)
            {
                return [$"VNC: {e.Message}"];
            }
            catch (Exception e) when (e is IOException or SocketException)
            {
                return [$"VNC: {e.Message}"];
            }
            Console.WriteLine($"system-test: asked for {width}x{height} through VNC");
            return [];
        };
    }
}
