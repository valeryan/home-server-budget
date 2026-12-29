using HomeBudget.Budgeting;
using HomeBudget.Data;

namespace HomeBudget.Spending;

/// <param name="PaidOff">Null if it isn't paid off within the years looked at.</param>
/// <param name="Month">How many months from now that is.</param>
/// <param name="Left">What is owed on it now and after each month.</param>
public record DebtOutcome(Account Account, decimal Owed, DateOnly? PaidOff, int? Month, IReadOnlyList<decimal> Left);

/// <summary>Which debt gets the extra money, and the payments of the ones that are done.</summary>
public enum DebtOrder { SmallestFirst, HighestInterestFirst }

/// <summary>What a usual month does to one debt, going by the plan for the next year.</summary>
/// <param name="GoesOn">Bills and purchases, without interest.</param>
public record DebtMonthly(decimal Paid, decimal GoesOn, decimal Interest)
{
    /// <summary>What it takes to keep it from growing.</summary>
    public decimal ToHold => GoesOn + Interest;

    /// <summary>How much more is owed after each month. Below zero when it goes down.</summary>
    public decimal Grows => ToHold - Paid;
}

/// <param name="Totals">What is owed in total now and after each month, until it's gone.</param>
/// <param name="Debts">In the order they're paid off. Any that never are come last.</param>
/// <param name="Interest">All the interest until then.</param>
/// <param name="Unused">What was set aside for debt in each of those months and no debt needed. Below zero when what still goes on a debt that's done costs more than its payment.</param>
public record DebtPlan(IReadOnlyList<decimal> Totals, IReadOnlyList<DebtOutcome> Debts, decimal Interest, IReadOnlyList<decimal> Unused)
{
    /// <summary>Null if some debt never goes away.</summary>
    public DateOnly? DebtFree => Debts.Any(debt => debt.PaidOff is null) ? null : Debts.Max(debt => debt.PaidOff);
}

/// <summary>
/// Works out how every debt goes down, month by month, from what is owed, the rate, and the payments and charges
/// that are planned. It never guesses new charges: a debt without a budget only gets its payments. When a debt is done, its payment moves to the next one.
/// </summary>
public class DebtPlanner(SpendingData data, DateOnly today)
{
    private const int MostMonths = 40 * 12;

    /// <summary>What is planned to happen to one debt in a month.</summary>
    /// <param name="Charges">What goes on it. The other debt is set when it is a payment to that one.</param>
    /// <param name="Payments">What comes off it, and whether the money comes from another debt.</param>
    private record Month(List<(decimal Amount, int? OtherDebt)> Charges, List<(DateOnly Day, decimal Amount, bool FromDebt)> Payments);

    public DateOnly Today => today;

    private readonly HashSet<(int, DateOnly)> settled =
        [.. data.Transactions.Where(t => t is { RecurringItemId: not null, Scheduled: not null }).Select(t => (t.RecurringItemId!.Value, t.Scheduled!.Value))];

    private readonly List<Dictionary<int, Month>> months = [];

    /// <summary>What still has something owed on it, the most owed last.</summary>
    public IReadOnlyList<Account> Debts { get; } =
        [.. data.Accounts.Where(a => a is { IsDebt: true, IsRetired: false } && data.BalanceNow(a, today) < 0)
            .OrderBy(a => -data.BalanceNow(a, today)).ThenBy(a => a.Name)];

    private readonly Dictionary<int, decimal> lately = [];

    /// <summary>About what went on a debt each month lately, when nothing is planned for it. Only to show next to the plan.</summary>
    public decimal Lately(Account debt)
    {
        if (!lately.TryGetValue(debt.Id, out var amount)) lately[debt.Id] = amount = HasCharges(debt) ? 0 : new DebtActivity(data, debt, today).Lately;
        return amount;
    }

    public IEnumerable<RecurringItem> PaymentsTo(Account debt) =>
        data.Items.Where(item => item.Kind == ItemKind.Transfer && item.ToAccountId == debt.Id && !(item.EndsOn < today));

    public Occurrence? NextPayment(Account debt) => PaymentsTo(debt).SelectMany(item => Due(item, today, today.AddYears(1))).MinBy(due => due.Date);

    public bool HasCharges(Account debt) => ChargesOn(debt).SelectMany(item => Due(item, today, today.AddYears(1))).Any();

    /// <summary>Interest is worked out from the rate, so a bill for it would count it twice.</summary>
    private IEnumerable<RecurringItem> ChargesOn(Account debt) => data.Items.Where(item => item.FromAccountId == debt.Id
        && (debt.InterestRate is null || item.Category?.Name.Contains("Interest", StringComparison.OrdinalIgnoreCase) != true
            || item.Kind != ItemKind.Bill));

    private IEnumerable<Occurrence> Due(RecurringItem item, DateOnly start, DateOnly end) =>
        Occurrences.Of(item, data.Book.CalendarFor(item), start, end).Where(due => due.Amount > 0 && !settled.Contains((item.Id, due.Scheduled)));

    private Dictionary<int, Month> Planned(int month)
    {
        while (months.Count <= month)
        {
            var (start, end) = (today.AddMonths(months.Count), today.AddMonths(months.Count + 1).AddDays(-1));
            bool IsDebt(int? id) => Debts.Any(debt => debt.Id == id);
            months.Add(Debts.ToDictionary(debt => debt.Id, debt => new Month(
                [.. ChargesOn(debt).SelectMany(item => Due(item, start, end)).Select(due => (due.Amount, IsDebt(due.Item.ToAccountId) ? due.Item.ToAccountId : null))],
                [.. PaymentsTo(debt).SelectMany(item => Due(item, start, end)).OrderBy(due => due.Date).Select(due => (due.Date, due.Amount, IsDebt(due.Item.FromAccountId)))])));
        }
        return months[month];
    }

    /// <summary>What a usual month does to a debt now.</summary>
    public DebtMonthly Monthly(Account debt)
    {
        var year = Enumerable.Range(0, 12).Select(month => Planned(month)[debt.Id]).ToList();
        return new(decimal.Round(year.Sum(month => month.Payments.Sum(payment => payment.Amount)) / 12, 2),
            decimal.Round(year.Sum(month => month.Charges.Sum(charge => charge.Amount)) / 12, 2),
            decimal.Round(-data.BalanceNow(debt, today) * (debt.InterestRate ?? 0) / 1200, 2));
    }

    /// <summary>The monthly payment that would clear a debt in some years, with what is planned to go on it.</summary>
    public decimal PaymentFor(Account debt, int years)
    {
        var (owed, rate, count) = (-data.BalanceNow(debt, today), (double)(debt.InterestRate ?? 0) / 1200, years * 12);
        var share = rate == 0 ? 1m / count : (decimal)(rate / (1 - Math.Pow(1 + rate, -count)));
        return Math.Ceiling(Monthly(debt).GoesOn + owed * share);
    }

    public DebtPlan Plan(decimal extra = 0, DebtOrder order = DebtOrder.SmallestFirst)
    {
        var line = order == DebtOrder.SmallestFirst ? Debts : [.. Debts.OrderByDescending(debt => debt.InterestRate ?? 0)];
        var owed = Debts.ToDictionary(debt => debt.Id, debt => -data.BalanceNow(debt, today));
        var left = new Dictionary<int, decimal>(owed);
        var done = new Dictionary<int, (DateOnly Day, int Month)>();
        var each = Debts.ToDictionary(debt => debt.Id, debt => new List<decimal> { owed[debt.Id] });
        var totals = new List<decimal> { left.Values.Sum() };
        var unused = new List<decimal>();
        var interest = 0m;

        for (var month = 0; month < MostMonths && done.Count < Debts.Count; month++)
        {
            var planned = Planned(month);
            var last = planned.Values.SelectMany(one => one.Payments).Select(payment => payment.Day).DefaultIfEmpty(today.AddMonths(month + 1).AddDays(-1)).Max();
            var spare = extra;
            // As of the month's start, so the order the debts are gone through in doesn't matter.
            var finished = done.Keys.ToHashSet();

            foreach (var debt in Debts)
            {
                var (charges, payments) = planned[debt.Id];
                var goesOn = charges.Where(charge => charge.OtherDebt is not { } other || !finished.Contains(other)).Sum(charge => charge.Amount);
                var fromCash = payments.Where(payment => !payment.FromDebt).Sum(payment => payment.Amount);
                if (finished.Contains(debt.Id))
                {
                    // Its payment is free for the next debt, after paying for what still goes on this one. When that is more
                    // than the payment was, the rest has to come from what is free, or it would start to grow again.
                    spare += fromCash - goesOn;
                    continue;
                }

                var cost = left[debt.Id] * (debt.InterestRate ?? 0) / 1200;
                interest += cost;
                var rest = left[debt.Id] + cost + goesOn;
                foreach (var (day, amount, _) in payments)
                {
                    rest -= amount;
                    if (rest <= 0) done.TryAdd(debt.Id, (day, month + 1));
                }
                if (rest < 0) spare += -rest;
                left[debt.Id] = Math.Max(0, rest);
            }

            foreach (var debt in line.Where(debt => !done.ContainsKey(debt.Id)))
            {
                if (spare <= 0) break;
                var pays = Math.Min(spare, left[debt.Id]);
                spare -= pays;
                if ((left[debt.Id] -= pays) <= 0) done[debt.Id] = (last, month + 1);
            }
            unused.Add(spare);
            totals.Add(left.Values.Sum());
            foreach (var (id, still) in left) each[id].Add(still);
        }

        return new DebtPlan(totals, [.. Debts.Select(debt => done.TryGetValue(debt.Id, out var end)
                ? new DebtOutcome(debt, owed[debt.Id], end.Day, end.Month, each[debt.Id][..(end.Month + 1)]) : new DebtOutcome(debt, owed[debt.Id], null, null, each[debt.Id]))
            .OrderBy(debt => debt.PaidOff ?? DateOnly.MaxValue)], interest, unused);
    }

    /// <summary>What a plan leaves free in a month, counted from zero. Goes on after every debt is gone, from what is really planned then.</summary>
    /// <param name="extra">The same as the plan was made with.</param>
    public decimal Free(DebtPlan plan, int month, decimal extra) => month < plan.Unused.Count ? plan.Unused[month]
        : extra + Planned(month).Values.Sum(one => one.Payments.Where(payment => !payment.FromDebt).Sum(payment => payment.Amount)
            - one.Charges.Where(charge => charge.OtherDebt is null).Sum(charge => charge.Amount));
}
