namespace TACTLib;

/// <summary>
/// The Blizzard products. Only <see cref="HeroesOfTheStorm"/> can be loaded; the others are recognized so that loading one fails with a clear error.
/// </summary>
public enum TACTProduct
{
    /// <summary>fallback</summary>
    Unknown,

    /// <summary>agent</summary>
    Agent,

    /// <summary>bna</summary>
    BattleNetApp,

    /// <summary>catalogs</summary>
    Catalog,

    /// <summary>d2</summary>
    Diablo2,

    /// <summary>d3, d3b, d3cn, d3t</summary>
    Diablo3,

    /// <summary>dst2, dst2a, dst2dev, dst2e1, dst2t</summary>
    Destiny2,

    /// <summary>hero, heroc, herot</summary>
    HeroesOfTheStorm,

    /// <summary>hsb, hst</summary>
    Hearthstone,

    /// <summary>pro, prot, proc*, proc2*, proc3, prodev, prov</summary>
    Overwatch,

    /// <summary>s1, s1a, s1t</summary>
    StarCraft1,

    /// <summary>s2, s2b, s2t</summary>
    StarCraft2,

    /// <summary>viper, viperdev</summary>
    BlackOps4,

    /// <summary>w3, w3t</summary>
    Warcraft3,

    /// <summary>wow, wow_beta, wowdev, wowe1, wowe2, wowe3, wowt, wowv, wowz</summary>
    WorldOfWarcraft,

    /// <summary>odin</summary>
    ModernWarfare,

    /// <summary>fenris</summary>
    Diablo4,
}

public static class ProductHelpers
{
    // the product uid prefixes, in the order they are checked
    private static readonly (string Prefix, TACTProduct Product)[] s_uidPrefixes =
    [
        ("hero", TACTProduct.HeroesOfTheStorm),
        ("hs", TACTProduct.Hearthstone),
        ("w3", TACTProduct.Warcraft3),
        ("s1", TACTProduct.StarCraft1),
        ("s2", TACTProduct.StarCraft2),
        ("wow", TACTProduct.WorldOfWarcraft),
        ("d2", TACTProduct.Diablo2),
        ("d3", TACTProduct.Diablo3),
        ("agent", TACTProduct.Agent),
        ("pro", TACTProduct.Overwatch),
        ("bna", TACTProduct.BattleNetApp),
        ("dst2", TACTProduct.Destiny2),
        ("viper", TACTProduct.BlackOps4),
        ("odin", TACTProduct.ModernWarfare),
        ("fenris", TACTProduct.Diablo4),
        ("catalogs", TACTProduct.Catalog),
    ];

    /// <summary>
    /// Get <see cref="TACTProduct"/> from product uid
    /// </summary>
    /// <param name="productCode">Product uid</param>
    /// <returns>Product type, or <see cref="TACTProduct.Unknown"/> if it is <see langword="null"/>, empty, or not recognized</returns>
    public static TACTProduct TryGetProductFromUID(string? productCode)
    {
        if (string.IsNullOrEmpty(productCode))
        {
            return TACTProduct.Unknown;
        }

        foreach (var (prefix, product) in s_uidPrefixes)
        {
            if (productCode.StartsWith(prefix, StringComparison.Ordinal))
            {
                return product;
            }
        }

        return TACTProduct.Unknown;
    }
}