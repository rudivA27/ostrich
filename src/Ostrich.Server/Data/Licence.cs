namespace Ostrich.Server.Data;

/// <summary>Licence tiers. Every tier has every feature; only the tag count differs.</summary>
public static class Licence
{
    public static readonly string[] Tiers = ["Small", "Medium", "Unlimited"];

    public static int? TagLimit(string tier) => tier switch
    {
        "Small" => 5_000,
        "Medium" => 10_000,
        _ => null,
    };
}
