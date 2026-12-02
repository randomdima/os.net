using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace OsNet.Tools.AmdGen
{
    /// <summary>
    /// The texts of the pinned files, each checked to be under the MIT licence (OS-Plan.md §5.4) before anything is
    /// generated from it, and its copyright line kept for the generated files' headers.
    /// </summary>
    public sealed class Sources
    {
        private readonly Upstream _upstream;
        private readonly Func<SourceFile, string> _load;
        private readonly Dictionary<string, string> _texts = [];

        public Sources(Upstream upstream, Func<SourceFile, string> load)
        {
            _upstream = upstream;
            _load = load;
        }

        public string Text(string path)
        {
            if (_texts.TryGetValue(path, out string text))
                return text;
            SourceFile file = _upstream.File(path);
            text = _load(file).Replace("\r\n", "\n");
            CheckLicence(path, text);
            _texts.Add(path, text);
            return text;
        }

        public (SourceFile File, string Copyright) Cite(string path) => (_upstream.File(path), Copyright(path, Text(path)));

        /// <summary>
        /// Kernel files carry AMD's MIT permission notice in their first comment; Mesa's JSON tables an SPDX tag in
        /// <c>legal_notices</c>; AMD's machine-readable ISA names its licence in its <c>Document</c> element. A file with
        /// none of these, or naming the GPL, is refused.
        /// </summary>
        public static void CheckLicence(string path, string text)
        {
            string head = Head(text);
            bool mit = head.Contains("Permission is hereby granted, free of charge", StringComparison.Ordinal)
                       || head.Contains("SPDX-License-Identifier: MIT", StringComparison.Ordinal)
                       || head.Contains("<License>MIT</License>", StringComparison.Ordinal);
            if (!mit || head.Contains("GPL", StringComparison.Ordinal))
                throw new InvalidDataException($"{path}: no MIT permission notice at its start; not used (OS-Plan.md §5.4)");
        }

        public static string Copyright(string path, string text)
        {
            string line = Head(text).Split('\n').FirstOrDefault(l => l.Contains("Copyright", StringComparison.Ordinal))?.Replace("<Copyright>", "")
                          ?? throw new InvalidDataException($"{path}: no copyright line");
            int at = line.IndexOf("Copyright", StringComparison.Ordinal);
            return line[at..].Split('<')[0].Trim().TrimEnd('"', ',').Split("SPDX-License-Identifier")[0].Trim();
        }

        /// <summary>What precedes a C file's first preprocessor line (its notice), an XML file's <c>Document</c> element, or a JSON file's first 4 KiB.</summary>
        private static string Head(string text)
        {
            if (text.StartsWith('<'))
            {
                int end = text.IndexOf("</Document>", StringComparison.Ordinal);
                return text[..(end >= 0 ? end : Math.Min(text.Length, 4096))];
            }
            int code = text.IndexOf("\n#", StringComparison.Ordinal);
            return text[..(code >= 0 ? code : Math.Min(text.Length, 4096))];
        }

        /// <summary>
        /// A file from its cache, else fetched from its repository at the pinned commit; either way its SHA-256 must be
        /// the pinned one (a mismatch names the hash found, which is how a new pin is recorded).
        /// </summary>
        public static Func<SourceFile, string> Cached(string cacheDirectory)
        {
            var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            // git.kernel.org refuses requests without a user agent (403).
            http.DefaultRequestHeaders.UserAgent.ParseAdd("amd-gen/1.0");
            return file =>
            {
                string local = Path.Combine(cacheDirectory, file.Repo.CacheName, file.Path);
                if (System.IO.File.Exists(local) && Sha256(System.IO.File.ReadAllBytes(local)) == file.Sha256)
                    return Encoding.UTF8.GetString(System.IO.File.ReadAllBytes(local));
                string url = file.Repo.Url(file.Path);
                Console.Error.WriteLine($"amd-gen: fetching {url}{(file.Repo.IsArchive ? $" for {file.Path}" : "")}");
                byte[] bytes = http.GetByteArrayAsync(url).GetAwaiter().GetResult();
                if (file.Repo.IsArchive)
                    bytes = Member(bytes, file.Path, url);
                string hash = Sha256(bytes);
                if (hash != file.Sha256)
                    throw new InvalidDataException($"{file.Path}: SHA-256 {hash}, pinned {file.Sha256}");
                Directory.CreateDirectory(Path.GetDirectoryName(local));
                System.IO.File.WriteAllBytes(local, bytes);
                return Encoding.UTF8.GetString(bytes);
            };
        }

        public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

        /// <summary>The member <paramref name="name"/> of a zip archive; its own SHA-256 is the pin, not the archive's.</summary>
        private static byte[] Member(byte[] archive, string name, string url)
        {
            using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
            ZipArchiveEntry entry = zip.GetEntry(name) ?? throw new InvalidDataException($"{url} has no {name}");
            using Stream stream = entry.Open();
            var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            return bytes.ToArray();
        }
    }
}
