using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Shwack.Core.Games;

namespace Shwack.Core.Tests;

public class GamesTests
{
    // ---- Primitives : valeurs attendues calculées indépendamment (Python « cryptography ») ----

    private static byte[] Pattern(int length) => Enumerable.Range(0, length).Select(i => (byte)(i * 7)).ToArray();

    [Fact]
    public void Xts_with_big_endian_sector_tweak_matches_reference()
    {
        var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var data = Pattern(0x400);
        SwitchCrypto.XtsNintendo(key, data, firstSector: 5, encrypt: true);
        Assert.Equal("2331ad208ae42710efd0e0101378b4a76b9b491d3c1525a9a1b356220faa7afc",
            Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant());

        SwitchCrypto.XtsNintendo(key, data, firstSector: 5, encrypt: false);
        Assert.Equal(Pattern(0x400), data);
    }

    [Fact]
    public void Ctr_at_offset_matches_reference()
    {
        var key = Enumerable.Range(16, 16).Select(i => (byte)i).ToArray();
        var data = Pattern(100);
        SwitchCrypto.Ctr(key, Convert.FromHexString("0102030405060708"), 0x1230, data);
        Assert.Equal("ffed6cf7955017d259dda2aea5514be8a52cb1ce1560bae7d1f06b7729451b78",
            Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant());
    }

    [Fact]
    public void Keys_file_is_parsed_and_generation_maps_to_index()
    {
        var keys = KeySet.Parse(["; commentaire", "header_key = " + new string('a', 64), "titlekek_0a = " + new string('1', 32), "cassé = xyz", ""]);
        Assert.Equal(2, keys.Count);
        Assert.Equal(32, keys.HeaderKey.Length);
        Assert.Equal(16, keys.TitleKek(0x0B).Length); // génération 11 → titlekek_0a
        var ex = Assert.Throws<MissingKeyException>(() => keys.TitleKek(0x13));
        Assert.Equal("titlekek_12", ex.KeyName);
        Assert.Equal(0, KeySet.KeyIndex(0));
        Assert.Equal(0, KeySet.KeyIndex(1));
    }

    [Fact]
    public void Nacp_reads_languages_name_and_version()
    {
        var nacp = Nacp.Parse(Fake.Nacp("Test Game", "Jeu Test", "1.2.0", GameLanguage.AmericanEnglish, GameLanguage.French, GameLanguage.Japanese));
        Assert.Equal("Jeu Test", nacp.Name); // le titre français est préféré
        Assert.Equal("1.2.0", nacp.DisplayVersion);
        Assert.Equal([GameLanguage.AmericanEnglish, GameLanguage.Japanese, GameLanguage.French], nacp.Languages);
        Assert.True(nacp.HasFrench);

        var canadian = Nacp.Parse(Fake.Nacp("Game", null, "1.0", GameLanguage.CanadianFrench));
        Assert.True(canadian.HasFrench);
        Assert.Equal("Game", canadian.Name);
    }

    // ---- Lecture complète d'un .nsp fabriqué avec des clés de test ----

    [Fact]
    public void Base_without_french_and_update_adding_it_are_recognized()
    {
        var keys = Fake.Keys();
        var baseNsp = Fake.Nsp(keys, 0x0100ABCD12340000, ContentMetaType.Application, 0,
            Fake.Nacp("Test Game", null, "1.0.0", GameLanguage.AmericanEnglish, GameLanguage.Japanese));
        var updateNsp = Fake.Nsp(keys, 0x0100ABCD12340800, ContentMetaType.Patch, 0x30000,
            Fake.Nacp("Test Game", "Jeu Test", "1.3.0", GameLanguage.AmericanEnglish, GameLanguage.Japanese, GameLanguage.French));

        var b = Inspect("base.nsp", baseNsp, keys);
        var u = Inspect("update.nsp", updateNsp, keys);

        Assert.Null(b.Error);
        Assert.Equal(GameKind.Base, b.Kind);
        Assert.Equal("0100ABCD12340000", b.TitleIdText);
        Assert.Equal("Test Game", b.Name);
        Assert.False(b.HasFrench);

        Assert.Null(u.Error);
        Assert.Equal(GameKind.Update, u.Kind);
        Assert.Equal(0x30000u, u.Version);
        Assert.Equal("1.3.0 (v196608)", u.VersionText);
        Assert.True(u.HasFrench);
        Assert.Equal(b.BaseTitleId, u.BaseTitleId);
        Assert.Contains("Français", u.LanguagesText);

        GameInfo[] all = [b, u];
        Assert.Contains("la mise à jour 1.3.0 (v196608) l'ajoute", NspInspector.Advice(b, all));
        Assert.Contains("Ajoute le français", NspInspector.Advice(u, all));
        Assert.Contains("vérifie-la", NspInspector.Advice(b, [b]));
    }

    [Fact]
    public void Wrong_header_key_gives_a_clear_error()
    {
        var keys = Fake.Keys();
        var nsp = Fake.Nsp(keys, 0x0100ABCD12340000, ContentMetaType.Application, 0, Fake.Nacp("G", null, "1.0", GameLanguage.French));
        var other = KeySet.Parse(Fake.KeyLines(headerKeyByte: 0x55));
        var ex = Assert.Throws<InvalidDataException>(() => NspInspector.Inspect("x.nsp", NspInspector.ReaderFor(new MemoryStream(nsp)), other));
        Assert.Contains("header_key", ex.Message);
    }

    [Fact]
    public void Missing_title_key_kek_is_reported_on_the_file()
    {
        var keys = Fake.Keys();
        var nsp = Fake.Nsp(keys, 0x0100ABCD12340000, ContentMetaType.Application, 0, Fake.Nacp("G", null, "1.0", GameLanguage.French));
        var path = Path.Combine(Directory.CreateTempSubdirectory("shwack-nsp-").FullName, "jeu.nsp");
        File.WriteAllBytes(path, nsp);
        try
        {
            var partial = KeySet.Parse(Fake.KeyLines().Where(l => !l.StartsWith("titlekek")));
            var info = NspInspector.Inspect(path, partial);
            Assert.NotNull(info.Error);
            Assert.Contains("titlekek_0a", info.Error);
            Assert.Equal(info.Error, NspInspector.Advice(info, [info]));

            Assert.Null(NspInspector.Inspect(path, keys).Error); // avec toutes les clés, depuis un vrai fichier
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); }
    }

    [Fact]
    public void Non_nsp_file_is_rejected()
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            NspInspector.Inspect("x.nsp", NspInspector.ReaderFor(new MemoryStream(new byte[64])), Fake.Keys()));
        Assert.Contains("PFS0", ex.Message);
    }

    [Theory]
    [InlineData(0x0100ABCD12340000UL, GameKind.Base)]
    [InlineData(0x0100ABCD12340800UL, GameKind.Update)]
    [InlineData(0x0100ABCD12341001UL, GameKind.Dlc)]
    public void Kind_is_deduced_from_title_id(ulong id, GameKind kind) => Assert.Equal(kind, NspInspector.KindFromId(id));

    private static GameInfo Inspect(string name, byte[] nsp, KeySet keys) =>
        NspInspector.Inspect(name, NspInspector.ReaderFor(new MemoryStream(nsp)), keys);

    /// <summary>Fabrique des fichiers Switch minimaux, chiffrés comme les vrais, avec des clés de test.</summary>
    private static class Fake
    {
        private const int KeyGeneration = 0x0B; // → clés d'index 0a

        public static IEnumerable<string> KeyLines(byte headerKeyByte = 0x11) =>
        [
            "header_key = " + Convert.ToHexString(Enumerable.Range(0, 32).Select(i => (byte)(headerKeyByte + i)).ToArray()),
            "key_area_key_application_0a = " + Convert.ToHexString(Enumerable.Repeat((byte)0x22, 16).ToArray()),
            "titlekek_0a = " + Convert.ToHexString(Enumerable.Repeat((byte)0x33, 16).ToArray()),
        ];

        public static KeySet Keys() => KeySet.Parse(KeyLines());

        public static byte[] Nacp(string english, string? french, string version, params GameLanguage[] languages)
        {
            var d = new byte[Shwack.Core.Games.Nacp.Size];
            Encoding.UTF8.GetBytes(english).CopyTo(d, (int)GameLanguage.AmericanEnglish * 0x300);
            if (french is not null) Encoding.UTF8.GetBytes(french).CopyTo(d, (int)GameLanguage.French * 0x300);
            Encoding.UTF8.GetBytes("Éditeur").CopyTo(d, 0x200);
            var flags = languages.Aggregate(0u, (f, l) => f | 1u << (int)l);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x302C), flags);
            Encoding.UTF8.GetBytes(version).CopyTo(d, 0x3060);
            return d;
        }

        public static byte[] Nsp(KeySet keys, ulong titleId, ContentMetaType type, uint version, byte[] nacp)
        {
            var rightsId = new byte[16];
            BinaryPrimitives.WriteUInt64BigEndian(rightsId, titleId);
            rightsId[15] = KeyGeneration;
            var titleKey = Enumerable.Range(0, 16).Select(i => (byte)(0xA0 + i)).ToArray();

            var romfs = RomFsImage(("icon_AmericanEnglish.dat", new byte[37]), ("control.nacp", nacp));
            var control = NcaImage(keys, NcaContentType.Control, titleId, romfs, isRomFs: true, rightsId, titleKey);

            var cnmt = new byte[0x20];
            BinaryPrimitives.WriteUInt64LittleEndian(cnmt, titleId);
            BinaryPrimitives.WriteUInt32LittleEndian(cnmt.AsSpan(8), version);
            cnmt[0x0C] = (byte)type;
            var metaPfs = Pfs0Image(($"{type}_{titleId:x16}.cnmt", cnmt));
            var meta = NcaImage(keys, NcaContentType.Meta, titleId, metaPfs, isRomFs: false, rightsId: null, titleKey: null);

            return Pfs0Image(
                ("aaaa.cnmt.nca", meta),
                ("bbbb.nca", control),
                (Convert.ToHexString(rightsId).ToLowerInvariant() + ".tik", Ticket(keys, rightsId, titleKey)));
        }

        private static byte[] Ticket(KeySet keys, byte[] rightsId, byte[] titleKey)
        {
            var t = new byte[0x2C0];
            BinaryPrimitives.WriteUInt32LittleEndian(t, 0x10004);
            SwitchCrypto.EncryptEcb(keys.TitleKek(KeyGeneration), titleKey).CopyTo(t, 0x180);
            rightsId.CopyTo(t, 0x2A0);
            return t;
        }

        public static byte[] Pfs0Image(params (string Name, byte[] Data)[] files)
        {
            var strings = new MemoryStream();
            var nameOffsets = new List<int>();
            foreach (var f in files)
            {
                nameOffsets.Add((int)strings.Length);
                strings.Write(Encoding.UTF8.GetBytes(f.Name));
                strings.WriteByte(0);
            }
            while (strings.Length % 0x10 != 0) strings.WriteByte(0);

            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write("PFS0"u8.ToArray());
            w.Write(files.Length);
            w.Write((int)strings.Length);
            w.Write(0);
            long offset = 0;
            for (var i = 0; i < files.Length; i++)
            {
                w.Write(offset);
                w.Write((long)files[i].Data.Length);
                w.Write(nameOffsets[i]);
                w.Write(0);
                offset += files[i].Data.Length;
            }
            w.Write(strings.ToArray());
            foreach (var f in files) w.Write(f.Data);
            return ms.ToArray();
        }

        private static byte[] RomFsImage(params (string Name, byte[] Data)[] files)
        {
            var meta = new MemoryStream();
            var data = new MemoryStream();
            foreach (var f in files)
            {
                var name = Encoding.UTF8.GetBytes(f.Name);
                var e = new byte[0x20 + ((name.Length + 3) & ~3)];
                BinaryPrimitives.WriteInt64LittleEndian(e.AsSpan(8), data.Length);
                BinaryPrimitives.WriteInt64LittleEndian(e.AsSpan(16), f.Data.Length);
                BinaryPrimitives.WriteInt32LittleEndian(e.AsSpan(28), name.Length);
                name.CopyTo(e, 0x20);
                meta.Write(e);
                data.Write(f.Data);
                while (data.Length % 0x10 != 0) data.WriteByte(0);
            }
            var metaOffset = 0x50L;
            var dataOffset = (metaOffset + meta.Length + 0xF) & ~0xFL;
            var image = new byte[dataOffset + data.Length];
            BinaryPrimitives.WriteInt64LittleEndian(image, 0x50);
            BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(0x38), metaOffset);
            BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(0x40), meta.Length);
            BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(0x48), dataOffset);
            meta.ToArray().CopyTo(image, metaOffset);
            data.ToArray().CopyTo(image, dataOffset);
            return image;
        }

        private static byte[] NcaImage(KeySet keys, NcaContentType type, ulong programId, byte[] payload, bool isRomFs,
            byte[]? rightsId, byte[]? titleKey)
        {
            const int sectionStart = Nca.HeaderSize;
            const int payloadOffset = 0x200; // niveau de données IVFC / début du PFS0 dans la section
            var sectionLength = (payloadOffset + payload.Length + 0x1FF) & ~0x1FF;
            var nca = new byte[sectionStart + sectionLength];
            var h = nca.AsSpan(0, Nca.HeaderSize);

            "NCA3"u8.CopyTo(h[0x200..]);
            h[0x205] = (byte)type;
            h[0x206] = 2;
            h[0x207] = 0;
            BinaryPrimitives.WriteUInt64LittleEndian(h[0x210..], programId);
            h[0x220] = KeyGeneration;
            BinaryPrimitives.WriteUInt32LittleEndian(h[0x240..], sectionStart / 0x200);
            BinaryPrimitives.WriteUInt32LittleEndian(h[0x244..], (uint)((sectionStart + sectionLength) / 0x200));

            byte[] ctrKey;
            if (rightsId is not null)
            {
                rightsId.CopyTo(h[0x230..]);
                ctrKey = titleKey!;
            }
            else
            {
                ctrKey = Enumerable.Range(0, 16).Select(i => (byte)(0x40 + i)).ToArray();
                var area = new byte[0x40];
                ctrKey.CopyTo(area, 0x20);
                SwitchCrypto.EncryptEcb(keys.KeyAreaKey(0, KeyGeneration), area).CopyTo(h[0x300..]);
            }

            var fs = h.Slice(0x400, 0x200);
            fs[2] = (byte)(isRomFs ? 0 : 1);
            fs[3] = (byte)(isRomFs ? 3 : 2);
            fs[4] = 3; // AES-CTR
            if (isRomFs)
            {
                "IVFC"u8.CopyTo(fs[8..]);
                BinaryPrimitives.WriteInt64LittleEndian(fs[(8 + 0x10 + 5 * 0x18)..], payloadOffset);
            }
            else BinaryPrimitives.WriteInt64LittleEndian(fs[0x40..], payloadOffset);
            byte[] storedIv = [8, 7, 6, 5, 4, 3, 2, 1];
            storedIv.CopyTo(fs[0x140..]);

            payload.CopyTo(nca, sectionStart + payloadOffset);
            var upperIv = storedIv.Reverse().ToArray();
            SwitchCrypto.Ctr(ctrKey, upperIv, sectionStart, nca.AsSpan(sectionStart, sectionLength));
            SwitchCrypto.XtsNintendo(keys.HeaderKey, nca.AsSpan(0, Nca.HeaderSize), 0, encrypt: true);
            return nca;
        }
    }
}
