namespace HomeBudget.Budgeting;

public static class Cents
{
    /// <summary>
    /// Divides an amount in proportion to some weights, in whole cents that add up to exactly that amount.
    /// Cents left over by rounding go to the parts that lost the most.
    /// </summary>
    public static decimal[] Share(decimal total, IReadOnlyList<decimal> weights)
    {
        var all = weights.Sum();
        if (all == 0) return [.. weights.Select((_, i) => i == 0 ? total : 0)];

        var exact = weights.Select(weight => total * weight / all).ToArray();
        var parts = exact.Select(part => decimal.Round(part, 2, MidpointRounding.ToNegativeInfinity)).ToArray();
        var left = (int)((total - parts.Sum()) * 100);
        foreach (var i in Enumerable.Range(0, parts.Length).OrderByDescending(i => exact[i] - parts[i]).Take(left)) parts[i] += 0.01m;
        return parts;
    }
}
