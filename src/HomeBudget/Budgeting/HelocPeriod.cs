using HomeBudget.Data;

namespace HomeBudget.Budgeting;

/// <summary>What went on the HELOC during one budget, and how much of it checking has paid back.</summary>
public class HelocPeriod
{
    public HelocPeriod(IReadOnlyList<BudgetLine> bills, BudgetLine? payment, HelocPeriod? previous)
    {
        Payment = payment;
        CarriedOver = previous?.LeftForNext ?? 0m;
        ToCover = CarriedOver + bills.Sum(bill => bill.Expected);
        PaidBack = payment?.Actual ?? 0m;
        PlannedPayment = payment?.Expected ?? 0m;

        Owed = (previous?.Owed ?? DemoData.HelocOwedAtStart) + bills.Sum(bill => bill.Actual) - PaidBack;
        OwedAtEnd = (previous?.OwedAtEnd ?? DemoData.HelocOwedAtStart) + bills.Sum(bill => bill.Expected) - PlannedPayment;

        // Payments cover whatever is left from last time, then the bills in the order they're due.
        var money = PaidBack - CarriedOver;
        Bills = [.. bills.Select(bill =>
        {
            var covered = Math.Clamp(money, 0m, bill.Expected);
            money -= bill.Expected;
            return new HelocBill(bill, covered);
        })];
    }

    public IReadOnlyList<HelocBill> Bills { get; }
    public BudgetLine? Payment { get; }
    public decimal CarriedOver { get; }
    public decimal ToCover { get; }
    public decimal PaidBack { get; }
    public decimal PlannedPayment { get; }
    public decimal StillToCover => Math.Max(ToCover - PaidBack, 0m);
    public decimal LeftForNext => Math.Max(ToCover - PlannedPayment, 0m);
    public decimal Owed { get; }
    public decimal OwedAtEnd { get; }
}

public record HelocBill(BudgetLine Line, decimal Covered)
{
    public bool IsCovered => Covered >= Line.Expected;
}
