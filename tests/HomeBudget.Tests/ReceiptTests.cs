using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Receipts;
using HomeBudget.Setup;
using HomeBudget.Spending;
using HomeBudget.Suggestions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using static HomeBudget.Tests.Make;

namespace HomeBudget.Tests;

/// <summary>Receipts from the photo to the saved split. Every receipt here is made up.</summary>
public sealed class ReceiptTests : IDisposable, IDbContextFactory<BudgetDb>
{
    private static readonly byte[] Photo = [0xFF, 0xD8, 0xFF, 1, 2, 3];

    private sealed class FakeReader : IReceiptReader
    {
        public Queue<ReadReceipt?> Says { get; } = [];
        public Dictionary<string, string> Sorts { get; } = [];
        public List<string> Asked { get; } = [];
        public bool Breaks { get; set; }
        public bool CannotSort { get; set; }
        public bool IsOn { get; set; } = true;
        public Task PrepareAsync(Action<string> progress, CancellationToken stop) => Task.CompletedTask;
        public Task<ReadReceipt?> ReadAsync(byte[] photo, bool again, CancellationToken stop)
        {
            Assert.Equal(Photo, photo);
            return Breaks ? throw new LabelerProblem("Broken.") : Task.FromResult(Says.Dequeue());
        }

        public Task<IReadOnlyList<string?>> SortAsync(string? store, IReadOnlyList<(string Name, decimal Price)> items, IReadOnlyList<string> categories, CancellationToken stop)
        {
            if (CannotSort) throw new LabelerProblem("Broken.");
            Asked.AddRange(items.Select(item => item.Name));
            return Task.FromResult<IReadOnlyList<string?>>([.. items.Select(item => Sorts.GetValueOrDefault(item.Name))]);
        }
    }

    private readonly string folder = Directory.CreateTempSubdirectory("home-budget-").FullName;
    private readonly FakeReader reader = new();
    private readonly SpendingStore spending;
    private readonly ReceiptStore receipts;
    private readonly Reading reading;
    private readonly int checking, groceries, household, bankId;

    public ReceiptTests()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["TimeZone"] = "America/Chicago" }).Build();
        var clock = new HomeClock(TimeProvider.System, config);
        var changes = new BudgetChanges(NullLogger<BudgetChanges>.Instance);
        (spending, receipts, reading) = (new(this, clock, changes), new(this, clock, changes, reader), new(this, reader, clock, changes, NullLogger<Reading>.Instance));
        using var db = CreateDbContext();
        db.Database.Migrate();
        var account = db.Accounts.Add(Account(0, 500, "2026-12-01")).Entity;
        var food = db.Categories.Add(new Category { Name = "Groceries" }).Entity;
        var home = db.Categories.Add(new Category { Name = "Household" }).Entity;
        var bank = db.BankTransactions.Add(new BankTransaction
        {
            BankAccount = new BankAccount { ExternalId = "C", Name = "Bank", Account = account }, ExternalId = "1", Date = D("2026-12-20"), Amount = -32.60m, Description = "CORNER MARKET",
        }).Entity;
        db.SaveChanges();
        (checking, groceries, household, bankId) = (account.Id, food.Id, home.Id, bank.Id);
    }

    public BudgetDb CreateDbContext() => new(new DbContextOptionsBuilder<BudgetDb>().UseSqlite($"Data Source={Path.Combine(folder, "budget.db")};Pooling=False").Options);

    public void Dispose() => Directory.Delete(folder, recursive: true);

    /// <summary>Food at 8% and the rest at 9%: 10.00 and 20.00 come to 0.80 and 1.80.</summary>
    private static ReadReceipt Shopping(decimal soap = 12) => new("Corner Market", D("2026-12-20"),
        [new("BREAD", 4, "F", "R"), new("APPLES", 6, "F", "R"), new("SOAP", soap, "", "T"), new("LAMP", 8, "", "T")], 30, [new(8, 0.80m), new(9, 1.80m)], 32.60m);

    private async Task<Receipt> ReadAsync(ReadReceipt? read, int? bank = null, int? transaction = null, ReadReceipt? again = null)
    {
        reader.Says.Enqueue(read);
        if (again is not null || read?.AddsUp != true) reader.Says.Enqueue(again);
        var id = await receipts.AddAsync(Photo, "Robin", bank, transaction, read: true);
        await reading.RunAsync(default);
        return (await receipts.FindAsync(id))!;
    }

    private TransactionForm Form(Receipt receipt, int? id = null, int? bank = null) => new(id, bank, MoneyType.Expense, D("2026-12-20"), 32.60m, checking, null, "Corner Market",
        Lines: [.. receipt.Lines.Select(line => new LineForm(line.Name, line.Price, line.TaxRate != 0, line.CategoryId ?? household, null, line.TaxRate))], Tax: receipt.Tax, ReceiptId: receipt.Id);

    private static decimal?[] Rates(string letters, decimal tax, params PrintedTax[] printed) =>
        ReceiptMath.Rates([.. letters.Select((letter, i) => new ReadItem($"{i}", 10 + i, letter == '-' ? "" : "F", $"{letter}"))], printed, tax);

    [Fact]
    public void Each_item_gets_the_rate_that_explains_the_tax()
    {
        // 10 + 12 at 8% is 1.76, and 11 + 13 at 9% is 2.16.
        Assert.Equal([8, 9, 8, 9], Rates("RTRT", 3.92m, new(8, 1.76m), new(9, 2.16m)));
        // The small print was misread, and the total still tells.
        Assert.Equal([8, 9, 8, 9], Rates("RTRT", 3.92m, new(8, 7.76m), new(9, 2.76m)));
        // Food isn't taxed everywhere.
        Assert.Equal([0, 9, 0, 9], Rates("NTNT", 2.16m, new PrintedTax(9, 2.16m)));
        Assert.Equal([9, 9], Rates("TT", 1.89m, new PrintedTax(9, 1.89m)));
        Assert.Equal([0, 0], Rates("TT", 0));
    }

    [Fact]
    public void Rates_that_explain_nothing_are_not_guessed()
    {
        Assert.Equal([null, null], Rates("RT", 5, new(8, 1), new(9, 4)));
        Assert.Equal([null, null], Rates("RT", 1.5m));
        Assert.Equal([null, null], ReceiptMath.Rates([new("A", 1), new("B", 2)], [new(9, 0.27m)], null));
        // Either letter could be the taxed one.
        Assert.Equal([null, null], ReceiptMath.Rates([new("A", 10, "", "R"), new("B", 10, "", "T")], [new(9, 0.90m)], 0.90m));
    }

    [Fact]
    public void A_discount_comes_off_what_it_is_printed_under()
    {
        var items = ReceiptMath.TakeOffDiscounts([new("SOAP", 5), new("BREAD", 2), new("COUPON", -3), new("BAG", 0), new("APPLES", 4), new("SALE", -1)]);
        Assert.Equal([("SOAP", 2m), ("BREAD", 2m), ("APPLES", 3m)], items.Select(item => (item.Name, item.Price)));
    }

    [Fact]
    public void The_total_is_believed_over_the_tax_lines()
    {
        Assert.True(Shopping().AddsUp);
        Assert.Equal(2.60m, (Shopping() with { Taxes = [new(8, 0.80m), new(9, 9.80m)] }).Tax);
        Assert.True((Shopping() with { Subtotal = 38 }).AddsUp);
        Assert.False(Shopping(soap: 13).AddsUp);
        Assert.False((Shopping() with { Total = null }).AddsUp);
        Assert.True((Shopping() with { Subtotal = null, Taxes = [], Total = 30 }).AddsUp);
    }

    [Fact]
    public async Task A_receipt_is_read_split_and_saved_with_each_items_own_tax()
    {
        (reader.Sorts["BREAD"], reader.Sorts["APPLES"], reader.Sorts["SOAP"]) = ("Groceries", "Groceries", "Household");
        var receipt = await ReadAsync(Shopping(), bank: bankId);
        Assert.Equal((ReceiptState.Read, "Corner Market", 32.60m, 2.60m), (receipt.State, receipt.Store, receipt.Total, receipt.Tax));
        Assert.Equal([("BREAD", 8m, groceries), ("APPLES", 8m, groceries), ("SOAP", 9m, household), ("LAMP", 9m, null)], receipt.Lines.Select(line => (line.Name, line.TaxRate!.Value, line.CategoryId)));
        Assert.Null((await spending.LoadAsync()).Bank.Single().Transaction);

        var undo = await spending.SaveAsync(Form(receipt, bank: bankId), "Robin");
        var saved = (await spending.LoadAsync()).Transactions.Single();
        Assert.Equal([0.32m, 0.48m, 1.08m, 0.72m], saved.Lines.Select(line => line.Tax!.Value));
        Assert.Equal(ReceiptState.Used, saved.Receipts.Single().State);

        await spending.UndoAsync(undo);
        var data = await spending.LoadAsync();
        Assert.Empty(data.Transactions);
        Assert.Equal(ReceiptState.Read, data.Bank.Single().Receipts.Single().State);
    }

    [Fact]
    public async Task What_an_item_was_last_time_comes_before_the_AI()
    {
        reader.Sorts["BREAD"] = "Groceries";
        await spending.SaveAsync(Form(await ReadAsync(Shopping())), "Robin");
        reader.Asked.Clear();
        reader.Sorts["SOAP"] = "Groceries";
        var next = await ReadAsync(Shopping() with { Items = [.. Shopping().Items, new("PENS", 1, "", "T")], Subtotal = 31, Total = 33.69m });
        Assert.Equal(["PENS"], reader.Asked);
        Assert.Equal([groceries, household, household, household, null], next.Lines.Select(line => line.CategoryId));
    }

    [Fact]
    public async Task One_that_does_not_add_up_is_read_again_and_the_better_one_is_kept()
    {
        Assert.Equal(12, (await ReadAsync(Shopping(soap: 19), again: Shopping())).Lines[2].Price);
        Assert.Equal(13, (await ReadAsync(Shopping(soap: 13), again: Shopping(soap: 19))).Lines[2].Price);
        Assert.Equal(ReceiptState.Read, (await ReadAsync(Shopping(soap: 13))).State);
        Assert.Equal(ReceiptState.Failed, (await ReadAsync(null)).State);
        // An empty picture isn't asked about twice, because then the AI makes something up.
        reader.Says.Clear();
        Assert.Equal(ReceiptState.Failed, (await ReadAsync(ReadReceipt.Nothing, again: Shopping())).State);
        Assert.Single(reader.Says);
    }

    [Fact]
    public async Task One_the_AI_cannot_cope_with_does_not_hold_up_the_rest()
    {
        var stuck = await receipts.AddAsync(Photo, null, null, null, read: true);
        reader.Breaks = true;
        await Assert.ThrowsAsync<LabelerProblem>(() => reading.RunAsync(default));
        await Assert.ThrowsAsync<LabelerProblem>(() => reading.RunAsync(default));
        await reading.RunAsync(default);
        Assert.Equal(ReceiptState.Failed, (await receipts.FindAsync(stuck))!.State);

        // Good prices are worth keeping even when nothing could be sorted.
        (reader.Breaks, reader.CannotSort) = (false, true);
        Assert.Equal((ReceiptState.Read, 4), (await ReadAsync(Shopping())) is var read ? (read.State, read.Lines.Count) : default);
    }

    [Fact]
    public async Task Without_an_AI_or_for_a_bill_the_photo_is_only_kept()
    {
        Assert.Equal(ReceiptState.Kept, (await receipts.FindAsync(await receipts.AddAsync(Photo, null, null, null, read: false)))!.State);
        reader.IsOn = false;
        var id = await receipts.AddAsync(Photo, null, null, null, read: true);
        Assert.Equal(ReceiptState.Kept, (await receipts.FindAsync(id))!.State);
        Assert.Equal(Photo, await receipts.PhotoAsync(id));
        await receipts.RemoveAsync(id);
        Assert.Null(await receipts.PhotoAsync(id));
        await Assert.ThrowsAsync<SetupProblem>(() => receipts.AddAsync("<html>"u8.ToArray(), null, null, null, read: false));
    }

    [Fact]
    public async Task A_receipt_goes_back_to_the_bank_or_goes_with_what_was_recorded()
    {
        // Recorded before the bank had it, so the photo starts with the entry.
        var receipt = await ReadAsync(Shopping());
        await spending.SaveAsync(Form(receipt), "Robin");
        var entry = (await spending.LoadAsync()).Transactions.Single();
        Assert.Equal(entry.Id, entry.Receipts.Single().TransactionId);

        var undo = await spending.DeleteAsync(entry.Id);
        Assert.Empty((await spending.LoadAsync()).Receipts);
        await spending.UndoAsync(undo);
        Assert.Equal(Photo, await receipts.PhotoAsync(receipt.Id));
        Assert.Equal(4, (await receipts.FindAsync(receipt.Id))!.Lines.Count);

        await spending.LinkAsync(bankId, entry.Id);
        var second = await receipts.AddAsync(Photo, null, null, entry.Id, read: false);
        Assert.Equal(bankId, (await receipts.FindAsync(second))!.BankTransactionId);
        await spending.DeleteAsync(entry.Id);
        Assert.Equal([receipt.Id, second], (await spending.LoadAsync()).Bank.Single().Receipts.Select(one => one.Id));
    }

    [Fact]
    public async Task Merging_a_category_keeps_what_was_read()
    {
        reader.Sorts["BREAD"] = "Groceries";
        var receipt = await ReadAsync(Shopping());
        await new SetupStore(this).MergeCategoryAsync(groceries, household);
        Assert.Equal(household, (await receipts.FindAsync(receipt.Id))!.Lines[0].CategoryId);
    }
}
