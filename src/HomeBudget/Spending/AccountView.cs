using HomeBudget.Budgeting;
using HomeBudget.Data;

namespace HomeBudget.Spending;

public enum LineState
{
    /// <summary>Due, and nobody has recorded it.</summary>
    ToRecord,

    /// <summary>The bank sent it and nothing explains it, or it was recorded and the bank never sent it.</summary>
    NeedsReview,

    /// <summary>Someone entered it, and the bank hasn't sent it yet.</summary>
    Recorded,

    /// <summary>The bank is still working on it.</summary>
    Pending,

    Matched,
}

/// <summary>One line of the Spending page.</summary>
/// <param name="Date">The day it's listed under. Something past due is listed today.</param>
/// <param name="Effect">What it did to the account. Null if it hasn't happened.</param>
/// <param name="Line">The recurring item it's for.</param>
public record LedgerLine(
    DateOnly Date, LineState State, string Name, string Detail, string? Category, string? Note, decimal? Effect,
    Occurrence? Due = null, BudgetLine? Line = null, Transaction? Transaction = null, BankTransaction? Bank = null)
{
    public IEnumerable<Receipt> Receipts => Transaction?.Receipts ?? Bank?.Receipts ?? [];

    public bool Has(string text) => new[] { Name, Detail, Category, Note, Bank?.Description, Bank?.Payee, Transaction?.Payee?.Name }
        .Concat(Transaction?.BankTransactions.Select(bank => bank.Description) ?? [])
        .Concat(Transaction?.Lines.SelectMany(line => new[] { line.Name, line.Category?.Name, line.SpendingFund?.Name }) ?? [])
        .Any(part => part?.Contains(text, StringComparison.CurrentCultureIgnoreCase) == true);
}

/// <param name="SetAside">Money that came in for it. It's part of what is planned.</param>
public record CategoryTotal(string Name, decimal Planned, decimal Spent, decimal SetAside);

/// <summary>What one entry did for a fund or category.</summary>
/// <param name="IsSetAside">It put money in, rather than using it.</param>
public record Part(Transaction Transaction, decimal Amount, bool IsSetAside);

/// <summary>One account's budget as the Spending page shows it, worked out from the same math as everything else.</summary>
public class AccountView
{
    private readonly SpendingData data;
    private readonly List<Transaction> moved;
    private readonly List<BankTransaction> unsorted;

    /// <summary>What moved on these days but counts in another budget.</summary>
    private readonly List<Transaction> away;

    public Account Account { get; }
    public DateOnly Today { get; }
    public Budget Budget { get; }
    public BudgetPeriod Period => Budget.Period;

    /// <summary>Oldest first.</summary>
    public IReadOnlyList<LedgerLine> Lines { get; }

    /// <summary>What moved on these days but counts in another budget. In no total here.</summary>
    public IReadOnlyList<(LedgerLine Line, BudgetPeriod In)> CountedElsewhere { get; }

    public bool IsNow => Period.Contains(Today);
    public bool IsPast => Period.End < Today;

    private AccountView(SpendingData data, Account account, Budget budget, DateOnly today)
    {
        (this.data, Account, Budget, Today) = (data, account, budget, today);
        moved = [.. data.Transactions.Where(t => Period.Contains(t.BudgetDay) && t.EffectOn(account.Id) != 0)];
        away = [.. data.Transactions.Where(t => Period.Contains(t.Date) && !Period.Contains(t.BudgetDay) && t.EffectOn(account.Id) != 0)];
        unsorted = [.. data.Bank.Where(b => b.BankAccount.AccountId == account.Id && b.TransactionId is null && b.Amount != 0
            && Period.Contains(b.Date) && data.RecordedAs(b) is null)];
        Lines = [.. moved.Select(ForTransaction).Concat(unsorted.Select(ForBank)).Concat(ToRecord().Select(ForDue))
            .OrderBy(line => line.Date).ThenBy(line => line.State == LineState.ToRecord).ThenBy(line => line.State == LineState.ToRecord ? line.Due!.Date : line.Date).ThenBy(line => line.Transaction?.Id).ThenBy(line => line.Name)];
        var calendar = data.Book.CalendarOf(account.Id)!;
        CountedElsewhere = [.. away.Select(t => (ForTransaction(t) with { Date = t.Date }, calendar.Containing(t.BudgetDay))).Where(one => one.Item2 is not null).Select(one => (one.Item1, one.Item2!.Value))];
    }

    /// <summary>The day something is listed under. What came from another budget is on the day it was put here.</summary>
    private DateOnly DayOf(Transaction t) => Period.Contains(t.Date) ? t.Date : t.BudgetDay;

    /// <summary>
    /// Income that came a few days early and landed in the budget before the one it was due in, when nobody has said yet
    /// which one it counts in. Shown in both, until the later one is over.
    /// </summary>
    public IReadOnlyList<(Transaction Income, BudgetPeriod Landed, BudgetPeriod DueIn)> Early
    {
        get
        {
            var calendar = data.Book.CalendarOf(Account.Id)!;
            return [.. from t in data.Transactions
                where t is { CountsOn: null, RecurringItem.Kind: ItemKind.Income, Scheduled: not null } && t.ToAccountId == Account.Id && Today.DayNumber - t.Date.DayNumber < 70
                let due = Occurrences.At(t.RecurringItem!, calendar, t.Scheduled!.Value)
                where due is not null
                let dueIn = calendar.CameEarlyFor(t.Date, due.Date)
                where dueIn is not null && dueIn.Value.End >= Today && (Period == dueIn || Period.Contains(t.Date))
                orderby t.Date
                select (t, calendar.Containing(t.Date)!.Value, dueIn.Value)];
        }
    }

    /// <summary>The budget a day falls in, or the first one. Null if the account has no budgets.</summary>
    public static AccountView? On(SpendingData data, Account account, DateOnly day, DateOnly today)
    {
        if (account.FirstBudgetStart is not { } first) return null;
        return data.Book.On(account.Id, day < first ? first : day) is { } budget ? new AccountView(data, account, budget, today) : null;
    }

    public BudgetPeriod? Before => data.Book.CalendarOf(Account.Id)!.Before(Period);
    public BudgetPeriod After => data.Book.CalendarOf(Account.Id)!.After(Period);

    // The ledger

    private LedgerLine ForTransaction(Transaction t)
    {
        var occurrence = t is { RecurringItem: { } settled, Scheduled: { } scheduled }
            ? Occurrences.At(settled, data.Book.CalendarFor(settled), scheduled) : null;
        var line = t.RecurringItemId is null ? null : LineFor(t.RecurringItemId.Value, t.Scheduled);
        var funds = t.Lines.Select(l => l.SpendingFund?.Name).OfType<string>().Distinct().ToList();
        var other = Account.Id == t.FromAccountId ? t.ToAccount : t.FromAccount;
        var isOverdue = SpendingData.IsOverdue(t, Account);

        var detail = isOverdue ? "The bank hasn't sent this"
            : t.RecurringItem is { } item ? t.IsTransfer ? Direction(t.FromAccountId, other) : occurrence?.Visit ?? t.Payee?.Name ?? Show.Schedule(item.TermsOn(t.Scheduled ?? t.Date).Schedule)
            : t.Lines.Count > 1 ? $"Split: {string.Join(", ", t.Lines.Select(l => l.SpendingFund?.Name ?? l.Category?.Name).OfType<string>().Distinct())}"
            : funds.Count > 0 ? $"{(t.Lines.Exists(l => t.SetsAside(l, Account.Id)) ? "Added to" : t.IsRefund ? "Given back to" : "Counts toward")} {funds[0]}"
            : t.ToAccountId == Account.Id && t.Lines.Find(l => l.TowardCategory is not null) is { } aside ? $"Set aside for {aside.TowardCategory!.Name}"
            : t.IsPayment ? "Pays down what you owe"
            : t.IsTransfer ? "Between your accounts"
            : t.IsRefund ? "Refund" : t.FromAccountId is null ? ""
            : Budget.SetAside.FirstOrDefault(one => t.Lines.Exists(l => l.CategoryId == one.Category.Id)) is { } used ? $"Counts toward {used.Category.Name}"
            : "Not in the budget";
        var name = t.RecurringItem?.Name
            ?? (t.IsTransfer ? $"{(t.IsPayment ? "Payment" : "Transfer")} {char.ToLower(Direction(t.FromAccountId, other)[0])}{Direction(t.FromAccountId, other)[1..]}" : t.Payee?.Name)
            ?? t.BankTransactions.FirstOrDefault()?.Description ?? t.Lines.FirstOrDefault()?.Category?.Name ?? "No payee";
        if (!isOverdue && t.RecurringItem is { FromAccount: { } planned } && t.FromAccountId == Account.Id && planned != Account) detail = $"Planned from {planned.Name}";
        if (Period.Contains(t.BudgetDay) && !Period.Contains(t.Date)) detail = $"{(detail == "" ? "" : $"{detail}. ")}{(t.EffectOn(Account.Id) > 0 ? "Came" : "Paid")} {Show.Day(t.Date)}";
        var category = t.Lines.Count > 1 ? "Split" : t.Lines.FirstOrDefault()?.Category?.Name ?? (t.IsPayment ? "Payment" : t.IsTransfer ? "Transfer" : null);

        return new LedgerLine(DayOf(t), isOverdue ? LineState.NeedsReview : t.InBank(Account.Id) is not null ? LineState.Matched : LineState.Recorded,
            name, detail, category, t.Notes ?? occurrence?.Note, t.EffectOn(Account.Id), occurrence, line, t);
    }

    private static LedgerLine ForBank(BankTransaction bank) => new(
        bank.Date, bank.IsPending ? LineState.Pending : LineState.NeedsReview, bank.IsPending ? bank.Who ?? bank.Description : bank.Description,
        bank.IsPending ? "The bank hasn't finished this one" : "New from the bank", null, null, bank.Amount, Bank: bank);

    private IEnumerable<BudgetLine> ToRecord() =>
        Budget.Lines.Concat(Budget.Late).Where(line => line.Item.Kind != ItemKind.SpendingFund && line.Actual is null && line.Planned > 0);

    private LedgerLine ForDue(BudgetLine line)
    {
        var item = line.Item;
        var date = !IsNow || line.Date > Today ? line.Date : Today;
        if (date < Period.Start) date = Period.Start;
        var detail = item.Kind == ItemKind.Transfer
            ? Direction(item.FromAccountId, item.FromAccountId == Account.Id ? item.ToAccount : item.FromAccount)
            : line.Visit ?? item.Payee?.Name ?? Show.Schedule(item.TermsOn(line.Scheduled).Schedule);
        return new LedgerLine(date, LineState.ToRecord, item.Name, detail, item.Category?.Name ?? (item.IsPayment ? "Payment" : item.Kind == ItemKind.Transfer ? "Transfer" : null),
            line.Note, null, new Occurrence(item, line.Scheduled, line.Date, line.Planned, line.Note) { Visit = line.Visit }, line);
    }

    private string Direction(int? from, Account? other) => from == Account.Id ? $"To {other?.Name}" : $"From {other?.Name}";

    public BudgetLine? LineFor(int itemId, DateOnly? scheduled) =>
        Budget.Lines.Concat(Budget.Late).FirstOrDefault(line => line.Item.Id == itemId && (scheduled is null || line.Scheduled == scheduled));

    /// <summary>The receipts of what settled an item. A fund has many entries, so its receipts are with those.</summary>
    public IEnumerable<Receipt> ReceiptsFor(BudgetLine line) => line.Item.Kind == ItemKind.SpendingFund ? []
        : data.Transactions.Where(t => t.RecurringItemId == line.Item.Id && t.Scheduled == line.Scheduled).SelectMany(t => t.Receipts);

    /// <summary>What the account has at the end of a day. For a day still to come, what it should have if everything due happens.</summary>
    public decimal BalanceAfter(DateOnly day)
    {
        // Spending funds have no day of their own, so what is left of them comes off at the end.
        if (day >= Period.End) return Budget.ExpectedLeft;
        var balance = Moved(day);
        if (Budget.IsOver || day <= Today) return balance;
        return balance + Lines.Where(line => line.State == LineState.ToRecord && line.Date <= day)
            .Sum(line => line.Line!.Item.ToAccountId == Account.Id ? line.Line.Remaining : -line.Line.Remaining);
    }

    /// <summary>The starting balance and everything that has really moved by the end of a day.</summary>
    private decimal Moved(DateOnly day) => Budget.StartingBalance
        + moved.Where(t => DayOf(t) <= day).Sum(t => BudgetBook.Cash(t, Account))
        + unsorted.Where(b => b.Date <= day).Sum(b => b.Amount);

    /// <summary>What the account has now, if this is the budget for today.</summary>
    public decimal BalanceNow => Moved(Today) + away.Where(t => t.Date <= Today && t.BudgetDay > Period.End).Sum(t => BudgetBook.Cash(t, Account));

    // Totals

    private decimal Effects(Func<Transaction, bool> which) => moved.Where(which).Sum(t => t.EffectOn(Account.Id));

    /// <summary>Everything that came in, whatever it was for.</summary>
    public decimal Income => Effects(t => t.EffectOn(Account.Id) > 0 && !t.IsRefund) + unsorted.Where(b => b.IsMoneyIn).Sum(b => b.Amount);
    public decimal Expenses => -Effects(t => t.EffectOn(Account.Id) < 0 || t.IsRefund) - unsorted.Where(b => !b.IsMoneyIn).Sum(b => b.Amount);

    /// <summary>The part of <see cref="Income"/> that was set aside for a fund or an expense category, so it isn't ordinary income.</summary>
    public decimal SetAside => moved.SelectMany(t => t.Lines.Where(line => t.SetsAside(line, Account.Id))).Sum(line => line.Amount);

    /// <summary>What was bought or paid for. Moving money between accounts isn't spending, unless it counts toward a fund.</summary>
    private IEnumerable<Transaction> Spending => moved.Where(t => t.EffectOn(Account.Id) < 0 ? !t.IsTransfer || CountsHere(t) : t.IsRefund);

    /// <summary>Whether a transfer out counts as spending here. One that adds to a fund on the other account doesn't.</summary>
    private bool CountsHere(Transaction t) => t.Lines.Exists(line => line.TowardCategoryId is null && (line.SpendingFund is null || line.SpendingFund.FromAccountId == Account.Id));

    private decimal SpentBy(DateOnly day) => -Spending.Where(t => DayOf(t) <= day).Sum(t => t.EffectOn(Account.Id))
        - unsorted.Where(b => !b.IsMoneyIn && b.Date <= day).Sum(b => b.Amount);

    public decimal Spent => SpentBy(Period.End);
    public decimal PlannedSpending => ForCategories + Budget.Lines.Where(line => line.Item.Kind is ItemKind.Bill or ItemKind.SpendingFund).Sum(line => line.Planned);

    /// <summary>Set aside for categories without a fund, which is a plan to spend it.</summary>
    private decimal ForCategories => Budget.SetAside.Sum(aside => aside.Added);

    /// <summary>What went from here into a debt. One that counts toward a fund is in <see cref="Spent"/> already.</summary>
    public decimal DebtPayments => -Effects(t => t.IsPayment && t.FromAccountId == Account.Id && !CountsHere(t));
    public decimal PlannedDebtPayments => Budget.Lines.Where(line => line.Item.IsPayment && line.Item.FromAccountId == Account.Id).Sum(line => line.Planned);
    public bool HasDebtPayments => DebtPayments > 0 || PlannedDebtPayments > 0;

    /// <summary>Bills, payments and transfers that still have to leave this account.</summary>
    public decimal StillToPay => Lines.Where(line => line.State == LineState.ToRecord && line.Line!.Item.FromAccountId == Account.Id).Sum(line => line.Line!.Remaining);

    public decimal LeftToSpend => Budget.IsOver ? 0 : Funds.Sum(line => line.Remaining) + Budget.SetAside.Sum(aside => aside.Remaining);

    /// <summary>What <see cref="Spent"/> went to, biggest first. The category is null for what nobody has sorted yet, which comes last.</summary>
    public IReadOnlyList<(string? Category, decimal Amount)> WhereItWent
    {
        get
        {
            var sorted = Spending.SelectMany(t => t.Lines.Count == 0
                    ? [(Name: "No category", Amount: -t.EffectOn(Account.Id))]
                    : t.Lines.Select(line => (Name: line.Category?.Name ?? line.SpendingFund?.Category?.Name ?? "No category", Amount: -Math.Sign(t.EffectOn(Account.Id)) * line.Amount)))
                .GroupBy(part => part.Name).Select(group => ((string?)group.Key, group.Sum(part => part.Amount)))
                .Where(total => total.Item2 != 0).OrderByDescending(total => total.Item2);
            var rest = -unsorted.Where(b => !b.IsMoneyIn).Sum(b => b.Amount);
            return [.. sorted, .. rest > 0 ? [(null, rest)] : Array.Empty<(string?, decimal)>()];
        }
    }

    public decimal PlannedIncome => Budget.Lines.Where(line => line.Item.ToAccountId == Account.Id).Sum(line => line.Planned);
    public decimal PlannedExpenses => ForCategories + Budget.Lines.Where(line => line.Item.FromAccountId == Account.Id).Sum(line => line.Planned);
    public int LeftToRecord => Lines.Count(line => line.State == LineState.ToRecord);

    public IEnumerable<BudgetLine> Funds => Budget.Lines.Where(line => line.Item.Kind == ItemKind.SpendingFund);

    /// <summary>What went into and out of a fund, newest first.</summary>
    public IReadOnlyList<Part> PartsOf(RecurringItem fund) => PartsWhere(line => (line.SpendingFund ?? Covering(line.TowardCategoryId)) == fund);

    /// <summary>What was set aside for and spent on a category, by the name it has in <see cref="Categories"/>. Newest first.</summary>
    public IReadOnlyList<Part> PartsOf(string category) => PartsWhere(line => Heading(line) == category);

    private List<Part> PartsWhere(Func<SplitLine, bool> which) =>
        [.. from t in moved
            from isAside in new[] { true, false }
            let lines = t.Lines.Where(line => which(line) && t.SetsAside(line, Account.Id) == isAside && (isAside || line.TowardCategoryId is null)).ToList()
            where lines.Count > 0
            orderby t.Date descending
            select new Part(t, (isAside ? 1 : -Math.Sign(t.EffectOn(Account.Id))) * lines.Sum(line => line.Amount), isAside)];

    private RecurringItem? Covering(int? category) => category is { } id ? data.Book.FundFor(Account.Id, Period, id) : null;

    /// <summary>Where a line is listed under categories. Null for ordinary income.</summary>
    private string? Heading(SplitLine line) => (line.SpendingFund ?? Covering(line.TowardCategoryId)) is { Category: { } main } fund ? Heading(fund, main)
        : line.TowardCategory?.Name ?? (line.Category is { IsIncome: false } category ? category.Name : null);

    private static string Heading(RecurringItem item, Category category) => item is { MoreCategories.Count: > 0 } ? item.Name : category.Name;

    /// <summary>
    /// Planned and spent for each category, biggest plan first. A fund for several categories has one plan for all of
    /// them, so it's listed under its own name.
    /// </summary>
    public IReadOnlyList<CategoryTotal> Categories
    {
        get
        {
            var planned = Budget.Lines.Where(line => line.Item is { Kind: ItemKind.Bill or ItemKind.SpendingFund, Category: not null })
                .Select(line => (Name: Heading(line.Item, line.Item.Category!), Amount: line.Planned))
                .Concat(Budget.SetAside.Select(aside => (aside.Category.Name, Amount: aside.Added)))
                .GroupBy(plan => plan.Name).ToDictionary(group => group.Key, group => group.Sum(plan => plan.Amount));
            var used = moved.Where(t => !t.IsTransfer || t.ToAccountId == Account.Id || CountsHere(t))
                .SelectMany(t => t.Lines.Select(line => (Name: Heading(line), IsSetAside: t.SetsAside(line, Account.Id), Amount: line.Amount * -Math.Sign(t.EffectOn(Account.Id)))))
                .Where(use => use.Name is not null).ToLookup(use => use.IsSetAside);
            var spent = used[false].GroupBy(use => use.Name!).ToDictionary(group => group.Key, group => group.Sum(use => use.Amount));
            var aside = used[true].GroupBy(use => use.Name!).ToDictionary(group => group.Key, group => -group.Sum(use => use.Amount));
            return [.. planned.Keys.Union(spent.Keys).Select(name => new CategoryTotal(name, planned.GetValueOrDefault(name), spent.GetValueOrDefault(name), aside.GetValueOrDefault(name)))
                .OrderByDescending(total => total.Planned).ThenByDescending(total => total.Spent)];
        }
    }

    // Charts

    /// <summary>Spent and planned in total at the end of each day, starting from zero. Moving money between accounts isn't spending.</summary>
    public (IReadOnlyList<decimal> Spent, IReadOnlyList<decimal> Planned) Pace
    {
        get
        {
            var days = Period.End.DayNumber - Period.Start.DayNumber + 1;
            var bills = Budget.Lines.Where(line => line.Item.Kind == ItemKind.Bill).ToList();
            var funds = Funds.Sum(line => line.Planned) + ForCategories;
            var spent = new List<decimal> { 0 };
            var planned = new List<decimal> { 0 };
            for (var i = 0; i < days; i++)
            {
                var day = Period.Start.AddDays(i);
                if (day <= Today) spent.Add(SpentBy(day));
                planned.Add(bills.Where(line => line.Date <= day).Sum(line => line.Planned) + funds * (i + 1) / days);
            }
            return (spent, planned);
        }
    }

    /// <summary>What the account would have at the end if everything had gone as planned.</summary>
    public decimal PlannedLeft => Budget.StartingBalance + PlannedIncome + ForCategories + Funds.Sum(line => line.Added) - PlannedExpenses;

    /// <summary>
    /// The balance at the end of each day, starting with what the budget began with: as it was, as it should go from
    /// here, and as planned. What is left of the spending funds is spread over the days left.
    /// </summary>
    public (IReadOnlyList<decimal> Was, IReadOnlyList<decimal> Ahead, IReadOnlyList<decimal> Planned) Balances
    {
        get
        {
            var days = Period.End.DayNumber - Period.Start.DayNumber + 1;
            // The last day isn't over while something can still happen on it.
            var known = IsPast ? days : Math.Clamp(Today.DayNumber - Period.Start.DayNumber + 1, 0, days - 1);
            var plans = Budget.Lines.Where(line => line.Item.Kind != ItemKind.SpendingFund).ToList();
            // What was moved in for a fund came with its own money, so the plan is no lower for it.
            var funds = Funds.Sum(line => line.Planned - line.Added);
            var was = new List<decimal> { Budget.StartingBalance };
            var ahead = new List<decimal>();
            var planned = new List<decimal> { Budget.StartingBalance };
            for (var i = 1; i <= days; i++)
            {
                var day = Period.Start.AddDays(i - 1);
                if (i <= known) was.Add(BalanceAfter(day));
                else ahead.Add(BalanceAfter(day) - (i < days ? LeftToSpend * (i - known) / (days - known) : 0));
                planned.Add(Budget.StartingBalance - funds * i / days
                    + plans.Where(line => line.Date <= day).Sum(line => line.Item.ToAccountId == Account.Id ? line.Planned : -line.Planned));
            }
            return (was, ahead, planned);
        }
    }

    /// <summary>What came in and went out in the last budgets and the one a day is in, oldest first.</summary>
    public static IReadOnlyList<AccountView> Last(int budgets, SpendingData data, Account account, DateOnly today)
    {
        var views = new List<AccountView>();
        if (data.Book.CalendarOf(account.Id) is not { } calendar) return views;
        for (var period = calendar.Containing(today); period is { } p && views.Count < budgets; period = calendar.Before(p))
            views.Add(On(data, account, p.Start, today)!);
        views.Reverse();
        return views;
    }

    /// <summary>What was owed at the start of each of the last budgets and this one, then what will be at the end.</summary>
    public IReadOnlyList<(DateOnly Day, decimal Owed)> Owed(int budgets)
    {
        var points = new List<(DateOnly, decimal)> { (Period.End, -Budget.ExpectedLeft) };
        for (BudgetPeriod? period = Period; period is { } p && points.Count <= budgets + 1; period = data.Book.CalendarOf(Account.Id)!.Before(p))
            points.Add((p.Start.AddDays(-1), -data.Book.On(Account.Id, p.Start)!.StartingBalance));
        points.Reverse();
        return points;
    }
}
