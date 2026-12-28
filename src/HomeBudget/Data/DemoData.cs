namespace HomeBudget.Data;

/// <summary>Made-up numbers and businesses, laid out the way the weekly budget sheet is.</summary>
public static class DemoData
{
    public const decimal OpeningBalance = 286.15m;
    public const decimal HelocOwedAtStart = 14_650.00m;

    private sealed record Item(
        string Name, LineKind Kind, decimal Usual, string Icon, int[] Due, Account Account = Account.Checking, bool PaysHeloc = false);

    private const LineKind Income = LineKind.Income, Bill = LineKind.Bill, Limit = LineKind.SpendingLimit;

    // Due holds the due day for each of the three budgets, or 0 when it isn't due in that one.
    private static readonly Item[] Items =
    [
        new("Paycheck", Income, 2_940.00m, "banknote", [3, 17, 31]),
        new("Phone plan share", Income, 45.00m, "users", [5, 19, 2]),
        new("Car insurance", Bill, 142.00m, "shield", [0, 22, 0]),
        new("Credit card payment", Bill, 75.00m, "credit-card", [0, 28, 0]),
        new("Dining out", Limit, 80.00m, "utensils", []),
        new("Fuel", Limit, 120.00m, "fuel", []),
        new("Game subscription", Bill, 14.99m, "gamepad-2", [0, 21, 0]),
        new("Giving", Bill, 200.00m, "heart-handshake", [6, 20, 3]),
        new("Groceries", Limit, 420.00m, "shopping-cart", []),
        new("HELOC payment", Limit, 1_200.00m, "landmark", [], PaysHeloc: true),
        new("HOA", Bill, 95.00m, "house", [0, 0, 1]),
        new("Internet", Bill, 70.00m, "wifi", [0, 29, 0]),
        new("Kid allowance", Limit, 40.00m, "piggy-bank", []),
        new("Parent allowance", Limit, 100.00m, "wallet", []),
        new("Pet supplies", Limit, 45.00m, "paw-print", []),
        new("Phone", Bill, 130.00m, "phone", [0, 20, 0]),
        new("Streaming", Bill, 15.49m, "tv", [0, 19, 0]),
        new("Student loan", Bill, 110.00m, "graduation-cap", [0, 30, 0]),
        new("Car payment", Bill, 298.00m, "car", [0, 29, 0], Account.Heloc),
        new("Home insurance", Bill, 164.00m, "shield", [0, 0, 6], Account.Heloc),
        new("House payment", Bill, 1_180.00m, "house", [0, 18, 0], Account.Heloc),
        new("Interest", Bill, 61.20m, "percent", [0, 24, 0], Account.Heloc),
        new("Utilities", Bill, 205.00m, "zap", [8, 23, 7], Account.Heloc),
    ];

    public static async Task SeedAsync(BudgetDb db)
    {
        DateOnly[] starts = [new(2026, 12, 3), new(2026, 12, 17), new(2026, 12, 31)];
        var budgets = starts.Select((start, index) => new Budget
        {
            Start = start,
            End = start.AddDays(13),
            Lines = [.. Items.Where(item => item.Due.Length == 0 || item.Due[index] > 0).Select(item => new BudgetLine
            {
                Name = item.Name,
                Kind = item.Kind,
                Account = item.Account,
                Usual = item.Usual,
                Planned = item.Usual,
                Icon = item.Icon,
                PaysHeloc = item.PaysHeloc,
                Due = item.Due.Length == 0 ? null : DayIn(start, item.Due[index]),
            })],
        }).ToArray();

        var (before, now) = (budgets[0], budgets[1]);

        foreach (var line in before.Lines)
        {
            // A big HELOC payment, so nothing is left over to cover.
            if (line.PaysHeloc) line.Planned = 1_980.00m;
            line.Transactions.Add(Transaction(line, line.Due ?? before.Start.AddDays(5), Shop(line.Name), line.Planned));
        }

        BudgetLine Line(string name) => now.Lines.Single(line => line.Name == name);
        void Spent(string name, params (int Day, string Description, decimal Amount)[] purchases) =>
            Line(name).Transactions.AddRange(purchases.Select(p =>
                Transaction(Line(name), new DateOnly(2026, 12, p.Day), p.Description, p.Amount)));

        Line("Pet supplies").Planned = 75.00m;
        now.Lines.Add(new BudgetLine
        {
            Name = "Holiday gifts", Kind = Limit, Planned = 150.00m, Icon = "gift",
        });

        Spent("Paycheck", (17, "Riverbend Supply payroll", 2_940.00m));
        Spent("Phone plan share", (19, "Transfer from family", 45.00m));
        Spent("Car insurance", (22, "Fieldstone Mutual", 142.00m));
        Spent("Dining out", (19, "Tin Roof Tacos", 38.60m), (24, "Corner Slice Pizza", 52.65m));
        Spent("Fuel", (18, "Pump & Go 118", 40.12m), (23, "Pump & Go 118", 38.28m));
        Spent("Game subscription", (21, "Arcadia Pass", 14.99m));
        Spent("Giving", (20, "Community fund", 200.00m));
        Spent("Groceries", (18, "Greenleaf Market", 128.44m), (21, "Greenleaf Market", 36.07m),
            (22, "Dollar Barn", 21.36m), (24, "Greenleaf Market", 115.35m));
        Spent("HELOC payment", (18, "Transfer to HELOC", 1_000.00m));
        Spent("Holiday gifts", (18, "Pine & Paper", 64.20m), (20, "Toy Harbor", 74.57m));
        Spent("Kid allowance", (20, "Bubble tea stand", 7.50m), (22, "Thimble Books", 15.00m));
        Spent("Parent allowance", (22, "Ridge Hardware", 28.49m));
        Spent("Pet supplies", (21, "Whisker & Paw", 61.18m));
        Spent("Phone", (20, "Skyline Wireless", 130.00m));
        Spent("Streaming", (19, "Flickerbox", 17.99m));
        Spent("House payment", (18, "Harbor Home Loans", 1_180.00m));
        Spent("Interest", (24, "HELOC interest", 61.20m));

        db.Budgets.AddRange(budgets);
        await db.SaveChangesAsync();

        db.Transactions.AddRange(
            ToReview(23, "CITYWIDE UTILITIES AUTOPAY", 212.36m, Line("Utilities"), "Due the same day, for $7.36 more", Account.Heloc),
            ToReview(26, "GREENLEAF MARKET #0412", 64.18m, Line("Groceries"), "Greenleaf Market has been groceries 3 times"),
            ToReview(26, "TRANSFER TO SAVINGS", 60.00m, Line("Parent allowance"), "Moving money to savings can count as allowance"),
            ToReview(27, "NORTHSTAR CARD SVC PMT", 75.00m, Line("Credit card payment"), "Same amount, one day before it's due"),
            ToReview(27, "PUMP & GO 118 PAY AT PUMP", 36.90m, Line("Fuel"), "Pump & Go has been fuel twice"),
            ToReview(27, "SQ *HARBOR CRAFT CO", 23.75m, null, "First time here"));
        await db.SaveChangesAsync();
    }

    private static BankTransaction ToReview(
        int day, string description, decimal amount, BudgetLine? suggestion, string reason, Account account = Account.Checking) => new()
    {
        Date = new DateOnly(2026, 12, day),
        Description = description,
        Amount = amount,
        Account = account,
        SuggestedLineId = suggestion?.Id,
        Reason = reason,
        NeededReview = true,
    };

    private static BankTransaction Transaction(BudgetLine line, DateOnly date, string description, decimal amount) => new()
    {
        Date = date,
        Description = description,
        Amount = amount,
        Account = line.Account,
        IsMoneyIn = line.Kind == Income,
    };

    private static string Shop(string line) => line switch
    {
        "Paycheck" => "Riverbend Supply payroll",
        "Groceries" => "Greenleaf Market",
        "Fuel" => "Pump & Go 118",
        "HELOC payment" => "Transfer to HELOC",
        "Parent allowance" => "Transfer to savings",
        "Utilities" => "Citywide Utilities",
        _ => line,
    };

    private static DateOnly DayIn(DateOnly start, int day) =>
        Enumerable.Range(0, 14).Select(start.AddDays).First(date => date.Day == day);
}
