using HomeBudget.Data;
using HomeBudget.Setup;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace HomeBudget.Spending;

/// <summary>Remembers what a change did to each row, so it can be put back.</summary>
public class Undo
{
    private record Step(Type Type, EntityState Was, object?[] Key, PropertyValues? Before, PropertyValues? After);

    private readonly List<Step> steps = [];

    /// <summary>Saves, and keeps what it takes to reverse it. Can be used more than once in one change.</summary>
    public async Task SaveAsync(BudgetDb db)
    {
        db.ChangeTracker.DetectChanges();
        var changed = db.ChangeTracker.Entries()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Select(entry => (Entry: entry, Was: entry.State, Before: entry.State == EntityState.Added ? null : entry.OriginalValues.Clone())).ToList();
        await db.SaveChangesAsync();
        // Read after saving, because that's when new rows get their ids.
        steps.AddRange(changed.Select(change => new Step(
            change.Entry.Metadata.ClrType, change.Was,
            [.. change.Entry.Metadata.FindPrimaryKey()!.Properties.Select(key => change.Before?[key] ?? change.Entry.CurrentValues[key])],
            change.Before, change.Was == EntityState.Deleted ? null : change.Entry.CurrentValues.Clone())));
    }

    /// <summary>Puts everything back, unless someone has changed the same things since.</summary>
    public async Task RunAsync(BudgetDb db)
    {
        await using var all = await db.Database.BeginTransactionAsync();
        try
        {
            // Links are put back first, so nothing still points to a row that is about to go.
            foreach (var step in steps.AsEnumerable().Reverse().Where(step => step.Was == EntityState.Deleted)) db.Add(step.Before!.ToObject());
            await db.SaveChangesAsync();

            foreach (var step in steps.AsEnumerable().Reverse().Where(step => step.Was == EntityState.Modified))
            {
                var row = await db.FindAsync(step.Type, step.Key);
                // Someone removed the photo since. The rest can still be put back.
                if (row is null && step.Type == typeof(Receipt)) continue;
                var entry = db.Entry(row ?? throw Changed());
                foreach (var property in step.Before!.Properties.Where(p => !Equals(step.Before[p], step.After![p])))
                {
                    if (!Equals(entry.CurrentValues[property], step.After![property])) throw Changed();
                    entry.CurrentValues[property] = step.Before[property];
                }
            }
            await db.SaveChangesAsync();

            foreach (var step in steps.AsEnumerable().Reverse().Where(step => step.Was == EntityState.Added))
                if (await db.FindAsync(step.Type, step.Key) is { } added) db.Remove(added);
            await db.SaveChangesAsync();
            await all.CommitAsync();
        }
        catch (Exception problem) when (problem is DbUpdateException or InvalidOperationException)
        {
            throw Changed();
        }
    }

    private static SetupProblem Changed() => new("Something here was changed again since, so this can't be undone.");
}
