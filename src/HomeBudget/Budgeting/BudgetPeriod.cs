using HomeBudget.Data;

namespace HomeBudget.Budgeting;

/// <summary>One budget with its sums worked out. Each starts from what the one before should leave.</summary>
public class BudgetPeriod
{
    public BudgetPeriod(Budget budget, BudgetPeriod? previous, DateOnly today)
    {
        Id = budget.Id;
        Start = budget.Start;
        End = budget.End;
        Previous = previous?.Start;
        HasEnded = budget.End < today;
        HasStarted = budget.Start <= today;

        // The sheet lists everything A to Z, with one-off items at the bottom.
        var lines = budget.Lines.OrderBy(line => line.Usual is null).ThenBy(line => line.Name).ToList();
        Income = [.. lines.Where(line => line.Kind == LineKind.Income)];
        Expenses = [.. lines.Where(line => line.Kind != LineKind.Income && line.Account == Account.Checking)];

        PreviousBalance = previous?.ExpectedLeft ?? DemoData.OpeningBalance;
        Planned = new Totals(PreviousBalance + Income.Sum(line => line.Planned), Expenses.Sum(line => line.Planned));
        Actual = new Totals(PreviousBalance + Income.Sum(line => line.Actual), Expenses.Sum(line => line.Actual));
        ExpectedLeft = HasEnded
            ? Actual.Left
            : PreviousBalance + Income.Sum(line => line.Expected) - Expenses.Sum(line => line.Expected);

        Heloc = new HelocPeriod(
            [.. lines.Where(line => line.Account == Account.Heloc).OrderBy(line => line.Due)],
            Expenses.SingleOrDefault(line => line.PaysHeloc),
            previous?.Heloc);
    }

    public int Id { get; }
    public DateOnly Start { get; }
    public DateOnly End { get; }
    public DateOnly? Previous { get; }
    public DateOnly? Next { get; set; }
    public bool HasEnded { get; }
    public bool HasStarted { get; }

    public IReadOnlyList<BudgetLine> Income { get; }
    public IReadOnlyList<BudgetLine> Expenses { get; }
    public decimal PreviousBalance { get; }
    public Totals Planned { get; }
    public Totals Actual { get; }

    /// <summary>What checking should have at the end if everything still to come goes to plan.</summary>
    public decimal ExpectedLeft { get; }

    public HelocPeriod Heloc { get; }

    public record Totals(decimal In, decimal Out)
    {
        public decimal Left => In - Out;
    }
}
