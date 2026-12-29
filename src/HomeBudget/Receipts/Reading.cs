using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Suggestions;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Receipts;

/// <summary>Has the AI read receipts in the background, one at a time, so nobody has to wait at the register.</summary>
public class Reading(IDbContextFactory<BudgetDb> databases, IReceiptReader reader, HomeClock clock, BudgetChanges changes, ILogger<Reading> log) : BackgroundService
{
    private const int MostTries = 3;
    private static readonly TimeSpan BeforeTryingAgain = TimeSpan.FromMinutes(2);

    private readonly SemaphoreSlim wake = new(1, 1);
    private readonly Dictionary<int, int> tries = [];

    public bool IsOn => reader.IsOn;

    /// <summary>What it's waiting for, in words. Null when it's fine.</summary>
    public string? Problem { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        if (!IsOn) return;
        changes.Changed += Wake;
        try
        {
            while (true)
            {
                await wake.WaitAsync(stopping);
                try
                {
                    await RunAsync(stopping);
                    continue;
                }
                catch (LabelerProblem problem)
                {
                    log.LogWarning("A receipt couldn't be read: {Problem}", problem.Message);
                    Tell($"{problem.Message} It will be tried again in a few minutes.");
                }
                catch (Exception problem) when (problem is not OperationCanceledException)
                {
                    log.LogError(problem, "Reading receipts stopped");
                    Tell("Something went wrong. It will be tried again in a few minutes.");
                }
                await Task.Delay(BeforeTryingAgain, stopping);
                Wake();
            }
        }
        finally
        {
            changes.Changed -= Wake;
        }
    }

    private void Wake()
    {
        try
        {
            if (wake.CurrentCount == 0) wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Two changes at once. One look covers both.
        }
    }

    private void Tell(string? problem)
    {
        if (Problem == problem) return;
        Problem = problem;
        changes.Announce();
    }

    /// <summary>Reads everything that waits, oldest first.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        while (true)
        {
            int id;
            byte[] photo;
            await using (var db = await databases.CreateDbContextAsync(stop))
            {
                if (await db.Receipts.Where(r => r.State == ReceiptState.Waiting || r.State == ReceiptState.Again).OrderBy(r => r.Id).Select(r => new { r.Id, r.Photo!.Content }).FirstOrDefaultAsync(stop) is not { } next) break;
                (id, photo) = (next.Id, next.Content);
            }

            await reader.PrepareAsync(Tell, stop);
            tries[id] = tries.GetValueOrDefault(id) + 1;
            try
            {
                await SaveAsync(id, await ReadAsync(photo, stop), stop);
            }
            // One the AI can't cope with must not hold up the rest.
            catch (Exception problem) when (problem is not OperationCanceledException && tries[id] >= MostTries)
            {
                log.LogWarning(problem, "Gave up on a receipt");
                await SaveAsync(id, null, stop);
            }
            Tell(null);
            tries.Remove(id);
            changes.Announce();
        }
    }

    private async Task<ReadReceipt?> ReadAsync(byte[] photo, CancellationToken stop)
    {
        var said = await reader.ReadAsync(photo, again: false, stop);
        // Asked again about a picture with nothing in it, it would make something up.
        if (said is { Items.Count: 0 }) return null;
        var first = Tidy(said);
        if (first?.AddsUp == true) return first;
        var second = Tidy(await reader.ReadAsync(photo, again: true, stop));
        return second is null || first?.Off <= second.Off ? first : second;
    }

    private static ReadReceipt? Tidy(ReadReceipt? read) => read is null || ReceiptMath.TakeOffDiscounts(read.Items) is not { Count: > 0 } items ? null : read with { Items = items };

    private async Task SaveAsync(int id, ReadReceipt? read, CancellationToken stop)
    {
        List<Category> open;
        Dictionary<string, int> before;
        List<string> paid;
        await using (var db = await databases.CreateDbContextAsync(stop))
        {
            open = await db.Categories.Where(c => !c.IsIncome && !c.IsRetired).OrderBy(c => c.Name).ToListAsync(stop);
            before = read is null ? [] : await BeforeAsync(db, [.. read.Items.Select(item => item.Name)], stop);
            var names = await db.Receipts.Where(r => r.Id == id).Select(r => new
            {
                r.BankTransaction!.Description, r.BankTransaction.Payee, r.BankTransaction.Transaction!.Payee!.Name, Entered = r.Transaction!.Payee!.Name,
            }).SingleOrDefaultAsync(stop);
            paid = [.. new[] { names?.Description, names?.Payee, names?.Name, names?.Entered }.OfType<string>()];
        }

        // What someone chose for it last time is better than any guess.
        var categories = read?.Items.Select(item => before.TryGetValue(item.Name, out var known) && open.Exists(c => c.Id == known) ? known : (int?)null).ToArray() ?? [];
        var left = Enumerable.Range(0, categories.Length).Where(i => categories[i] is null).ToList();
        if (left.Count > 0 && open.Count > 0)
        {
            try
            {
                var names = await reader.SortAsync(read!.Store, [.. left.Select(i => (read.Items[i].Name, read.Items[i].Price))], [.. open.Select(c => c.Name)], stop);
                foreach (var (i, name) in left.Zip(names)) categories[i] = open.Find(c => c.Name == name)?.Id;
            }
            catch (LabelerProblem problem)
            {
                // The prices are what takes long to type. A person can still choose what each item was.
                log.LogWarning("The items of a receipt couldn't be sorted: {Problem}", problem.Message);
            }
        }

        var isSame = read?.Store is { } store && paid.Count > 0 ? await IsSameStoreAsync(store, paid, stop) : null;
        await using (var db = await databases.CreateDbContextAsync(stop))
        {
            var receipt = await db.Receipts.Include(r => r.Lines).Include(r => r.BankTransaction).SingleOrDefaultAsync(r => r.Id == id, stop);
            // Someone removed it, or saved without waiting for this.
            if (receipt is not { IsWaiting: true }) return;
            // When reading it again fails, what was read before is still better than nothing.
            var isStillUsed = receipt.State == ReceiptState.Again && (receipt.BankTransaction?.TransactionId ?? receipt.TransactionId) is not null;
            receipt.State = read is not null ? ReceiptState.Read : receipt.Lines.Count == 0 ? ReceiptState.Failed : isStillUsed ? ReceiptState.Used : ReceiptState.Read;
            if (read is not null)
            {
                receipt.Lines.Clear();
                var rates = ReceiptMath.Rates(read.Items, read.Taxes, read.Tax);
                (receipt.Store, receipt.IsOtherStore, receipt.Total, receipt.Tax) = (read.Store, !isSame, read.Total, read.Tax);
                receipt.Date = read.Date is { } date && date <= clock.Today.AddDays(1) && date > clock.Today.AddYears(-3) ? date : null;
                // One may have been deleted or merged while the AI was reading.
                var there = await db.Categories.Select(c => c.Id).ToListAsync(stop);
                receipt.Lines.AddRange(read.Items.Select((item, i) => new ReceiptLine
                {
                    Position = i, Name = item.Name, Price = item.Price, TaxRate = rates[i], CategoryId = categories[i] is { } category && there.Contains(category) ? category : null,
                }));
            }
            await db.SaveChangesAsync(stop);
        }
    }

    /// <param name="paid">What is known about who was paid. What the bank says comes first.</param>
    private async Task<bool?> IsSameStoreAsync(string store, List<string> paid, CancellationToken stop)
    {
        if (paid.Exists(name => Suggester.IsSame(name, store))) return true;
        try
        {
            return await reader.IsSameStoreAsync(store, paid[0], stop);
        }
        catch (LabelerProblem problem)
        {
            // The total and the date can still tell.
            log.LogWarning("The store of a receipt couldn't be compared: {Problem}", problem.Message);
            return null;
        }
    }

    /// <summary>The category each item had the last time it was bought.</summary>
    private static async Task<Dictionary<string, int>> BeforeAsync(BudgetDb db, List<string> names, CancellationToken stop)
    {
        var lines = await db.SplitLines.Where(line => line.Name != null && names.Contains(line.Name) && line.CategoryId != null)
            .Join(db.Transactions, line => line.TransactionId, t => t.Id, (line, t) => new { line.Id, line.Name, line.CategoryId, t.Date }).ToListAsync(stop);
        return lines.OrderBy(line => line.Date).ThenBy(line => line.Id).GroupBy(line => line.Name!).ToDictionary(group => group.Key, group => group.Last().CategoryId!.Value);
    }
}
