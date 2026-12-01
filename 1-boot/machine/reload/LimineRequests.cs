namespace OsNet.Kernel.Reload
{
    /// <summary>The Limine features os.net's nucleus asks for (<c>BootRequests</c>), in the order of its request block.</summary>
    internal enum LimineFeature
    {
        BootloaderInfo,
        Hhdm,
        Memmap,
        ExecutableAddress,
        ExecutableCommandLine,
        TscFrequency,
        Framebuffer,
        Rsdp,
        Modules,
        Mp,
        Count,
    }

    /// <summary>Where a loaded image's base revision tag and requests are: byte offsets into the image, -1 when absent.</summary>
    internal unsafe struct RequestLayout
    {
        public long BaseRevision;
        public fixed long Offset[(int)LimineFeature.Count];
        /// <summary>The MP request's flags: 0 asks for xAPIC mode, the only one a reload gives.</summary>
        public ulong MpFlags;
    }

    /// <summary>
    /// Finds the Limine requests in a loaded nucleus image, as Limine scans for them, and answers them. Pure logic, shared
    /// with the host unit tests.
    /// </summary>
    /// <remarks>
    /// A reload answers base revision 6 and the ten requests os.net's nucleus makes (Remote-Diagnostics-Plan.md §1.2), and
    /// nothing else: an image that asks for anything more would boot differently than under Limine, so it is refused.
    /// Requests are 8-byte aligned and, with the delimiters present (honoured from base revision 2), lie between them.
    /// </remarks>
    internal static unsafe class LimineRequests
    {
        public const ulong SupportedBaseRevision = 6;
        /// <summary>Offset of a request's response pointer: four IDs and the revision before it.</summary>
        public const int ResponseOffset = 40;

        private const ulong CommonMagic0 = 0xc7b1dd30df4c8b88, CommonMagic1 = 0x0a82e883a194f07b;
        private const ulong RevisionMagic0 = 0xf9562b2d5c95a6c8, RevisionMagic1 = 0x6a7b384944536bdc;
        private const ulong StartMarker0 = 0xf6b8f4b39de7d1ae, StartMarker1 = 0xfab91a6940fcb9cf, StartMarker2 = 0x785c6ed015d3e316, StartMarker3 = 0x181e920a7852b9d9;
        private const ulong EndMarker0 = 0xadc0e0531bb10d03, EndMarker1 = 0x9572709f31764c62;

        /// <returns>Null when every request is one a reload answers, filling <paramref name="found"/>; otherwise why not.</returns>
        public static string Find(byte* image, ulong bytes, RequestLayout* found)
        {
            found->BaseRevision = -1;
            for (int i = 0; i < (int)LimineFeature.Count; i++)
                found->Offset[i] = -1;
            found->MpFlags = 0;

            ulong words = bytes / 8;
            var q = (ulong*)image;
            ulong first = 0, end = words;
            for (ulong w = 0; w + 4 <= words; w++)
            {
                if (q[w] == StartMarker0 && q[w + 1] == StartMarker1 && q[w + 2] == StartMarker2 && q[w + 3] == StartMarker3)
                {
                    first = w + 4;
                    for (ulong e = first; e + 2 <= words; e++)
                    {
                        if (q[e] == EndMarker0 && q[e + 1] == EndMarker1)
                        {
                            end = e;
                            break;
                        }
                    }
                    break;
                }
            }

            for (ulong w = 0; w + 3 <= words; w++)
            {
                if (q[w] != RevisionMagic0 || q[w + 1] != RevisionMagic1)
                    continue;
                if (found->BaseRevision >= 0)
                    return "two base revision tags";
                if (q[w + 2] != SupportedBaseRevision)
                    return "the image asks for a Limine base revision other than 6";
                found->BaseRevision = (long)(w * 8);
            }
            if (found->BaseRevision < 0)
                return "no Limine base revision tag";

            for (ulong w = first; w + 6 <= end; w++)
            {
                if (q[w] != CommonMagic0 || q[w + 1] != CommonMagic1)
                    continue;
                int feature = Identify(q[w + 2], q[w + 3]);
                if (feature < 0)
                    return "the image makes a Limine request a reload cannot answer";
                if (found->Offset[feature] >= 0)
                    return "the image makes the same Limine request twice";
                found->Offset[feature] = (long)(w * 8);
                if (feature == (int)LimineFeature.Mp)
                {
                    if (w + 7 > end)
                        return "the MP request is cut off";
                    found->MpFlags = q[w + 6];
                    if (found->MpFlags != 0)
                        return "the image asks for x2APIC mode, which a reload does not give";
                }
                if (feature == (int)LimineFeature.Modules && q[w + 4] >= 1 && w + 7 <= end && q[w + 6] != 0)
                    return "the image asks for internal modules, which a reload does not load";
                w += 5;
            }
            return null;
        }

        /// <summary>Marks the base revision as supported and loaded, as Limine does from revision 3.</summary>
        public static void AnswerBaseRevision(byte* image, RequestLayout* found)
        {
            var tag = (ulong*)(image + found->BaseRevision);
            tag[1] = SupportedBaseRevision;
            tag[2] = 0;
        }

        /// <summary>Points the image's request for <paramref name="feature"/>, if it makes one, at <paramref name="response"/>.</summary>
        public static void Answer(byte* image, RequestLayout* found, LimineFeature feature, ulong response)
        {
            long offset = found->Offset[(int)feature];
            if (offset >= 0)
                *(ulong*)(image + offset + ResponseOffset) = response;
        }

        /// <summary>The feature of a request ID (its last two words, <c>limine.h</c>), or -1.</summary>
        public static int Identify(ulong id2, ulong id3) => (id2, id3) switch
        {
            (0xf55038d8e2a1202f, 0x279426fcf5f59740) => (int)LimineFeature.BootloaderInfo,
            (0x48dcf1cb8ad2b852, 0x63984e959a98244b) => (int)LimineFeature.Hhdm,
            (0x67cf3d9d378a806f, 0xe304acdfc50c3c62) => (int)LimineFeature.Memmap,
            (0x71ba76863cc55f63, 0xb2644a48c516a487) => (int)LimineFeature.ExecutableAddress,
            (0x4b161536e598651e, 0xb390ad4a2f1f303a) => (int)LimineFeature.ExecutableCommandLine,
            (0x10f2ee1d87d195e4, 0xf747a2b78f6ddb31) => (int)LimineFeature.TscFrequency,
            (0x9d5827dcd881dd75, 0xa3148604f6fab11b) => (int)LimineFeature.Framebuffer,
            (0xc5e77b6b397e7b43, 0x27637845accdcf3c) => (int)LimineFeature.Rsdp,
            (0x3e7e279702be32af, 0xca1c4f3bd1280cee) => (int)LimineFeature.Modules,
            (0x95a67b819a1b857e, 0xa0b61b723b6a73e0) => (int)LimineFeature.Mp,
            _ => -1,
        };
    }
}
