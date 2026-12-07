using System.Buffers.Binary;
using System.Text;
using ZstdSharp;

namespace Shwack.Core.Games;

/// <summary>
/// NCZ (NCA compressée des .nsz / .xcz) : les 0x4000 premiers octets sont ceux de la NCA d'origine (chiffrés),
/// la suite est le contenu DÉCHIFFRÉ compressé en zstd (un seul flux, ou des blocs « NCZBLOCK »).
/// On expose une NCA virtuelle dont tout ce qui est au-delà de 0x4000 est déjà en clair.
/// </summary>
public static class Ncz
{
    public const long PlainFrom = 0x4000;
    private const long MaxBody = 512L * 1024 * 1024; // garde-fou : une NCA de contrôle fait quelques Mo au plus

    /// <param name="read">Lecture dans le fichier .ncz (positions relatives à son début).</param>
    /// <param name="size">Taille du fichier .ncz.</param>
    public static ReadAt Open(ReadAt read, long size)
    {
        var header = read(0, (int)PlainFrom);
        var sectHead = read(PlainFrom, 0x10);
        if (Encoding.ASCII.GetString(sectHead, 0, 8) != "NCZSECTN") throw new InvalidDataException("En-tête NCZ absent (NCZSECTN).");
        var sections = BinaryPrimitives.ReadInt64LittleEndian(sectHead.AsSpan(8));
        if (sections is < 0 or > 64) throw new InvalidDataException("Nombre de sections NCZ incohérent.");
        var after = PlainFrom + 0x10 + sections * 0x40;

        var body = Encoding.ASCII.GetString(read(after, 8)) == "NCZBLOCK"
            ? BlockBody(read, after)
            : SolidBody(read, after, size);

        return (offset, length) =>
        {
            var result = new byte[length];
            var headPart = (int)Math.Clamp(PlainFrom - offset, 0, length);
            if (headPart > 0) header.AsSpan((int)offset, headPart).CopyTo(result);
            if (headPart < length) body(offset + headPart - PlainFrom, length - headPart).CopyTo(result, headPart);
            return result;
        };
    }

    /// <summary>Flux zstd unique : décompressé une fois, en mémoire, jusqu'à la fin.</summary>
    private static ReadAt SolidBody(ReadAt read, long start, long size)
    {
        byte[]? plain = null;
        return (offset, length) =>
        {
            if (plain is null)
            {
                using var source = new ReadAtStream(read, start, size - start);
                using var zstd = new DecompressionStream(source);
                using var output = new MemoryStream();
                var buffer = new byte[81920];
                int n;
                while ((n = zstd.Read(buffer, 0, buffer.Length)) > 0)
                {
                    output.Write(buffer, 0, n);
                    if (output.Length > MaxBody) throw new InvalidDataException("NCZ trop volumineuse pour être lue ici.");
                }
                plain = output.ToArray();
            }
            if (offset < 0 || offset + length > plain.Length) throw new InvalidDataException("Lecture hors de la NCZ.");
            return plain.AsSpan((int)offset, length).ToArray();
        };
    }

    /// <summary>Blocs zstd indépendants : seuls les blocs lus sont décompressés.</summary>
    private static ReadAt BlockBody(ReadAt read, long start)
    {
        var h = read(start, 0x18);
        var exponent = h[11];
        var count = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(12));
        var total = BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(16));
        if (exponent is < 14 or > 32 || count is < 0 or > 1_000_000 || total < 0) throw new InvalidDataException("En-tête NCZBLOCK incohérent.");
        var blockSize = 1L << exponent;
        var sizesRaw = read(start + 0x18, count * 4);
        var compressedSizes = Enumerable.Range(0, count).Select(i => BinaryPrimitives.ReadInt32LittleEndian(sizesRaw.AsSpan(i * 4))).ToArray();
        var offsets = new long[count];
        var pos = start + 0x18 + count * 4L;
        for (var i = 0; i < count; i++) { offsets[i] = pos; pos += compressedSizes[i]; }

        var cache = new Dictionary<int, byte[]>();
        byte[] Block(int i)
        {
            if (cache.TryGetValue(i, out var b)) return b;
            var plainSize = (int)Math.Min(blockSize, total - i * blockSize);
            var raw = read(offsets[i], compressedSizes[i]);
            b = compressedSizes[i] < plainSize ? new Decompressor().Unwrap(raw).ToArray() : raw;
            if (b.Length != plainSize) throw new InvalidDataException("Bloc NCZ de taille inattendue.");
            return cache[i] = b;
        }

        return (offset, length) =>
        {
            if (offset < 0 || offset + length > total) throw new InvalidDataException("Lecture hors de la NCZ.");
            var result = new byte[length];
            var done = 0;
            while (done < length)
            {
                var at = offset + done;
                var index = (int)(at / blockSize);
                var inBlock = (int)(at % blockSize);
                var block = Block(index);
                var n = Math.Min(length - done, block.Length - inBlock);
                block.AsSpan(inBlock, n).CopyTo(result.AsSpan(done));
                done += n;
            }
            return result;
        };
    }

    /// <summary>Flux en lecture seule sur une zone lue par <see cref="ReadAt"/>.</summary>
    internal sealed class ReadAtStream(ReadAt read, long start, long length) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, length - _position);
            if (n <= 0) return 0;
            read(start + _position, n).CopyTo(buffer, offset);
            _position += n;
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
