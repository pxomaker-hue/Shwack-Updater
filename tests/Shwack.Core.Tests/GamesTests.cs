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
        var ex = Assert.Throws<InvalidDataException>(() => NspInspector.Inspect("x.nsp", NspInspector.ReaderFor(new MemoryStream(nsp)), nsp.Length, other));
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
            var info = Assert.Single(NspInspector.Inspect(path, partial));
            Assert.NotNull(info.Error);
            Assert.Contains("titlekek_0a", info.Error);
            Assert.Equal(info.Error, NspInspector.Advice(info, [info]));

            Assert.Null(Assert.Single(NspInspector.Inspect(path, keys)).Error); // avec toutes les clés, depuis un vrai fichier
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); }
    }

    [Fact]
    public void Non_nsp_file_is_rejected()
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            NspInspector.Inspect("x.nsp", NspInspector.ReaderFor(new MemoryStream(new byte[64])), 64, Fake.Keys()));
        Assert.Contains("Format non reconnu", ex.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cartridge_with_base_update_and_dlc_lists_each_title(bool withKeyArea)
    {
        var keys = Fake.Keys();
        var files = Fake.Title(keys, 0x0100ABCD12340000, ContentMetaType.Application, 0,
                Fake.Nacp("Test Game", null, "1.0.0", GameLanguage.AmericanEnglish), titleKeyCrypto: false)
            .Concat(Fake.Title(keys, 0x0100ABCD12340800, ContentMetaType.Patch, 0x10000,
                Fake.Nacp("Test Game", "Jeu Test", "1.1.0", GameLanguage.AmericanEnglish, GameLanguage.French), titleKeyCrypto: false))
            .Concat(Fake.Title(keys, 0x0100ABCD12341001, ContentMetaType.AddOnContent, 0, nacp: null));

        var games = InspectAll("jeu.xci", Fake.Xci(files, withKeyArea), keys);

        Assert.Equal([GameKind.Base, GameKind.Update, GameKind.Dlc], games.Select(g => g.Kind));
        Assert.All(games, g => Assert.Null(g.Error));
        Assert.False(games[0].HasFrench);
        Assert.True(games[1].HasFrench);
        Assert.Null(games[2].Nacp);
        Assert.Contains("l'ajoute", NspInspector.Advice(games[0], games));
        Assert.Contains("DLC", NspInspector.Advice(games[2], games));
    }

    [Theory]
    [InlineData(Fake.Pack.NszSolid)]
    [InlineData(Fake.Pack.NszBlock)]
    public void Compressed_nsz_is_read(Fake.Pack pack)
    {
        var keys = Fake.Keys();
        var nsz = Fake.Nsp(keys, 0x0100ABCD12340800, ContentMetaType.Patch, 0x20000,
            Fake.Nacp("Test Game", "Jeu Test", "1.2.0", GameLanguage.French, GameLanguage.German), pack);
        var g = Inspect("maj.nsz", nsz, keys);
        Assert.Null(g.Error);
        Assert.Equal(GameKind.Update, g.Kind);
        Assert.Equal("Jeu Test", g.Name);
        Assert.Equal("1.2.0", g.Nacp!.DisplayVersion); // lu dans la partie en clair, après 0x4000
        Assert.True(g.HasFrench);
    }

    [Fact]
    public void Compressed_titles_format_of_recent_games_is_read()
    {
        var titles = new byte[32 * 0x300];
        Encoding.UTF8.GetBytes("Jeu récent").CopyTo(titles, (int)GameLanguage.French * 0x300);
        Encoding.UTF8.GetBytes("Recent game").CopyTo(titles, 0);
        var packed = new MemoryStream();
        using (var deflate = new System.IO.Compression.DeflateStream(packed, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(titles);

        var nacp = Fake.Nacp("", null, "2.0.0", GameLanguage.French);
        Array.Clear(nacp, 0, 0x3000);
        BinaryPrimitives.WriteUInt16LittleEndian(nacp, (ushort)packed.Length);
        packed.ToArray().CopyTo(nacp, 2);
        nacp[0x3215] = 1; // TitlesDataFormat

        var parsed = Nacp.Parse(nacp);
        Assert.Equal("Jeu récent", parsed.Name);
        Assert.True(parsed.HasFrench);
    }

    [Fact]
    public void Console_export_lists_installed_games_with_update_and_dlc()
    {
        var french = Convert.ToBase64String(Fake.Nacp("Game A", "Jeu A", "1.3.0", GameLanguage.AmericanEnglish, GameLanguage.French));
        var english = Convert.ToBase64String(Fake.Nacp("Game B", null, "1.0.0", GameLanguage.AmericanEnglish));
        var json = $$"""
            {"format": 1, "tool": "shwack-export 1.0.0", "games": [
              {"id": "0100AAAA00000000", "contents": [{"type": 128, "version": 0, "storage": 5, "id": "0100AAAA00000000"},
                                                      {"type": 129, "version": 196608, "storage": 5, "id": "0100AAAA00000800"},
                                                      {"type": 130, "version": 0, "storage": 5, "id": "0100AAAA00001001"}],
               "nacp": "{{french}}"},
              {"id": "0100BBBB00000000", "contents": [{"type": 128, "version": 0, "storage": 5, "id": "0100BBBB00000000"}], "nacp": "{{english}}"},
              {"id": "0100CCCC00000000", "contents": [{"type": 128, "version": 0, "storage": 2, "id": "0100CCCC00000000"}], "error": "0x1234"}
            ]}
            """;
        var games = InstalledGames.Parse(json);

        Assert.Equal(3, games.Count);
        var a = games.Single(g => g.TitleIdText == "0100AAAA00000000");
        Assert.Equal("Jeu A", a.Name);
        Assert.Equal(GameKind.Installed, a.Kind);
        Assert.True(a.HasFrench);
        Assert.Equal("1.3.0 (v196608)", a.VersionText);
        Assert.Equal("Installé · mise à jour v196608 · 1 DLC", a.FileName);

        var b = games.Single(g => g.TitleIdText == "0100BBBB00000000");
        Assert.False(b.HasFrench);
        Assert.Contains("aucune mise à jour n'est installée", NspInspector.Advice(b, games));

        var c = games.Single(g => g.TitleIdText == "0100CCCC00000000");
        Assert.Contains("cartouche", c.Error);
    }

    [Fact]
    public void Missing_console_export_explains_what_to_do()
    {
        var sd = Directory.CreateTempSubdirectory("shwack-sd-").FullName;
        try
        {
            var ex = Assert.Throws<FileNotFoundException>(() => InstalledGames.Load(sd));
            Assert.Contains("Shwack Export", ex.Message);
        }
        finally { Directory.Delete(sd, recursive: true); }
    }

    [Theory]
    [InlineData(0x0100ABCD12340000UL, GameKind.Base)]
    [InlineData(0x0100ABCD12340800UL, GameKind.Update)]
    [InlineData(0x0100ABCD12341001UL, GameKind.Dlc)]
    public void Kind_is_deduced_from_title_id(ulong id, GameKind kind) => Assert.Equal(kind, NspInspector.KindFromId(id));

    private static IReadOnlyList<GameInfo> InspectAll(string name, byte[] file, KeySet keys) =>
        NspInspector.Inspect(name, NspInspector.ReaderFor(new MemoryStream(file)), file.Length, keys);

    private static GameInfo Inspect(string name, byte[] file, KeySet keys) => Assert.Single(InspectAll(name, file, keys));

    /// <summary>Fabrique des fichiers Switch minimaux, chiffrés comme les vrais, avec des clés de test.</summary>
    public static class Fake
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

        public enum Pack { Nsp, NszSolid, NszBlock }

        /// <summary>Fichiers d'un titre : NCA meta (.cnmt), NCA de contrôle (.nca ou .ncz) et ticket éventuel.</summary>
        public static List<(string Name, byte[] Data)> Title(KeySet keys, ulong titleId, ContentMetaType type, uint version,
            byte[]? nacp, bool titleKeyCrypto = true, Pack pack = Pack.Nsp)
        {
            var rightsId = new byte[16];
            BinaryPrimitives.WriteUInt64BigEndian(rightsId, titleId);
            rightsId[15] = KeyGeneration;
            var titleKey = Enumerable.Range(0, 16).Select(i => (byte)(0xA0 + i)).ToArray();
            var files = new List<(string Name, byte[] Data)>();
            var records = new List<(string Id, CnmtContentType Type)>();

            if (nacp is not null)
            {
                var controlId = $"c0{titleId:x16}{(byte)type:x2}000000000000";
                var romfs = RomFsImage(("icon_AmericanEnglish.dat", new byte[37]), ("control.nacp", nacp));
                var (control, plain) = NcaImage(keys, NcaContentType.Control, titleId, romfs, isRomFs: true,
                    titleKeyCrypto ? rightsId : null, titleKey);
                files.Add(pack == Pack.Nsp ? ($"{controlId}.nca", control) : ($"{controlId}.ncz", NczImage(control, plain, pack == Pack.NszBlock)));
                records.Add((controlId, CnmtContentType.Control));
            }

            const int extended = 0x10;
            var cnmt = new byte[0x20 + extended + records.Count * 0x38];
            BinaryPrimitives.WriteUInt64LittleEndian(cnmt, titleId);
            BinaryPrimitives.WriteUInt32LittleEndian(cnmt.AsSpan(8), version);
            cnmt[0x0C] = (byte)type;
            BinaryPrimitives.WriteUInt16LittleEndian(cnmt.AsSpan(0x0E), extended);
            BinaryPrimitives.WriteUInt16LittleEndian(cnmt.AsSpan(0x10), (ushort)records.Count);
            for (var r = 0; r < records.Count; r++)
            {
                var at = 0x20 + extended + r * 0x38;
                Convert.FromHexString(records[r].Id).CopyTo(cnmt, at + 0x20);
                cnmt[at + 0x36] = (byte)records[r].Type;
            }
            var metaPfs = Pfs0Image(($"{type}_{titleId:x16}.cnmt", cnmt));
            var (meta, _) = NcaImage(keys, NcaContentType.Meta, titleId, metaPfs, isRomFs: false, rightsId: null, titleKey: null);
            files.Insert(0, ($"{titleId:x16}{(byte)type:x2}.cnmt.nca", meta));

            if (titleKeyCrypto && nacp is not null)
                files.Add((Convert.ToHexString(rightsId).ToLowerInvariant() + ".tik", Ticket(keys, rightsId, titleKey)));
            return files;
        }

        public static byte[] Nsp(KeySet keys, ulong titleId, ContentMetaType type, uint version, byte[] nacp, Pack pack = Pack.Nsp) =>
            Pfs0Image(Title(keys, titleId, type, version, nacp, pack: pack).ToArray());

        /// <summary>NCZ : 0x4000 premiers octets d'origine, en-tête NCZSECTN, puis le reste EN CLAIR compressé en zstd.</summary>
        private static byte[] NczImage(byte[] encrypted, byte[] plain, bool blocks)
        {
            Assert.True(plain.Length > 0x4000); // la NCA de test doit dépasser 0x4000 pour exercer la zone mixte
            var ms = new MemoryStream();
            ms.Write(encrypted, 0, 0x4000);
            ms.Write("NCZSECTN"u8);
            ms.Write(BitConverter.GetBytes(1L));
            ms.Write(new byte[0x40]);
            var body = plain.AsSpan(0x4000).ToArray();
            using var compressor = new ZstdSharp.Compressor();
            if (!blocks)
            {
                ms.Write(compressor.Wrap(body));
                return ms.ToArray();
            }
            const int exponent = 14;
            var size = 1 << exponent;
            var chunks = body.Chunk(size).ToList();
            // dernier bloc stocké tel quel pour couvrir les deux cas (compressé / brut)
            var stored = chunks.Select((c, k) => k == chunks.Count - 1 ? c : compressor.Wrap(c).ToArray()).ToList();
            ms.Write("NCZBLOCK"u8);
            ms.Write([2, 1, 0, exponent]);
            ms.Write(BitConverter.GetBytes(chunks.Count));
            ms.Write(BitConverter.GetBytes((long)body.Length));
            foreach (var c in stored) ms.Write(BitConverter.GetBytes(c.Length));
            foreach (var c in stored) ms.Write(c);
            return ms.ToArray();
        }

        public static byte[] Hfs0Image(params (string Name, byte[] Data)[] files)
        {
            var strings = new MemoryStream();
            var nameOffsets = new List<int>();
            foreach (var f in files) { nameOffsets.Add((int)strings.Length); strings.Write(Encoding.UTF8.GetBytes(f.Name)); strings.WriteByte(0); }
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write("HFS0"u8.ToArray());
            w.Write(files.Length);
            w.Write((int)strings.Length);
            w.Write(0);
            long offset = 0;
            for (var i = 0; i < files.Length; i++)
            {
                w.Write(offset);
                w.Write((long)files[i].Data.Length);
                w.Write(nameOffsets[i]);
                w.Write(0x200);
                w.Write(0L);
                w.Write(new byte[0x20]);
                offset += files[i].Data.Length;
            }
            w.Write(strings.ToArray());
            foreach (var f in files) w.Write(f.Data);
            return ms.ToArray();
        }

        /// <summary>Cartouche : en-tête « HEAD », partition racine HFS0 → « secure » contenant les NCA.</summary>
        public static byte[] Xci(IEnumerable<(string Name, byte[] Data)> secureFiles, bool withKeyArea = false)
        {
            var root = Hfs0Image(("update", Hfs0Image()), ("secure", Hfs0Image(secureFiles.ToArray())));
            const int rootOffset = 0x200;
            var prefix = withKeyArea ? 0x1000 : 0;
            var image = new byte[prefix + rootOffset + root.Length];
            "HEAD"u8.CopyTo(image.AsSpan(prefix + 0x100));
            BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(prefix + 0x130), rootOffset);
            root.CopyTo(image, prefix + rootOffset);
            return image;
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

        private static (byte[] Encrypted, byte[] Plain) NcaImage(KeySet keys, NcaContentType type, ulong programId, byte[] payload, bool isRomFs,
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
            SwitchCrypto.XtsNintendo(keys.HeaderKey, nca.AsSpan(0, Nca.HeaderSize), 0, encrypt: true);
            var plain = nca.ToArray();
            var upperIv = storedIv.Reverse().ToArray();
            SwitchCrypto.Ctr(ctrKey, upperIv, sectionStart, nca.AsSpan(sectionStart, sectionLength));
            return (nca, plain);
        }
    }
}
