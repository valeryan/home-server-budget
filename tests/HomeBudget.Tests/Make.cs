using System.Globalization;
using HomeBudget.Budgeting;
using HomeBudget.Data;

namespace HomeBudget.Tests;

/// <summary>Short ways to build made-up data.</summary>
internal static class Make
{
    public const int Checking = 1, Heloc = 2, Savings = 3;

    public static DateOnly D(string date) => DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string[] Text(this IEnumerable<DateOnly> days) => [.. days.Select(day => day.ToString("yyyy-MM-dd"))];

    public static Schedule On(Repeats repeats, string first, bool lastDay = false, int? second = null) =>
        new() { Repeats = repeats, First = D(first), OnLastDay = lastDay, SecondDay = second };

    public static Account Account(int id, decimal balance, string asOf, string? budgets = null, BudgetLength length = BudgetLength.TwoWeeks) => new()
    {
        Id = id, Name = $"Account {id}", Balance = balance, BalanceDate = D(asOf),
        Use = budgets is null ? AccountUse.BalanceOnly : AccountUse.Budgeted,
        BudgetDates = budgets is null ? [] : [new BudgetDates { Start = D(budgets), Length = length }],
    };

    private static int nextId = 100;

    public static RecurringItem Item(ItemKind kind, decimal amount, Schedule schedule, int? from = null, int? to = null) => new()
    {
        Id = nextId++, Name = kind.ToString(), Kind = kind, FromAccountId = from, ToAccountId = to,
        Terms = [new RecurringTerms { From = schedule.First, Amount = amount, Schedule = schedule }],
    };

    public static Transaction Move(string date, decimal amount, int? from = null, int? to = null) =>
        new() { Date = D(date), Amount = amount, FromAccountId = from, ToAccountId = to };

    public static Transaction Settling(this Transaction transaction, RecurringItem item, string scheduled)
    {
        transaction.RecurringItemId = item.Id;
        transaction.Scheduled = D(scheduled);
        return transaction;
    }

    public static Transaction Split(this Transaction transaction, params (decimal Amount, RecurringItem? Limit)[] lines)
    {
        transaction.Lines = [.. lines.Select(line => new SplitLine { Amount = line.Amount, SpendingLimitId = line.Limit?.Id })];
        return transaction;
    }
}
