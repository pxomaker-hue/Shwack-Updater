using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Shwack.Core.Games;

/// <summary>Langues d'un jeu Switch, dans l'ordre des bits de SupportedLanguageFlag et des titres du NACP.</summary>
public enum GameLanguage
{
    AmericanEnglish, BritishEnglish, Japanese, French, German, LatinAmericanSpanish, Spanish, Italian,
    Dutch, CanadianFrench, Portuguese, Russian, Korean, TraditionalChinese, SimplifiedChinese, BrazilianPortuguese,
    Polish, Thai,
}

/// <summary>Fichier control.nacp : nom, éditeur, version affichée et langues déclarées par le jeu.</summary>
public sealed record Nacp(string Name, string Publisher, string DisplayVersion, IReadOnlyList<GameLanguage> Languages)
{
    public const int Size = 0x4000;
    private const int TitleCount = 16;
    private const int TitleSize = 0x300;
    private const int TitlesDataFormatOffset = 0x3215;

    public bool HasFrench => Languages.Contains(GameLanguage.French) || Languages.Contains(GameLanguage.CanadianFrench);

    public static Nacp Parse(byte[] data)
    {
        if (data.Length < 0x3070) throw new InvalidDataException("control.nacp tronqué.");

        static string Text(byte[] buffer, int offset, int max)
        {
            var span = buffer.AsSpan(offset, max);
            var end = span.IndexOf((byte)0);
            return Encoding.UTF8.GetString(end < 0 ? span : span[..end]).Trim();
        }

        var titles = Titles(data);
        var names = Enumerable.Range(0, titles.Length / TitleSize)
            .Select(i => (Name: Text(titles, i * TitleSize, 0x200), Publisher: Text(titles, i * TitleSize + 0x200, 0x100))).ToArray();
        // Nom affiché : français s'il existe, sinon anglais, sinon le premier renseigné.
        int[] preference = [(int)GameLanguage.French, (int)GameLanguage.CanadianFrench, (int)GameLanguage.AmericanEnglish, (int)GameLanguage.BritishEnglish];
        var pick = preference.Select(i => names[i]).Concat(names).FirstOrDefault(n => n.Name.Length > 0);

        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x302C));
        var languages = Enum.GetValues<GameLanguage>().Where(l => (flags & (1u << (int)l)) != 0).ToList();

        return new Nacp(pick.Name ?? "", pick.Publisher ?? "", Text(data, 0x3060, 0x10), languages);
    }

    /// <summary>
    /// Titres par langue. Depuis le firmware 21.0.0, un jeu peut les stocker compressés (TitlesDataFormat = 1) :
    /// taille sur 2 octets au début du NACP puis flux DEFLATE brut (à la place des 16 titres), qui donne 32 entrées de 0x300 octets.
    /// </summary>
    private static byte[] Titles(byte[] data)
    {
        if (data.Length <= TitlesDataFormatOffset || data[TitlesDataFormatOffset] != 1)
            return data.AsSpan(0, TitleCount * TitleSize).ToArray();

        var size = BinaryPrimitives.ReadUInt16LittleEndian(data);
        if (size is 0 or > 0x2FFE) throw new InvalidDataException("Titres compressés du NACP incohérents.");
        using var deflate = new DeflateStream(new MemoryStream(data, 2, size), CompressionMode.Decompress);
        var titles = new byte[32 * TitleSize];
        var read = 0;
        int n;
        while (read < titles.Length && (n = deflate.Read(titles, read, titles.Length - read)) > 0) read += n;
        return titles;
    }

    public static string FrenchName(GameLanguage l) => l switch
    {
        GameLanguage.AmericanEnglish => "Anglais (US)",
        GameLanguage.BritishEnglish => "Anglais (UK)",
        GameLanguage.Japanese => "Japonais",
        GameLanguage.French => "Français",
        GameLanguage.German => "Allemand",
        GameLanguage.LatinAmericanSpanish => "Espagnol (Amérique latine)",
        GameLanguage.Spanish => "Espagnol",
        GameLanguage.Italian => "Italien",
        GameLanguage.Dutch => "Néerlandais",
        GameLanguage.CanadianFrench => "Français (Canada)",
        GameLanguage.Portuguese => "Portugais",
        GameLanguage.Russian => "Russe",
        GameLanguage.Korean => "Coréen",
        GameLanguage.TraditionalChinese => "Chinois traditionnel",
        GameLanguage.SimplifiedChinese => "Chinois simplifié",
        GameLanguage.BrazilianPortuguese => "Portugais (Brésil)",
        GameLanguage.Polish => "Polonais",
        GameLanguage.Thai => "Thaï",
        _ => l.ToString(),
    };
}
