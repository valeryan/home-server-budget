using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Data;

public class BudgetDb(DbContextOptions<BudgetDb> options) : IdentityUserContext<IdentityUser>(options)
{
    public DbSet<BudgetItem> Items => Set<BudgetItem>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
    {
        // SQLite has no decimal type. Whole cents keep money exact and let the database add it up.
        configuration.Properties<decimal>().HaveConversion<CentsConverter>();
        configuration.Properties<BudgetItemKind>().HaveConversion<string>();
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // Made-up numbers for the demo.
        builder.Entity<BudgetItem>().HasData(
            Item(1, "Paycheck", BudgetItemKind.Income, 2400.00m, 2400.00m),
            Item(2, "Rent", BudgetItemKind.Bill, 850.00m, 850.00m),
            Item(3, "Electric", BudgetItemKind.Bill, 120.00m, 113.42m),
            Item(4, "Internet", BudgetItemKind.Bill, 65.00m, 65.00m),
            Item(5, "Car insurance", BudgetItemKind.Bill, 98.50m, 0m),
            Item(6, "Groceries", BudgetItemKind.SpendingLimit, 400.00m, 212.87m),
            Item(7, "Gas", BudgetItemKind.SpendingLimit, 120.00m, 47.10m),
            Item(8, "Eating out", BudgetItemKind.SpendingLimit, 80.00m, 91.25m));
    }

    private static BudgetItem Item(int id, string name, BudgetItemKind kind, decimal planned, decimal actual) =>
        new() { Id = id, Name = name, Kind = kind, Planned = planned, Actual = actual, SortOrder = id };
}
