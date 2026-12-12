using System.Text.Json;

namespace PortfolioManager.Api.Models;

/// <summary>
/// Initial qualitative price volatility in IRR, not credit/liquidity risk or an investor's risk tolerance.
/// Fund types are taken from FIPIRAN; these are policy labels, not measured historical volatility.
/// </summary>
public static class AssetPriceVolatilityRisk
{
    public const string Unassessed = "unassessed";
    public const string ValidationPattern = @"\A(very_low|low|medium|high|very_high|unassessed)\z";

    private sealed record FundRisk(string Identifier, string InsCode, string Risk);
    private static readonly Dictionary<string, string> FundRisks = LoadFundRisks();

    private static Dictionary<string, string> LoadFundRisks()
    {
        // Immutable FIPIRAN fund-type snapshot retrieved 2026-11-20. Registration numbers and TSETMC
        // codes match both redemption funds and ETFs without relying on ambiguous display names.
        using var stream = typeof(AssetPriceVolatilityRisk).Assembly
            .GetManifestResourceStream("PortfolioManager.Api.Data.AssetRiskFundCatalog.json")!;
        var funds = JsonSerializer.Deserialize<List<FundRisk>>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fund in funds)
        {
            result[fund.Identifier] = fund.Risk;
            if (!string.IsNullOrWhiteSpace(fund.InsCode)) result[fund.InsCode] = fund.Risk;
        }
        return result;
    }

    public static string FromFundType(int type) => type switch
    {
        4 => "low", // Fixed income: distribution dates can still produce price drops.
        7 or 24 => "medium", // Mixed / capital-guaranteed: guarantees do not prevent interim price changes.
        12 or 16 or 22 => "very_high", // Venture capital, private equity, leveraged premium units.
        5 or 6 or 13 or 14 or 17 or 18 or 21 or 23 or 25 => "high",
        _ => Unassessed
    };

    public static string Classify(Asset asset)
    {
        var type = asset.Type.Trim().ToLowerInvariant();
        if (type is "fund" or "etf")
        {
            // Explicit fixed-income names must not be hidden by an outdated catalog entry.
            if (HasFixedIncomeName(asset.Name)) return "low";
            if (FundRisks.TryGetValue(asset.Identifier, out var risk) ||
                (asset.TsetmcInsCode is not null && FundRisks.TryGetValue(asset.TsetmcInsCode, out risk)))
                return risk;

            var name = asset.Name.Replace('ي', 'ی').Replace('ك', 'ک').Replace("\u200c", "").Trim();
            if (name.Contains("اهرم") || name.Contains("جسورانه") || name.Contains("خصوصی") ||
                name.StartsWith("ص.ج.") || name.StartsWith("ص.س.ج.")) return "very_high";
            if (name.Contains("ثابت") || name.Contains("اوراق دولتی") || name.EndsWith("-د")) return "low";
            if (name.Contains("مختلط") || name.Contains("تضمین اصل") || name.Contains("تضمین ا.") || name.EndsWith("-م")) return "medium";
            if (name.Contains("سهام") || name.Contains("شاخص") || name.Contains("بخشی") || name.Contains("کالا") ||
                name.Contains("طلا") || name.Contains("نقره") || name.Contains("املاک") || name.Contains("پروژه") ||
                name.Contains("بازارگردان") || name.Contains("بازار گردان") || name.Contains("توسعه بازار سرمایه") ||
                name.EndsWith("-س") || name.EndsWith("-ب")) return "high";
            return Unassessed;
        }

        return type switch
        {
            "cash" when asset.Identifier.Equals("IRR", StringComparison.OrdinalIgnoreCase) => "very_low",
            "crypto" when asset.Identifier.ToUpperInvariant() is "USDT" or "USDC" or "DAI" => "high", // USD-linked, still volatile in IRR.
            "crypto" or "option" or "future" => "very_high",
            "stock" or "index" or "gold" or "coin" or "metal" or "currency" or "certificate" => "high",
            _ => Unassessed // Salaf terms and unknown types need individual assessment.
        };
    }

    public static bool HasFixedIncomeName(string name)
    {
        name = name.Replace('ي', 'ی').Replace('ك', 'ک').Replace("\u200c", "").Trim();
        if (name.Contains("اهرم") || name.Contains("جسورانه") || name.Contains("خصوصی")) return false;
        return name.Contains("ثابت") || name.Contains("اوراق دولتی") || name.EndsWith("-د");
    }
}
