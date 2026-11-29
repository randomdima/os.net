using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using OsNet.Ui.Dom;

namespace OsNet.Ui.Images
{
    /// <summary>The resource port (UI-Engine-Plan.md §4.10): bytes by URL, relative to a document's location. U1 serves files.</summary>
    public interface IResourcePort
    {
        /// <summary>The resource's bytes; an exception (FileNotFoundException, IOException) when there are none.</summary>
        byte[] Load(string url, string documentLocation);
    }

    /// <summary>file: URLs and plain paths, relative to the document's directory.</summary>
    public sealed class FileResources : IResourcePort
    {
        public byte[] Load(string url, string documentLocation)
        {
            string path = url.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? new Uri(url).LocalPath : Uri.UnescapeDataString(url);
            if (!Path.IsPathRooted(path) && documentLocation != null)
                path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(documentLocation)) ?? "", path);
            return File.ReadAllBytes(path);
        }
    }

    /// <summary>
    /// A document's images (UI-Engine-Plan.md §4.10): each <c>img</c>'s source loaded through the resource port and
    /// decoded off the UI thread by the decoder its bytes ask for (PNG in U1). Layout reads an image's intrinsic size
    /// through its element; paint and the renderer refer to it by id, never by object.
    /// </summary>
    public sealed class ImageStore
    {
        private readonly List<DecodedImage> _images = new List<DecodedImage>();
        private readonly Dictionary<Element, int> _ids = new Dictionary<Element, int>();
        private readonly Dictionary<string, int> _bySource = new Dictionary<string, int>();

        public int Count => _images.Count;

        /// <summary>The decoded image of id <paramref name="id"/>.</summary>
        public DecodedImage this[int id] => _images[id];

        /// <summary>The image <paramref name="element"/> shows, decoded: its id; false when it has none (no source, still loading, or broken).</summary>
        public bool TryGet(Element element, out int id, out DecodedImage image)
        {
            if (element != null && _ids.TryGetValue(element, out id) && id >= 0)
            {
                image = _images[id];
                return true;
            }
            (id, image) = (-1, null);
            return false;
        }

        /// <summary>
        /// Loads and decodes every <c>img</c> of <paramref name="document"/> on the thread pool; the task completes when all
        /// are done, each image's problem reported in <paramref name="diagnostics"/>. The store and the diagnostics are
        /// not to be read until it has (U1 waits for it before the first layout).
        /// </summary>
        public async Task LoadAsync(Document document, string location, IResourcePort resources, Diagnostics diagnostics)
        {
            var pending = new List<(Element Element, string Source, Task<DecodedImage> Decoding)>();
            var sources = new Dictionary<string, Task<DecodedImage>>();
            int src = document.Atoms.Intern("src");
            Collect(document.DocumentElement);
            foreach ((Element element, string source, Task<DecodedImage> decoding) in pending)
            {
                try
                {
                    DecodedImage image = await decoding.ConfigureAwait(false);
                    if (!_bySource.TryGetValue(source, out int id))
                    {
                        id = _images.Count;
                        _images.Add(image);
                        _bySource[source] = id;
                    }
                    _ids[element] = id;
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or UriFormatException)
                {
                    _ids[element] = -1;
                    diagnostics.Warn(new SourceLocation(location ?? "(document)", 0, 0), $"image {source}: {e.Message}");
                }
            }

            void Collect(Element element)
            {
                for (; element != null; element = element.NextElementSibling)
                {
                    string source = element.Tag == KnownAtoms.Img ? element.GetAttribute(src) : null;
                    if (!string.IsNullOrEmpty(source))
                    {
                        if (!sources.TryGetValue(source, out Task<DecodedImage> decoding))
                            sources[source] = decoding = Task.Run(() => Decode(resources.Load(source, location)));
                        pending.Add((element, source, decoding));
                    }
                    Collect(element.FirstElementChild);
                }
            }
        }

        /// <summary>The decoder the bytes ask for: PNG by its signature, in U1.</summary>
        public static DecodedImage Decode(byte[] bytes)
            => PngDecoder.Recognises(bytes) ? PngDecoder.Decode(bytes) : throw new InvalidDataException("not an image format the engine decodes (PNG)");
    }
}
