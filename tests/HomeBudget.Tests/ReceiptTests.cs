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

        public bool? IsSame { get; set; }
        public List<(string Store, string Paid)> Compared { get; } = [];
        public Task<bool?> IsSameStoreAsync(string store, string paid, CancellationToken stop)
        {
            Compared.Add((store, paid));
            return CannotSort ? throw new LabelerProblem("Broken.") : Task.FromResult(IsSame);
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
        Assert.Equal([null, null], ReceiptMath.Rates([new("A", 10, "", "R"), new("B", 10.02m, "", "T")], [new(9, 0.90m)], 0.90m));
        Assert.Equal([null, null], ReceiptMath.Rates([new("A", 10, "", "R"), new("B", 10, "", "T")], [new(9, 0.90m)], 0.90m));
    }

    [Fact]
    public void The_simplest_way_to_tell_items_apart_wins()
    {
        // Going by both letters explains the tax too, with less left untaxed, and would tax one N item but not the others.
        ReadItem[] items = [new("A", 12.02m, "F", "N"), new("B", 4.51m, "F", "N"), new("C", 12.52m, "F", "R"), new("D", 12.61m, "H", "N"), new("E", 7.70m, "F", "T"), new("F", 17.81m, "H", "R"), new("G", 5.50m, "F", "N")];
        Assert.Equal([0, 0, 8, 0, 9.25m, 8, 0], ReceiptMath.Rates(items, [new(8, 2.43m), new(9.25m, 0.71m)], 3.14m));
    }

    [Fact]
    public void A_discount_comes_off_what_it_is_printed_under()
    {
        var items = ReceiptMath.TakeOffDiscounts([new("SOAP", 5), new("BREAD", 2), new("COUPON", -3), new("BAG", 0), new("APPLES", 4), new("SALE", -1)]);
        Assert.Equal([("SOAP", 2m), ("BREAD", 2m), ("APPLES", 3m)], items.Select(item => (item.Name, item.Price)));
        // Something free goes, and nothing else pays for it.
        Assert.Equal([("SOAP", 12m)], ReceiptMath.TakeOffDiscounts([new("SOAP", 12), new("BREAD", 5), new("FREE ITEM", -5)]).Select(item => (item.Name, item.Price)));
        Assert.Equal([("SOAP", 1m)], ReceiptMath.TakeOffDiscounts([new("SOAP", 3), new("BREAD", 2), new("COUPON", -4)]).Select(item => (item.Name, item.Price)));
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

        await Assert.ThrowsAsync<SetupProblem>(() => spending.SaveAsync(Form(receipt), "Alex"));
        await Assert.ThrowsAsync<SetupProblem>(() => spending.SaveAsync(Form(receipt, bank: bankId), "Alex"));
        Assert.Single((await spending.LoadAsync()).Transactions);

        var undo = await spending.DeleteAsync(entry.Id);
        Assert.Empty((await spending.LoadAsync()).Receipts);
        await spending.UndoAsync(undo);
        Assert.Equal(Photo, await receipts.PhotoAsync(receipt.Id));
        Assert.Equal(4, (await receipts.FindAsync(receipt.Id))!.Lines.Count);

        await spending.LinkAsync(bankId, entry.Id);
        var second = await receipts.AddAsync(Photo, null, null, entry.Id, read: false);
        Assert.Equal(bankId, (await receipts.FindAsync(second))!.BankTransactionId);
        await spending.DeleteAsync(entry.Id);
        Assert.Equal([(receipt.Id, ReceiptState.Read), (second, ReceiptState.Kept)], (await spending.LoadAsync()).Bank.Single().Receipts.Select(one => (one.Id, one.State)));
    }

    [Fact]
    public async Task Removing_a_receipt_can_be_undone_and_does_not_get_in_the_way_of_other_undos()
    {
        var receipt = await ReadAsync(Shopping(), bank: bankId);
        var saved = await spending.SaveAsync(Form(receipt, bank: bankId), "Robin");
        var removed = await receipts.RemoveAsync(receipt.Id);
        Assert.Empty((await spending.LoadAsync()).Receipts);
        await spending.UndoAsync(removed!);
        Assert.Equal(Photo, await receipts.PhotoAsync(receipt.Id));
        Assert.Equal((bankId, 4), (await receipts.FindAsync(receipt.Id)) is { } back ? (back.BankTransactionId!.Value, back.Lines.Count) : default);

        await receipts.RemoveAsync(receipt.Id);
        await spending.UndoAsync(saved);
        Assert.Empty((await spending.LoadAsync()).Transactions);
        Assert.Null(await receipts.RemoveAsync(receipt.Id));
    }

    [Fact]
    public async Task A_good_reading_survives_a_failed_one()
    {
        var receipt = await ReadAsync(Shopping());
        await receipts.FinishAsync(receipt.Id);
        await receipts.ReadAgainAsync(receipt.Id);
        reader.Says.Enqueue(ReadReceipt.Nothing);
        await reading.RunAsync(default);
        receipt = (await receipts.FindAsync(receipt.Id))!;
        Assert.Equal((ReceiptState.Read, 4, 32.60m), (receipt.State, receipt.Lines.Count, receipt.Total));
    }

    // Whether it's the right receipt

    [Theory]
    [InlineData(32.60, "2026-12-20", null, Fit.Good)]
    // The bank took a few days.
    [InlineData(32.60, "2026-12-14", false, Fit.Good)]
    [InlineData(32.60, "2026-12-01", false, Fit.Doubtful)]
    // The exact total says more than a name does.
    [InlineData(32.60, "2026-12-20", true, Fit.Doubtful)]
    // It could be a tip or cash back.
    [InlineData(28.60, "2026-12-20", false, Fit.Doubtful)]
    [InlineData(28.60, "2026-12-20", null, Fit.Doubtful)]
    [InlineData(84.12, "2026-12-20", true, Fit.Wrong)]
    [InlineData(84.12, "2026-12-01", false, Fit.Wrong)]
    [InlineData(84.12, "2026-12-23", null, Fit.Wrong)]
    [InlineData(null, "2026-12-01", true, Fit.Doubtful)]
    public void Only_one_that_surely_belongs_elsewhere_is_wrong(double? total, string day, bool? isOther, Fit fit)
    {
        var receipt = new Receipt { State = ReceiptState.Read, Store = "Corner Market", Total = (decimal?)total, Date = D(day), IsOtherStore = isOther, BankTransactionId = 1 };
        Assert.Equal(fit, ReceiptMatch.Of(receipt, 32.60m, D("2026-12-20"), "Pho House", true).Fit);
        // Something new is made from the receipt.
        receipt.BankTransactionId = null;
        Assert.NotEqual(Fit.Wrong, ReceiptMatch.Of(receipt, 32.60m, D("2026-12-20"), "Pho House", true).Fit);
    }

    [Fact]
    public async Task A_receipt_from_another_store_is_noticed()
    {
        // The names agree, so the AI isn't needed.
        Assert.False((await ReadAsync(Shopping(), bank: bankId)).IsOtherStore);
        Assert.Empty(reader.Compared);

        reader.IsSame = false;
        var other = await ReadAsync(Shopping() with { Store = "Shoe Barn", Total = 32.61m, Subtotal = 30.01m }, bank: bankId, again: Shopping() with { Store = "Shoe Barn", Total = 32.61m });
        Assert.True(other.IsOtherStore);
        Assert.Equal([("Shoe Barn", "CORNER MARKET")], reader.Compared);
        Assert.Equal([false, true], (await spending.LoadAsync()).Bank.Single().Receipts.Select(ReceiptMatch.IsWrong));

        // With nothing to compare it to, or no answer, it isn't known.
        Assert.Null((await ReadAsync(Shopping())).IsOtherStore);
        reader.CannotSort = true;
        Assert.Null((await ReadAsync(Shopping() with { Store = "Shoe Barn" }, bank: bankId)).IsOtherStore);
        Assert.Equal(2, reader.Compared.Count);
    }

    [Fact]
    public async Task Saving_without_a_wrong_receipt_leaves_it_to_check()
    {
        var receipt = await ReadAsync(Shopping(), bank: bankId);
        await spending.SaveAsync(new(null, bankId, MoneyType.Expense, D("2026-12-20"), 32.60m, checking, null, "Corner Market", groceries), "Robin");
        Assert.Equal((receipt.Id, ReceiptState.Read), (await spending.LoadAsync()).Transactions.Single().Receipts.Single() is var left ? (left.Id, left.State) : default);
    }

    // What happens on the page while someone works on an entry

    private Purchase entry = new(32.60m, D("2026-12-20"), "CORNER MARKET", "Corner Market", true, true);

    private ReceiptDesk Desk() => new(receipts, () => entry, receipt => SplitDraft.From(receipt, []));

    private static SplitDraft Mine(string name = "Mine") => new() { Lines = [new() { Name = name, Price = 32.60m, Toward = new(null, 7) }] };

    private async Task FinishReadingAsync(ReceiptDesk desk, ReadReceipt read)
    {
        reader.Says.Enqueue(read);
        if (!read.AddsUp && read.Items.Count > 0) reader.Says.Enqueue(null);
        await reading.RunAsync(default);
        await desk.LoadAsync(desk.Receipt!.Id);
    }

    private static ReadReceipt Shoes => new("Shoe Barn", D("2026-12-20"), [new("BOOTS", 80, "", "T")], 80, [new(9, 7.20m)], 87.20m);

    [Fact]
    public async Task What_someone_does_by_hand_during_a_reading_stays()
    {
        var desk = Desk();
        await desk.StartAsync(null, [], await ReadAsync(ReadReceipt.Nothing, bank: bankId));
        reader.Says.Clear();
        await desk.ReadAgainAsync();
        desk.SplitByHand(Mine());
        await FinishReadingAsync(desk, Shopping());
        Assert.Equal(("Mine", true, false), (desk.Split!.Lines.Single().Name, desk.IsOffered, desk.IsFromReceipt));
        desk.Use();
        Assert.Equal((4, false, true), (desk.Split.Lines.Count, desk.IsOffered, desk.IsFromReceipt));

        // Untouched since it was asked for, so the new one takes its place. Changed, it stays.
        await desk.ReadAgainAsync();
        await FinishReadingAsync(desk, Shopping() with { Items = [new("RUG", 30, "", "T")], Taxes = [], Total = 32.60m });
        Assert.Equal("RUG", desk.Split.Lines.Single().Name);
        await desk.ReadAgainAsync();
        desk.Split.Lines[0].Name = "Blue rug";
        await FinishReadingAsync(desk, Shopping());
        Assert.Equal(("Blue rug", true), (desk.Split.Lines.Single().Name, desk.IsOffered));
    }

    [Fact]
    public async Task Another_photo_does_not_keep_the_items_of_the_first()
    {
        var desk = Desk();
        await desk.StartAsync(null, [], await ReadAsync(Shopping(), bank: bankId));
        var first = desk.Receipt!.Id;
        Assert.True(await desk.RemoveAsync(first));
        Assert.Null(desk.Split);
        var second = await ReadAsync(Shopping() with { Items = [new("RUG", 30, "", "T")], Taxes = [] }, bank: bankId);
        await desk.LoadAsync(second.Id);
        Assert.Equal(("RUG", true), (desk.Split!.Lines.Single().Name, desk.IsFromReceipt));

        // Changed by hand, it stays, but isn't passed off as the other photo's.
        desk.Split.Lines[0].Name = "Blue rug";
        Assert.False(await desk.RemoveAsync(second.Id));
        await desk.LoadAsync((await ReadAsync(Shopping(), bank: bankId)).Id);
        Assert.Equal(("Blue rug", true, false), (desk.Split.Lines.Single().Name, desk.IsOffered, desk.IsFromReceipt));
    }

    [Fact]
    public async Task Undoing_a_save_also_brings_back_the_photos_that_were_removed()
    {
        var (one, two) = (await ReadAsync(Shopping(), bank: bankId), await ReadAsync(Shopping(), bank: bankId));
        var desk = Desk();
        await desk.StartAsync(null, [one, two], null);
        Assert.Equal(two.Id, desk.Receipt!.Id);
        await desk.RemoveAsync(two.Id);
        Assert.Equal(one.Id, desk.Receipt!.Id);
        await desk.RemoveAsync(one.Id);
        // Nothing is gone before it's saved.
        Assert.Equal(2, (await spending.LoadAsync()).Receipts.Count);
        Assert.Null(desk.UsedId);

        var undo = await desk.FinishAsync(await spending.SaveAsync(new(null, bankId, MoneyType.Expense, D("2026-12-20"), 32.60m, checking, null, "Corner Market", groceries), "Robin"));
        Assert.Empty((await spending.LoadAsync()).Receipts);
        await spending.UndoAsync(undo);
        var data = await spending.LoadAsync();
        Assert.Empty(data.Transactions);
        Assert.Equal([one.Id, two.Id], data.Bank.Single().Receipts.Select(receipt => receipt.Id).Order());
        Assert.Equal(Photo, await receipts.PhotoAsync(two.Id));

        // The same goes for removing the entry together with its photo.
        await spending.SaveAsync(Form(one, bank: bankId), "Robin");
        await desk.StartAsync(null, (await spending.LoadAsync()).Transactions.Single().Receipts.ToList(), null);
        await desk.RemoveAsync(two.Id);
        undo = await desk.FinishAsync(await spending.DeleteAsync((await spending.LoadAsync()).Transactions.Single().Id));
        await spending.UndoAsync(undo);
        Assert.Equal(2, (await spending.LoadAsync()).Transactions.Single().Receipts.Count());
    }

    [Fact]
    public async Task Reading_again_without_a_result_changes_nothing()
    {
        var receipt = await ReadAsync(Shopping(), bank: bankId);
        await spending.SaveAsync(Form(receipt, bank: bankId), "Robin");
        var desk = Desk();
        await desk.StartAsync(Mine("Corrected"), [receipt], null);
        await desk.ReadAgainAsync();
        Assert.Equal(ReceiptState.Again, desk.Receipt!.State);
        await FinishReadingAsync(desk, ReadReceipt.Nothing);
        Assert.Equal(("Corrected", true, false, ReceiptState.Used), (desk.Split!.Lines.Single().Name, desk.CouldNotReadAgain, desk.IsOffered, desk.Receipt.State));

        await desk.ReadAgainAsync();
        Assert.False(desk.CouldNotReadAgain);
        await FinishReadingAsync(desk, Shopping());
        Assert.Equal((4, false), (desk.Split.Lines.Count, desk.CouldNotReadAgain));
    }

    [Fact]
    public async Task A_wrong_receipt_stays_wrong_when_it_cannot_be_read_again()
    {
        reader.IsSame = false;
        var desk = Desk();
        await desk.StartAsync(null, [], await ReadAsync(Shoes, bank: bankId));
        await desk.ReadAgainAsync();
        await FinishReadingAsync(desk, ReadReceipt.Nothing);
        Assert.Equal((true, null, null), (desk.IsRefused, desk.Split, desk.UsedId));
    }

    [Fact]
    public async Task Keeping_ones_own_split_finishes_the_receipt_only_once_that_is_saved()
    {
        var receipt = await ReadAsync(Shopping(), bank: bankId);
        var desk = Desk();
        await desk.StartAsync(null, [], null);
        desk.SplitByHand(Mine());
        await desk.LoadAsync(receipt.Id);
        Assert.True(desk.IsOffered);
        await desk.KeepMineAsync();
        Assert.Equal((false, receipt.Id), (desk.IsOffered || desk.Settle(), desk.UsedId));
        Assert.Equal(ReceiptState.Read, (await receipts.FindAsync(receipt.Id))!.State);

        desk = Desk();
        await desk.StartAsync(Mine(), [receipt], null);
        await desk.KeepMineAsync();
        Assert.Equal((ReceiptState.Used, "Mine"), (desk.Receipt!.State, desk.Split!.Lines.Single().Name));
    }

    [Fact]
    public async Task A_receipt_is_wrong_only_as_long_as_the_entry_says_so()
    {
        reader.IsSame = false;
        entry = entry with { Who = "Pho House", Payee = "Pho House", IsInBank = false };
        var desk = Desk();
        await desk.StartAsync(null, [], await ReadAsync(Shoes, bank: bankId));
        Assert.True(desk.IsRefused);
        Assert.False(desk.Settle());
        // Nothing of a wrong receipt is used for a split by hand either.
        desk.SplitByHand(Mine());
        Assert.Empty(desk.Split!.Rates);
        desk.Split = null;

        entry = entry with { Amount = 87.20m };
        Assert.Equal((false, Fit.Doubtful), (desk.IsRefused, desk.Match!.Fit));
        Assert.True(desk.Settle());
        Assert.Equal("BOOTS", desk.Split!.Lines.Single().Name);
        entry = entry with { Who = "Shoe Barn", Payee = "Shoe Barn" };
        Assert.Equal(Fit.Good, desk.Match!.Fit);
        // Once it's filled in, a change to the entry only brings a warning.
        entry = entry with { Amount = 12, Date = D("2026-11-01") };
        Assert.Equal((false, Fit.Wrong, false), (desk.IsRefused, desk.Match!.Fit, desk.Settle()));
        // The payee someone chose counts, also when the bank uses another name.
        entry = new(87.20m, D("2026-12-20"), "SB HOLDINGS", "Shoe Barn", true, true);
        Assert.Equal(Fit.Good, desk.Match!.Fit);
    }

    [Fact]
    public async Task Using_a_wrong_receipt_anyway_fills_it_in()
    {
        reader.IsSame = false;
        var desk = Desk();
        await desk.StartAsync(null, [], await ReadAsync(Shoes, bank: bankId));
        Assert.Null(desk.UsedId);
        desk.Accept();
        Assert.Equal((false, "BOOTS", desk.Receipt!.Id), (desk.IsRefused, desk.Split!.Lines.Single().Name, desk.UsedId!.Value));
    }

    [Fact]
    public async Task Bringing_back_the_old_photo_does_not_hide_the_new_one()
    {
        var old = await ReadAsync(ReadReceipt.Nothing, bank: bankId);
        reader.Says.Clear();
        var desk = Desk();
        await desk.StartAsync(null, [old], null);
        var better = await ReadAsync(Shopping(), bank: bankId);
        await desk.LoadAsync(better.Id);
        await desk.RemoveAsync(old.Id);
        Assert.Equal((better.Id, 0, 4), (desk.Receipt!.Id, desk.Others.Count, desk.Split!.Lines.Count));
        await desk.PutBackAsync();
        Assert.Equal((better.Id, old.Id, false), (desk.Receipt!.Id, desk.Others.Single().Id, desk.HasRemoved));

        // Alone, it comes back with what it filled in.
        await desk.RemoveAsync(better.Id);
        Assert.Equal(old.Id, desk.Receipt!.Id);
        await desk.PutBackAsync();
        Assert.Equal((better.Id, 4), (desk.Receipt!.Id, desk.Split!.Lines.Count));
    }

    // The split on the page

    private static Transaction Saved(SplitDraft draft) => new()
    {
        Lines = [.. draft.Forms.Zip(draft.Shares).Select(one => new SplitLine { Name = one.First.Name, Amount = one.First.Price!.Value + one.Second, Tax = one.First.IsTaxed ? one.Second : null, CategoryId = one.First.CategoryId, SpendingFundId = one.First.FundId })],
    };

    private static Receipt Two(params (decimal Price, decimal? Rate)[] lines) => new()
    {
        State = ReceiptState.Read, Tax = decimal.Round(lines.Sum(line => line.Price * (line.Rate ?? 9) / 100), 2), Lines = [.. lines.Select((line, i) => new ReceiptLine { Name = $"{i}", Price = line.Price, TaxRate = line.Rate, CategoryId = 7 })],
    };

    [Fact]
    public void A_split_with_one_item_keeps_its_name_and_tax()
    {
        var again = SplitDraft.Of(Saved(SplitDraft.From(Two((10, 9)), [])));
        Assert.Equal(("0", 10m, 0.90m, 7), (again!.Lines.Single().Name, again.Lines[0].Price, again.Tax, again.Lines[0].Toward.CategoryId));
        Assert.Null(SplitDraft.Of(new Transaction { Lines = [new SplitLine { Amount = 10, CategoryId = 7 }] }));
    }

    [Fact]
    public void Opening_a_split_again_changes_no_cents_and_shows_the_right_rates()
    {
        foreach (var receipt in new[] { Two((0.50m, 9), (0.50m, 9), (0.55m, 9), (3.33m, 8), (0.97m, 8), (7.77m, 0)), Two((1, null), (2.22m, null), (3.33m, null)) })
        {
            var first = SplitDraft.From(receipt, []);
            var again = SplitDraft.Of(Saved(first))!;
            again.Compare(receipt);
            Assert.Equal(first.Shares, again.Shares);
            Assert.Equal(first.Forms.Select(form => (form.Name, form.Price, form.IsTaxed)), again.Forms.Select(form => (form.Name, form.Price, form.IsTaxed)));
            if (again.Rates.Count > 0) Assert.Equal([9, 9, 9, 8, 8], again.Lines.Where(line => line.IsTaxed).Select(again.ShownRate));
        }
    }

    [Fact]
    public void A_split_with_one_rate_left_shows_that_one()
    {
        var receipt = Two((10, 9), (20, 8), (15, 8), (5, 0));
        var draft = SplitDraft.From(receipt, []);
        SplitDraft.ChangeRate(draft.Lines[0], 8);
        draft.Tax = 3.60m;
        var again = SplitDraft.Of(Saved(draft))!;
        again.Compare(receipt);
        Assert.Equal([8, 8, 8], again.Lines.Where(line => line.IsTaxed).Select(again.ShownRate));
        Assert.Equal(draft.Shares, again.Shares);
        // Saying what is already so moves no tax.
        SplitDraft.ChangeRate(again.Lines[1], 8);
        Assert.Equal(draft.Shares, again.Shares);
    }

    [Fact]
    public void One_lines_tax_rate_leaves_the_others_alone()
    {
        var draft = new SplitDraft { Tax = 1.70m, Lines = [new() { Price = 10 }, new() { Price = 10 }] };
        draft.Compare(Two((10, 9), (10, 8)));
        SplitDraft.ChangeRate(draft.Lines[0], 8);
        Assert.Equal([8, 9], draft.Lines.Select(draft.ShownRate));
        Assert.Equal([0.80m, 0.90m], draft.Shares);
        SplitDraft.ChangeRate(draft.Lines[0], null);
        Assert.Equal([0, 1.70m], draft.Shares);
    }

    [Fact]
    public void Items_go_to_the_fund_of_the_account_that_paid()
    {
        RecurringItem Fund(int id, int category, params int[] more) => new()
        {
            Id = id, Name = $"{id}", Kind = ItemKind.SpendingFund, CategoryId = category, MoreCategories = [.. more.Select(one => new FundCategory { CategoryId = one })],
        };
        RecurringItem[] none = [], first = [Fund(1, 7)], second = [Fund(2, 7), Fund(3, 8)];

        // Read while another account was chosen, then moved to the one that paid.
        Assert.Equal(new(2, 7), Toward.For(7, none).MovedTo(second, none));
        Assert.Equal(new(2, 7), Toward.For(7, first).MovedTo(second, first));
        Assert.Equal(new(3, 8), Toward.For(8, first).MovedTo(second, first));
        Assert.Equal(new(null, 7), Toward.For(7, second).MovedTo(none, second));
        // Someone said it isn't for the fund.
        Assert.Equal(new(null, 7), new Toward(null, 7).MovedTo(second, first));

        // The fund that is for groceries wins over one that also takes them, and two of the same are left to a person.
        Assert.Equal(new(4, 7), Toward.For(7, [Fund(4, 7), Fund(5, 8, 7)]));
        Assert.Equal(new(null, 7), Toward.For(7, [Fund(4, 7), Fund(5, 7)]));
        Assert.Equal(new(null, 7), Toward.For(7, [Fund(4, 9, 7), Fund(5, 8, 7)]));
    }

    [Fact]
    public void An_item_keeps_its_category_when_its_fund_covers_more_than_one()
    {
        var food = Item(ItemKind.SpendingFund, 100, On(Repeats.EveryBudget, "2026-12-18"), from: 1);
        (food.CategoryId, food.MoreCategories) = (6, [new FundCategory { CategoryId = 7 }]);
        var form = SplitDraft.From(Two((10, 9)), [food]).Forms.Single();
        Assert.Equal((food.Id, 7), (form.FundId, form.CategoryId));
        foreach (var toward in new Toward[] { default, new(3, 4), new(3, null), new(null, 4) }) Assert.Equal(toward, Toward.Parse(toward.ToString()));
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
