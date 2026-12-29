using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Setup;
using HomeBudget.Spending;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Receipts;

/// <summary>Keeps photos of receipts. What someone makes of one is saved with the rest of the entry, by the spending store.</summary>
public class ReceiptStore(IDbContextFactory<BudgetDb> databases, HomeClock clock, BudgetChanges changes, IReceiptReader reader)
{
    /// <summary>Saves a photo right away, before anyone has said what it was for.</summary>
    /// <param name="bankId">The bank transaction it's for, if there is one.</param>
    /// <param name="transactionId">What was recorded, if it's for that.</param>
    /// <param name="read">Whether to read it, or only keep it.</param>
    public async Task<int> AddAsync(byte[] photo, string? user, int? bankId, int? transactionId, bool read)
    {
        if (photo.Length > ReceiptPhoto.Biggest) throw new SetupProblem("That picture is too big.");
        if (photo is not [0xFF, 0xD8, 0xFF, ..]) throw new SetupProblem("That isn't a picture this can use.");
        await using var db = await databases.CreateDbContextAsync();
        // Once the bank has it, the receipt goes with that.
        if (transactionId is not null) bankId = await db.BankTransactions.Where(bank => bank.TransactionId == transactionId).Select(bank => (int?)bank.Id).FirstOrDefaultAsync();
        var isThere = bankId is not null ? await db.BankTransactions.AnyAsync(bank => bank.Id == bankId) : transactionId is null || await db.Transactions.AnyAsync(t => t.Id == transactionId);
        var receipt = db.Receipts.Add(new Receipt
        {
            AddedBy = user, AddedOn = clock.Today, State = read && reader.IsOn ? ReceiptState.Waiting : ReceiptState.Kept,
            // Someone may have removed it since. The photo is kept either way.
            BankTransactionId = isThere ? bankId : null, TransactionId = isThere && bankId is null ? transactionId : null,
            Photo = new ReceiptPhoto { Content = photo },
        }).Entity;
        await db.SaveChangesAsync();
        changes.Announce();
        return receipt.Id;
    }

    /// <summary>A receipt with what was read from it, from the top down. Null if someone removed it.</summary>
    public async Task<Receipt?> FindAsync(int id)
    {
        await using var db = await databases.CreateDbContextAsync();
        return await db.Receipts.AsNoTracking().Include(r => r.Lines.OrderBy(line => line.Position)).SingleOrDefaultAsync(r => r.Id == id);
    }

    public async Task<byte[]?> PhotoAsync(int id)
    {
        await using var db = await databases.CreateDbContextAsync();
        return await db.ReceiptPhotos.Where(photo => photo.ReceiptId == id).Select(photo => photo.Content).SingleOrDefaultAsync();
    }

    /// <summary>Has it read from the start. What was saved with it stays until someone saves again.</summary>
    public async Task ReadAgainAsync(int id)
    {
        await using var db = await databases.CreateDbContextAsync();
        await db.Receipts.Where(r => r.Id == id).ExecuteUpdateAsync(set => set.SetProperty(r => r.State, r => r.State == ReceiptState.Used || r.State == ReceiptState.Again ? ReceiptState.Again : ReceiptState.Waiting));
        changes.Announce();
    }

    /// <summary>Someone looked at it and wants nothing more from it.</summary>
    public async Task FinishAsync(int id)
    {
        await using var db = await databases.CreateDbContextAsync();
        await db.Receipts.Where(r => r.Id == id && r.State == ReceiptState.Read).ExecuteUpdateAsync(set => set.SetProperty(r => r.State, ReceiptState.Used));
        changes.Announce();
    }

    /// <summary>Removes the photo and what was read from it. Null if someone else already did.</summary>
    /// <param name="with">The change it's part of, if it's more than only this.</param>
    public async Task<Undo?> RemoveAsync(int id, Undo? with = null)
    {
        await using var db = await databases.CreateDbContextAsync();
        if (await db.Receipts.Include(r => r.Lines).Include(r => r.Photo).SingleOrDefaultAsync(r => r.Id == id) is not { } receipt) return null;
        db.Receipts.Remove(receipt);
        var undo = with ?? new Undo();
        await undo.SaveAsync(db);
        changes.Announce();
        return undo;
    }
}
