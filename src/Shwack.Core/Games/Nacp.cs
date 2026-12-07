using System.Buffers.Binary;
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

    public bool HasFrench => Languages.Contains(GameLanguage.French) || Languages.Contains(GameLanguage.CanadianFrench);

    public static Nacp Parse(byte[] data)
    {
        if (data.Length < 0x3070) throw new InvalidDataException("control.nacp tronqué.");

        string Text(int offset, int max)
        {
            var span = data.AsSpan(offset, max);
            var end = span.IndexOf((byte)0);
            return Encoding.UTF8.GetString(end < 0 ? span : span[..end]).Trim();
        }

        var names = Enumerable.Range(0, TitleCount).Select(i => (Name: Text(i * 0x300, 0x200), Publisher: Text(i * 0x300 + 0x200, 0x100))).ToArray();
        // Nom affiché : français s'il existe, sinon anglais, sinon le premier renseigné.
        int[] preference = [(int)GameLanguage.French, (int)GameLanguage.CanadianFrench, (int)GameLanguage.AmericanEnglish, (int)GameLanguage.BritishEnglish];
        var pick = preference.Select(i => names[i]).Concat(names).FirstOrDefault(n => n.Name.Length > 0);

        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x302C));
        var languages = Enum.GetValues<GameLanguage>().Where(l => (flags & (1u << (int)l)) != 0).ToList();

        return new Nacp(pick.Name ?? "", pick.Publisher ?? "", Text(0x3060, 0x10), languages);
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
