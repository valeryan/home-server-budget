namespace HomeBudget.Receipts;

/// <summary>What can be worked out from a receipt's own numbers, without asking the AI.</summary>
public static class ReceiptMath
{
    private const int MostGroups = 5, MostRates = 3;

    /// <summary>
    /// Takes discounts off the items they're printed under, so that every line left is something that was bought.
    /// </summary>
    public static List<ReadItem> TakeOffDiscounts(IEnumerable<ReadItem> items)
    {
        List<ReadItem> bought = [];
        foreach (var item in items)
        {
            if (item.Price > 0) bought.Add(item);
            // One item that can take all of it, or else as many as it needs.
            var off = -item.Price;
            for (var at = bought.FindLastIndex(one => one.Price >= off) is >= 0 and var enough ? enough : bought.Count - 1; off > 0 && at >= 0; at--)
            {
                var part = Math.Min(off, bought[at].Price);
                bought[at] = bought[at] with { Price = bought[at].Price - part };
                off -= part;
            }
        }
        // What was free doesn't need a line.
        return [.. bought.Where(item => item.Price > 0)];
    }

    /// <summary>
    /// The tax rate of each item. Receipts mark items that are taxed alike with the same letter, but stores use different
    /// letters, so this tries the printed rates on each letter and keeps what gives exactly the tax that was paid.
    /// Null for all of them when nothing does, or when more than one answer fits as well.
    /// </summary>
    public static decimal?[] Rates(IReadOnlyList<ReadItem> items, IReadOnlyList<PrintedTax> printed, decimal? tax)
    {
        var unknown = new decimal?[items.Count];
        if (tax is not { } paid) return unknown;
        if (paid == 0) return [.. items.Select(_ => (decimal?)0)];
        List<decimal> rates = [.. printed.Select(one => one.Rate).Where(rate => rate is > 0 and < 30).Distinct()];
        if (rates.Count is 0 or > MostRates) return unknown;

        Func<ReadItem, string>[] ways = [item => item.Code, item => item.Mark, item => $"{item.Mark} {item.Code}"];
        // The simplest way to tell items apart comes first when two explain it as well.
        var fits = ways.SelectMany((way, i) => Fits(way).Select(fit => (fit.Rates, How: (-fit.Agree, fit.Unused, i)))).OrderBy(fit => fit.How).ToList();
        if (fits.Count == 0) return unknown;
        var best = fits[0];
        return fits.TakeWhile(fit => fit.How == best.How).All(fit => fit.Rates.SequenceEqual(best.Rates))
            ? [.. best.Rates.Select(rate => (decimal?)rate)] : unknown;

        IEnumerable<(decimal[] Rates, int Agree, int Unused)> Fits(Func<ReadItem, string> way)
        {
            var letters = items.Select(way).Distinct().ToList();
            if (letters.Count > MostGroups) yield break;
            decimal[] choices = [.. rates, 0];
            for (var number = 0; number < Math.Pow(choices.Length, letters.Count); number++)
            {
                var left = number;
                var chosen = letters.ToDictionary(letter => letter, _ => { var rate = choices[left % choices.Length]; left /= choices.Length; return rate; });
                decimal[] each = [.. items.Select(item => chosen[way(item)])];
                var sums = rates.ToDictionary(rate => rate, rate => decimal.Round(items.Where((_, i) => each[i] == rate).Sum(item => item.Price) * rate / 100, 2, MidpointRounding.AwayFromZero));
                // Some registers round each item, which can be a cent off.
                if (Math.Abs(sums.Values.Sum() - paid) > 0.01m) continue;
                yield return (each, rates.Count(rate => printed.Any(one => one.Rate == rate && one.Amount == sums[rate])), rates.Except(each).Count());
            }
        }
    }
}
