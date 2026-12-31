using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Suggestions;

namespace HomeBudget.Spending;

/// <param name="Special">The biggest bill in it that doesn't come in most budgets, such as a yearly one.</param>
public record ComingBudget(Budget Budget, BudgetLine? Special)
{
    public decimal Left => Budget.ExpectedLeft;
}

/// <summary>Where an account's coming budgets end up if everything goes as planned.</summary>
public static class ComingBudgets
{
    /// <summary>Comes less often than every month, so most budgets don't have it. Only the schedule decides, never the kind of item.</summary>
    private static bool IsRare(Repeats repeats) => repeats is Repeats.EveryThreeMonths or Repeats.EverySixMonths or Repeats.Yearly;

    /// <summary>The budget a day is in, or the first one, and those after it.</summary>
    public static IReadOnlyList<ComingBudget> Of(SpendingData data, Account account, DateOnly today, int count)
    {
        if (account.FirstBudgetStart is not { } first || data.Book.CalendarOf(account.Id) is not { } calendar) return [];
        var budgets = new List<ComingBudget>();
        for (var period = calendar.Containing(today < first ? first : today)!.Value; budgets.Count < count; period = calendar.After(period))
        {
            var budget = data.Book.On(account.Id, period.Start)!;
            budgets.Add(new(budget, budget.Lines.Where(line => line.Item.FromAccountId == account.Id && line.Planned > 0
                && IsRare(line.Item.TermsOn(line.Scheduled).Schedule.Repeats)).MaxBy(line => line.Planned)));
        }
        return budgets;
    }

    /// <summary>What the plan leaves in a month, over the coming year.</summary>
    public static decimal LeftOver(SpendingData data, Account account, DateOnly today)
    {
        var budgets = Of(data, account, today, 27);
        if (budgets.Count < 2) return 0;
        var days = budgets[^1].Budget.Period.End.DayNumber - budgets[0].Budget.Period.End.DayNumber;
        return decimal.Round((budgets[^1].Left - budgets[0].Left) / days * 365 / 12, 2);
    }

    private const int DaysToLookAt = 90;

    /// <summary>
    /// What really left an account lately, for as many days as one budget has, and the debts it paid that no plan mentions.
    /// Null without a month of history.
    /// </summary>
    public static (decimal Out, IReadOnlyList<(Account Debt, decimal Amount)> NotPlanned)? Lately(SpendingData data, Account account, DateOnly today, int days)
    {
        var bank = data.Bank.Where(b => b is { IsPending: false, IsMoneyIn: false } && b.BankAccount.AccountId == account.Id && b.Date > today.AddDays(-DaysToLookAt) && b.Date <= today).ToHashSet();
        if (bank.Count == 0) return null;
        var known = today.DayNumber - bank.Min(b => b.Date).DayNumber + 1;
        if (known < 30) return null;
        decimal PerBudget(IEnumerable<BankTransaction> some) => decimal.Round(-some.Sum(b => b.Amount) / known * days, 2);
        var planned = data.Items.Where(item => item.IsPayment && !(item.EndsOn < today)).Select(item => item.ToAccountId).ToHashSet();
        return (PerBudget(bank), [.. Patterns.Find(data).Where(pattern => pattern is { IsMoneyIn: false, Other: { IsDebt: true, IsRetired: false } } && pattern.Account == account && !planned.Contains(pattern.Other.Id))
            .GroupBy(pattern => pattern.Other!).Select(group => (group.Key, PerBudget(group.SelectMany(pattern => pattern.Seen).Where(bank.Contains))))
            .Where(debt => debt.Item2 > 0).OrderByDescending(debt => debt.Item2)]);
    }

    /// <summary>The next time each bill or transfer that comes less often than every month is due, soonest first.</summary>
    public static IReadOnlyList<Occurrence> Rare(SpendingData data, DateOnly today) =>
        [.. data.Items.Where(item => item.Kind is ItemKind.Bill or ItemKind.Transfer && item.TermsOn(today).Schedule.Repeats is var repeats && (IsRare(repeats) || repeats == Repeats.Service))
            .Select(item => Occurrences.Of(item, null, today, today.AddYears(1)).FirstOrDefault(due => due.Amount > 0 && !data.IsSettled(item, due.Scheduled)))
            .OfType<Occurrence>().OrderBy(due => due.Date)];
}
