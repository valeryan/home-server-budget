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
            else if (item.Price < 0 && bought.FindLastIndex(one => one.Price + item.Price > 0) is >= 0 and var at) bought[at] = bought[at] with { Price = bought[at].Price + item.Price };
        }
        return bought;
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
        var fits = ways.SelectMany(way => Fits(way)).OrderByDescending(fit => fit.Agree).ThenBy(fit => fit.Off).ThenBy(fit => fit.Unused).ThenBy(fit => fit.Untaxed).ToList();
        if (fits.Count == 0) return unknown;
        var best = fits[0];
        return fits.Skip(1).TakeWhile(fit => (fit.Agree, fit.Off, fit.Unused, fit.Untaxed) == (best.Agree, best.Off, best.Unused, best.Untaxed)).All(fit => fit.Rates.SequenceEqual(best.Rates))
            ? [.. best.Rates.Select(rate => (decimal?)rate)] : unknown;

        IEnumerable<(decimal[] Rates, int Agree, decimal Off, int Unused, decimal Untaxed)> Fits(Func<ReadItem, string> way)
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
                var off = Math.Abs(sums.Values.Sum() - paid);
                if (off > 0.01m) continue;
                yield return (each, rates.Count(rate => printed.Any(one => one.Rate == rate && one.Amount == sums[rate])), off, rates.Except(each).Count(), items.Where((_, i) => each[i] == 0).Sum(item => item.Price));
            }
        }
    }
}
