using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Spending;

namespace HomeBudget.Suggestions;

/// <summary>How often something seems to happen, read from the days it did.</summary>
/// <param name="Next">The first time it's due after the last one seen.</param>
public record Rhythm(Repeats Repeats, DateOnly Next, int? SecondDay = null)
{
    /// <summary>Whether a schedule someone entered comes as often, and around the same days.</summary>
    public bool IsLike(Schedule schedule)
    {
        if (schedule.Repeats != Repeats || Repeats == Repeats.EveryBudget) return false;
        var around = Repeats switch { Repeats.Weekly => 7, Repeats.EveryTwoWeeks => 14, Repeats.EveryFourWeeks => 28, _ => 30 };
        var apart = Repeats >= Repeats.TwiceAMonth ? Math.Abs(schedule.First.Day - Next.Day) : Math.Abs(schedule.First.DayNumber - Next.DayNumber) % around;
        return Math.Min(apart, around - apart) <= (around > 14 ? 5 : 2);
    }

    /// <summary>The schedule from a day on. That day can be before some of the ones already seen.</summary>
    public Schedule From(DateOnly day)
    {
        // Counted back a year or so, which every schedule here lands on exactly.
        var schedule = new Schedule { Repeats = Repeats, First = Repeats >= Repeats.TwiceAMonth ? Next.AddYears(-1) : Next.AddDays(-364), SecondDay = SecondDay };
        var first = schedule.Between(day, day.AddYears(2)).First();
        if (Repeats == Repeats.TwiceAMonth)
        {
            // It can start on either of its two days. The other one is then the second.
            var isNext = first.Day == Math.Min(Next.Day, DateTime.DaysInMonth(first.Year, first.Month));
            return schedule with { First = first, SecondDay = isNext ? SecondDay : Next.Day };
        }
        // Moving on from the 31st through a shorter month must not turn it into the 28th for good.
        return schedule with { First = first, OnLastDay = Next.Day > first.Day && Repeats > Repeats.TwiceAMonth };
    }
}

/// <summary>Bank transactions on one account that seem to be the same thing: same direction, and the same text from the bank.</summary>
/// <param name="Text">What they share. A rule looks for it.</param>
/// <param name="Smallest">Set when the text alone also covers something else, so the amount has to tell them apart.</param>
/// <param name="Other">The account on the other side, when they are transfers.</param>
/// <param name="AlsoTexts">What else the bank writes for the same transfer, because a note someone typed can take the place of its own words.</param>
/// <param name="Run">How many of the last ones the schedule was read from. What came before them didn't keep to it.</param>
/// <param name="Before">The same bill while it was still paid from another account.</param>
public record Pattern(
    Account Account, bool IsMoneyIn, string Text, IReadOnlyList<BankTransaction> Seen, Rhythm? Rhythm = null,
    decimal? Smallest = null, decimal? Largest = null, Account? Other = null, IReadOnlyList<string>? AlsoTexts = null, int Run = 0, Pattern? Before = null)
{
    /// <summary>Tells one pattern from another on a page, and when an answer about it is saved.</summary>
    public string Key => AlsoTexts is null ? $"{Account.Id}|{(IsMoneyIn ? "in" : "out")}|{Text}|{Smallest}" : $"{Account.Id}|{(IsMoneyIn ? "in" : "out")}|account {Other!.Id}|";

    public BankTransaction Last => Seen[^1];
    public decimal Total => Seen.Sum(bank => Math.Abs(bank.Amount));

    /// <summary>The ones that keep to the schedule, or all of them without one.</summary>
    public IReadOnlyList<BankTransaction> Recent => Run == 0 || Run >= Seen.Count ? Seen : [.. Seen.Skip(Seen.Count - Run)];

    /// <summary>How often it came on schedule, wherever it was paid from.</summary>
    public int Times => Recent.Count + (Before?.Times ?? 0);

    /// <summary>Each amount it had, in order. A bill that got a new price has two.</summary>
    private List<decimal> Prices
    {
        get
        {
            var prices = new List<decimal>();
            foreach (var amount in Recent.Select(bank => Math.Abs(bank.Amount)))
                if (prices.Count == 0 || !Patterns.AreAlike([prices[^1], amount])) prices.Add(amount);
            return prices;
        }
    }

    /// <summary>Always about the same amount, apart from a new price now and then.</summary>
    public bool IsSteady => Prices.Count <= 1 + Recent.Count / 6 || Recent.Count > 4 && Patterns.AreAlike(Recent.TakeLast(4).Select(bank => Math.Abs(bank.Amount)));

    /// <summary>The amount to expect: the last one if it hardly changes, or the middle one of the last few. Without a schedule, the middle one of all.</summary>
    public decimal Usual
    {
        get
        {
            if (IsSteady) return Math.Abs(Last.Amount);
            var amounts = Recent.TakeLast(Rhythm is null ? Recent.Count : 5).Select(bank => Math.Abs(bank.Amount)).Order().ToList();
            return amounts[amounts.Count / 2];
        }
    }

    public string Reason
    {
        get
        {
            var times = Seen.Count == 1 ? $"Seen once, on {Show.Day(Last.Date)}" : $"Seen {Seen.Count} times";
            var often = Rhythm?.Repeats switch
            {
                null => "",
                Repeats.Weekly => ", a week apart",
                Repeats.EveryTwoWeeks => ", 2 weeks apart",
                Repeats.EveryFourWeeks => ", 4 weeks apart",
                Repeats.TwiceAMonth => ", twice a month",
                Repeats.Monthly => ", about a month apart",
                _ => ", about 3 months apart",
            };
            var amounts = Seen.Select(bank => Math.Abs(bank.Amount)).ToList();
            var how = Seen.Count == 1 ? "" : Patterns.AreAlike(amounts) ? ", always about the same amount" : IsSteady && Prices.Count > 1 ? $", {Show.Money(Usual)} now and {Show.Money(Prices[^2])} before" : IsSteady && Run < Seen.Count ? ", always about the same amount" : $", {Show.Money(amounts.Min())} to {Show.Money(amounts.Max())}";
            if (Run > 0 && Run < Seen.Count) often = often.Replace(", ", ", lately ");
            var before = Before is null ? "" : $" Before that, {(Before.Seen.Count == 1 ? "once" : $"{Before.Seen.Count} times")} from {Before.Account.Name}.";
            return $"{times}{often}{how}.{before}";
        }
    }
}

/// <summary>Finds what repeats in the bank's history. Only counts and compares, so it gives the same answer every time.</summary>
public static class Patterns
{
    /// <summary>A little over a year. Schedules go by the last payments, so an old habit doesn't hide a new one.</summary>
    public const int DaysToLookAt = 400;

    /// <summary>The largest part of a price that can change at once for it to still be the same bill.</summary>
    private const decimal MostChange = 0.35m;

    public static List<Pattern> Find(SpendingData data)
    {
        var bank = data.Bank.Where(b => b is { IsPending: false, BankAccount.Account: { IsRetired: false, IsInvestment: false } } && b.Amount != 0).ToList();
        if (bank.Count == 0) return [];
        var since = bank.Max(b => b.Date).AddDays(-DaysToLookAt);
        bank.RemoveAll(b => b.Date < since);
        var others = OtherSides(data, bank);
        return [.. bank.GroupBy(b => (Account: b.BankAccount.Account!, b.IsMoneyIn, Text: RuleText.Suggest(b.Description, b.Payee), Other: others.GetValueOrDefault(b)))
            .SelectMany(group => Split(new Pattern(group.Key.Account, group.Key.IsMoneyIn, group.Key.Text, [.. group.OrderBy(b => b.Date).ThenBy(b => b.Id)], Other: group.Key.Other)))
            .OrderBy(pattern => pattern.Text)];
    }

    /// <summary>One service can take several payments under one name. Each amount that repeats on its own becomes its own pattern.</summary>
    private static IEnumerable<Pattern> Split(Pattern all)
    {
        if (all.Seen.Count == 1) return [all];
        var steady = ByAmount(all.Seen).Select(group => TimedAlike(all with { Seen = group })).Where(part => part.Rhythm is not null).ToList();
        var groups = steady.Where(part => part.Seen.Count > 2).Select(part => part.Seen.ToList()).ToList();
        // Two monthly bills to one company can look like one that comes twice a month. One after the other, it's one bill with a new price.
        var switched = Switched(all.Seen);
        if (switched > 0 && Halves(all, switched) is { } halves) return halves;
        var isAnother = switched > 0;
        var isSeveral = isAnother || groups.Count > 1 && groups.Sum(group => group.Count) == all.Seen.Count
            && groups.Exists(one => groups.Exists(two => one != two && one[0].Date <= two[^1].Date && two[0].Date <= one[^1].Date));
        if (!isSeveral && Timed(all) is { Rhythm: not null } timed) return [timed];
        // Two at a new price are enough when they go on where the old price stopped.
        groups.AddRange(steady.Where(part => part.Seen.Count == 2 && (isAnother || steady.Exists(old => old.Seen.Count > 2 && Follows(old, part) is not null))).Select(part => part.Seen.ToList()));

        // A regular visit without set days, such as lawn care, among extras that cost something else.
        if (all.Other is null) groups.AddRange(ByAmount(all.Seen).Where(group => group.Count < all.Seen.Count && IsNowAndThen(group) && !groups.Exists(taken => taken.Exists(group.Contains))));

        var found = new List<Pattern>();
        var rest = all.Seen.ToList();
        foreach (var amounts in groups)
        {
            var part = all with { Seen = amounts };
            var usual = part.Usual;
            // Wide enough for a small price change, unless that would reach one of the others.
            var others = all.Seen.Except(amounts).Select(b => Math.Abs(b.Amount)).ToList();
            var (low, high) = (decimal.Round(usual * 0.9m, 2), decimal.Round(usual * 1.1m, 2));
            if (others.Any(amount => amount >= low && amount <= high)) (low, high) = (decimal.Round(usual * 0.95m, 2), decimal.Round(usual * 1.05m, 2));
            if (others.Any(amount => amount >= low && amount <= high)) (low, high) = (amounts.Min(b => Math.Abs(b.Amount)), amounts.Max(b => Math.Abs(b.Amount)));
            found.Add(Timed(part) with { Smallest = low, Largest = high });
            rest.RemoveAll(amounts.Contains);
        }
        if (rest.Count > 0) found.Add(all with { Seen = rest });
        return found;
    }

    /// <summary>Transfers to one account are one thing to a person, whatever each of them was called. One with a schedule of its own stays apart.</summary>
    public static IEnumerable<Pattern> Together(IEnumerable<Pattern> patterns)
    {
        var all = patterns.ToList();
        foreach (var group in all.Where(pattern => pattern is { Other: not null, Rhythm: null }).GroupBy(pattern => (pattern.Account, pattern.IsMoneyIn, pattern.Other)).Where(group => group.Count() > 1).ToList())
        {
            var last = group.MaxBy(pattern => pattern.Last.Date)!;
            var one = last with
            {
                Seen = [.. group.SelectMany(pattern => pattern.Seen).OrderBy(bank => bank.Date).ThenBy(bank => bank.Id)], Smallest = null, Largest = null,
                AlsoTexts = [.. group.Select(pattern => pattern.Text).Distinct().Where(text => text != last.Text)],
            };
            all.RemoveAll(group.Contains);
            all.Add(Timed(one with { Rhythm = null, Run = 0 }));
        }
        return all;
    }

    private static List<List<BankTransaction>> ByAmount(IEnumerable<BankTransaction> seen)
    {
        var groups = new List<List<BankTransaction>>();
        foreach (var bank in seen.OrderBy(b => Math.Abs(b.Amount)))
        {
            if (groups.LastOrDefault() is { } last && AreAlike([Math.Abs(last[0].Amount), Math.Abs(bank.Amount)])) last.Add(bank);
            else groups.Add([bank]);
        }
        groups.ForEach(group => group.Sort((one, other) => (one.Date, one.Id).CompareTo((other.Date, other.Id))));
        return groups;
    }

    /// <summary>Within 1 percent or 2 cents, because pay and premiums move by a cent.</summary>
    public static bool AreAlike(IEnumerable<decimal> amounts)
    {
        var all = amounts.ToList();
        return all.Max() - all.Min() <= Math.Max(0.02m, all.Max() * 0.01m);
    }

    /// <summary>
    /// The bill that <paramref name="now"/> goes on from: it stopped, and the next payment came when this one was due. The name is for the caller to
    /// compare. A new price or account can't also skip a payment. Null if they don't fit, or how often they come together.
    /// </summary>
    public static Rhythm? Follows(Pattern old, Pattern now)
    {
        if (old.IsMoneyIn != now.IsMoneyIn || old.Other != now.Other || old.Last.Date >= now.Seen[0].Date || old.Recent.Count + now.Seen.Count < 3) return null;
        // Everything new has to be part of it.
        if (now.Recent.Count != now.Seen.Count || now is { Rhythm: null, Seen.Count: > 1 } || old is { Rhythm: null, Seen.Count: > 1 }) return null;
        var (was, first) = (Math.Abs(old.Last.Amount), Math.Abs(now.Seen[0].Amount));
        var isSame = AreAlike([was, first]);
        if (!isSame && (Math.Abs(was - first) > Math.Max(was, first) * MostChange || old.Seen.Count == 1 || now.Seen.Count == 1)) return null;
        if (FindRhythm([.. old.Recent.TakeLast(4).Concat(now.Seen.Take(4)).Select(bank => bank.Date)]) is not { } both) return null;
        if (old.Rhythm is { } one && one.Repeats != both.Repeats || now.Rhythm is { } two && two.Repeats != both.Repeats) return null;
        var isOnTime = SpendingData.Apart(old.Last.Date, now.Seen[0].Date) <= (both.Repeats switch { Repeats.Weekly => 9, Repeats.EveryTwoWeeks => 16, Repeats.EveryFourWeeks => 28, Repeats.TwiceAMonth => 20, Repeats.Monthly => 36, _ => 97 });
        return isSame && old.Account == now.Account || isOnTime ? now.Rhythm ?? both : null;
    }

    /// <summary>The same amount at least 4 times, with 12 to 50 days in between. Shopping seldom comes to the same amount.</summary>
    public static bool IsNowAndThen(IReadOnlyList<BankTransaction> seen) => seen.Count > 3 && AreAlike(seen.Select(bank => Math.Abs(bank.Amount)))
        && seen.Zip(seen.Skip(1), (one, next) => next.Date.DayNumber - one.Date.DayNumber).All(gap => gap is >= 12 and <= 50);

    /// <summary>One steady amount took the place of a very different one, such as another policy with the same insurer. That's more than a new price. Says where, or 0.</summary>
    private static int Switched(IReadOnlyList<BankTransaction> seen)
    {
        var amounts = seen.Select(bank => Math.Abs(bank.Amount)).ToList();
        return Enumerable.Range(2, Math.Max(0, amounts.Count - 3)).FirstOrDefault(i => AreAlike([amounts[i - 2], amounts[i - 1]]) && AreAlike([amounts[i], amounts[i + 1]])
            && Math.Abs(amounts[i] - amounts[i - 1]) > Math.Max(amounts[i], amounts[i - 1]) * MostChange);
    }

    /// <summary>
    /// What came before and after another bill took over. The new one has to keep to a schedule. The old one ended, and its last payments can come at odd
    /// times, so its amounts only have to be close to each other.
    /// </summary>
    private static List<Pattern>? Halves(Pattern all, int at)
    {
        var (before, after) = (Timed(all with { Seen = [.. all.Seen.Take(at)] }), Timed(all with { Seen = [.. all.Seen.Skip(at)] }));
        if (after.Rhythm is null || after.Run < after.Seen.Count) return null;
        var old = before.Seen.Select(bank => Math.Abs(bank.Amount)).ToList();
        if (old.Max() - old.Min() > old.Max() * MostChange) return null;
        static (decimal Low, decimal High) Range(Pattern half, decimal part) => (decimal.Round(half.Seen.Min(b => Math.Abs(b.Amount)) * (1 - part), 2), decimal.Round(half.Seen.Max(b => Math.Abs(b.Amount)) * (1 + part), 2));
        foreach (var part in new[] { 0.1m, 0 })
        {
            var (one, two) = (Range(before, part), Range(after, part));
            if (one.High < two.Low || two.High < one.Low) return [before with { Smallest = one.Low, Largest = one.High }, after with { Smallest = two.Low, Largest = two.High }];
        }
        return null;
    }

    /// <summary>With its schedule. If one purchase only happens to cost almost the same, the ones with exactly one amount are tried without it.</summary>
    private static Pattern TimedAlike(Pattern pattern)
    {
        var timed = Timed(pattern);
        if (timed.Rhythm is not null) return timed;
        var same = pattern.Seen.GroupBy(bank => bank.Amount).MaxBy(group => group.Count())!.ToList();
        return same.Count < 2 || same.Count == pattern.Seen.Count ? timed : Timed(pattern with { Seen = same });
    }

    /// <summary>With its schedule, going by the last payments if the earlier ones didn't keep to it.</summary>
    private static Pattern Timed(Pattern pattern)
    {
        if (FindRhythm(pattern) is { } all) return pattern with { Rhythm = all, Run = pattern.Seen.Count };
        for (var left = pattern.Seen.Count - 1; left > 2; left--)
        {
            var run = pattern with { Seen = [.. pattern.Seen.Skip(pattern.Seen.Count - left)] };
            if (FindRhythm(run) is not { } rhythm) continue;
            // A few trips to a shop can be a week apart by chance, so a short run needs more to go by.
            if (rhythm.Repeats == Repeats.EveryThreeMonths || left > 3 && (rhythm.Repeats >= Repeats.Monthly || run.IsSteady)) return pattern with { Rhythm = rhythm, Run = left };
        }
        return pattern;
    }

    private static Rhythm? FindRhythm(Pattern pattern)
    {
        var days = pattern.Seen.Select(b => b.Date).ToList();
        // Two on one day are two purchases, not a schedule.
        if (days.Distinct().Count() != days.Count) return null;
        var rhythm = FindRhythm(days);
        // Seen only twice, the amount has to agree too, or any two trips to a shop would look like a bill.
        return days.Count > 2 || rhythm is null || Math.Abs(pattern.Seen[0].Amount) is var one && Math.Abs(pattern.Seen[1].Amount) is var two
            && Math.Abs(one - two) <= Math.Max(one, two) * 0.25m ? rhythm : null;
    }

    /// <param name="days">In order, with no day twice.</param>
    public static Rhythm? FindRhythm(IReadOnlyList<DateOnly> days)
    {
        if (days.Count < 2) return null;
        var gaps = days.Zip(days.Skip(1), (one, next) => next.DayNumber - one.DayNumber).ToList();
        var last = days[^1];

        if (days.Count >= 3)
        {
            foreach (var (every, repeats) in new[] { (7, Repeats.Weekly), (14, Repeats.EveryTwoWeeks) })
            {
                if (!gaps.All(gap => Math.Abs(gap - every) <= 2)) continue;
                // A holiday can move one payment, so the weekday comes from most of them.
                var weekday = days.GroupBy(day => day.DayOfWeek).MaxBy(group => group.Count())!.Key;
                var next = last.AddDays(every);
                return new Rhythm(repeats, Enumerable.Range(-3, 7).Select(next.AddDays).First(day => day.DayOfWeek == weekday));
            }
            if (days.Count >= 4 && gaps.All(gap => gap == 28)) return new Rhythm(Repeats.EveryFourWeeks, last.AddDays(28));
            if (days.Count >= 4 && gaps.All(gap => gap is >= 11 and <= 20) && TwoDays(days) is { } two)
            {
                var schedule = new Schedule { Repeats = Repeats.TwiceAMonth, First = new DateOnly(last.Year, last.Month, two.First).AddMonths(-1), SecondDay = two.Second };
                var next = schedule.Between(last.AddDays(5), last.AddMonths(2)).First();
                return new Rhythm(Repeats.TwiceAMonth, next, next.Day == two.First ? two.Second : two.First);
            }
        }

        // One month in five can be missing, such as when it was paid some other way.
        if (gaps.All(gap => gap is >= 26 and <= 36 or >= 56 and <= 67) && gaps.Count(gap => gap > 36) * 4 <= gaps.Count && DueDay(days) is { } day) return new Rhythm(Repeats.Monthly, On(last, day, 1));
        if (gaps.All(gap => gap is >= 85 and <= 97) && DueDay(days) is { } quarter) return new Rhythm(Repeats.EveryThreeMonths, On(last, quarter, 3));
        return null;
    }

    /// <summary>The day of the month it's really due. Weekends and holidays only ever make a payment later.</summary>
    private static int? DueDay(IReadOnlyList<DateOnly> days)
    {
        var day = Earliest(days);
        return days.Max(seen => Late(seen, day)) <= 5 ? day : null;
    }

    /// <summary>The start of the shortest stretch of days that covers them all, which can run over the end of a month.</summary>
    private static int Earliest(IReadOnlyList<DateOnly> days) =>
        days.Select(day => day.Day).Distinct().MinBy(day => days.Max(seen => Late(seen, day)));

    private static int Late(DateOnly seen, int day)
    {
        var due = new DateOnly(seen.Year, seen.Month, Math.Min(day, DateTime.DaysInMonth(seen.Year, seen.Month)));
        if (due > seen)
        {
            var before = seen.AddMonths(-1);
            due = new DateOnly(before.Year, before.Month, Math.Min(day, DateTime.DaysInMonth(before.Year, before.Month)));
        }
        return seen.DayNumber - due.DayNumber;
    }

    private static DateOnly On(DateOnly last, int day, int months)
    {
        // Something due on the 30th can be seen on the 2nd, and the next one is still due on the 30th of that month.
        var due = last.AddDays(-Late(last, day));
        var month = new DateOnly(due.Year, due.Month, 1).AddMonths(months);
        return new DateOnly(month.Year, month.Month, Math.Min(day, DateTime.DaysInMonth(month.Year, month.Month)));
    }

    private static (int First, int Second)? TwoDays(IReadOnlyList<DateOnly> days)
    {
        var (even, odd) = (days.Where((_, i) => i % 2 == 0).ToList(), days.Where((_, i) => i % 2 == 1).ToList());
        if (DueDay(even) is not { } one || DueDay(odd) is not { } other || Math.Abs(one - other) < 5) return null;
        return one < other ? (one, other) : (other, one);
    }

    // Transfers

    /// <summary>
    /// The account on the other side of each transfer. Found by the account number the bank mentions, or by the same
    /// amount leaving one connected account and reaching another within a few days.
    /// </summary>
    private static Dictionary<BankTransaction, Account> OtherSides(SpendingData data, List<BankTransaction> bank)
    {
        var found = new Dictionary<BankTransaction, Account>();
        foreach (var one in bank)
        {
            if (one.Transaction is { IsTransfer: true } known)
            {
                var other = known.FromAccountId == one.BankAccount.AccountId ? known.ToAccount : known.FromAccount;
                if (other is not null) found[one] = other;
            }
            else if (one.Transaction is null && Mentioned(one, data.Accounts) is { } account) found[one] = account;
        }

        // Its other side often has no number of its own, such as "Payment received".
        foreach (var (one, account) in found.ToList())
        {
            if (bank.Where(b => b.Transaction is null && b.Amount == -one.Amount && b.BankAccount.AccountId == account.Id && !found.ContainsKey(b)
                && SpendingData.Apart(b.Date, one.Date) <= Matcher.TransferDays).MinBy(b => SpendingData.Apart(b.Date, one.Date)) is { } side) found[side] = one.BankAccount.Account!;
        }

        var open = bank.Where(b => b.Transaction is null && !found.ContainsKey(b)).ToList();
        foreach (var one in open.Where(b => !b.IsMoneyIn))
        {
            var match = open.Where(b => b.Amount == -one.Amount && b.BankAccountId != one.BankAccountId && !found.ContainsKey(b)
                && SpendingData.Apart(b.Date, one.Date) <= Matcher.TransferDays).MinBy(b => SpendingData.Apart(b.Date, one.Date));
            if (match is null) continue;
            (found[one], found[match]) = (match.BankAccount.Account!, one.BankAccount.Account!);
        }

        // A purchase can match a deposit by chance. If most of what looks like it isn't a transfer, it isn't either.
        foreach (var alike in bank.GroupBy(b => (b.BankAccountId, b.IsMoneyIn, RuleText.Suggest(b.Description, b.Payee))))
        {
            if (alike.Count(found.ContainsKey) * 2 >= alike.Count()) continue;
            foreach (var one in alike) found.Remove(one);
        }
        return found;
    }

    private static Account? Mentioned(BankTransaction one, List<Account> accounts) =>
        RuleText.AccountEnding(one.Description) is { } ending
            ? accounts.Find(a => a.Id != one.BankAccount.AccountId && a.BankAccount is { } bank && RuleText.AccountEnding(bank.Name) == ending)
            : null;
}
