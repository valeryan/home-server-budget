using HomeBudget.Data;
using HomeBudget.Rules;

namespace HomeBudget.Bank;

/// <summary>
/// Finds what two services both sent for one account. They have ids of their own and word things differently, so it
/// goes by the amount and the day.
/// </summary>
public static class HistoryMatch
{
    /// <summary>One service can go by the day of the purchase and another by the day the bank finished it.</summary>
    public const int DaysApart = 3;

    /// <summary>Pairs them up. Each is used once, so two purchases that look the same stay two.</summary>
    public static List<(BankTransaction Had, BankFeedTransaction Sent)> Pair(IEnumerable<BankTransaction> had, IEnumerable<BankFeedTransaction> sent)
    {
        var byAmount = sent.Where(one => !one.IsPending).ToLookup(one => one.Amount);
        var close =
            from ours in had
            where !ours.IsPending
            from theirs in byAmount[ours.Amount]
            let days = Math.Abs(ours.Date.DayNumber - theirs.Date.DayNumber)
            where days <= DaysApart
            // The nearest day goes first. Among those, the same wording does.
            orderby days, RuleText.Clean(ours.Description) == RuleText.Clean(theirs.Description) ? 0 : 1, ours.Date, ours.Id, theirs.Id
            select (ours, theirs);

        var (usedOurs, usedTheirs, pairs) = (new HashSet<BankTransaction>(), new HashSet<string>(), new List<(BankTransaction, BankFeedTransaction)>());
        foreach (var (ours, theirs) in close)
        {
            if (usedOurs.Contains(ours) || !usedTheirs.Add(theirs.Id)) continue;
            usedOurs.Add(ours);
            pairs.Add((ours, theirs));
        }
        return pairs;
    }
}
