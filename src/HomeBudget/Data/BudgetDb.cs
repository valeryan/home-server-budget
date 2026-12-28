using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Data;

public class BudgetDb(DbContextOptions<BudgetDb> options) : IdentityUserContext<IdentityUser>(options)
{
    public DbSet<Budget> Budgets => Set<Budget>();
    public DbSet<BudgetLine> Lines => Set<BudgetLine>();
    public DbSet<BankTransaction> Transactions => Set<BankTransaction>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
    {
        // SQLite has no decimal type. Whole cents keep money exact and let the database add it up.
        configuration.Properties<decimal>().HaveConversion<CentsConverter>();
        configuration.Properties<LineKind>().HaveConversion<string>();
        configuration.Properties<Account>().HaveConversion<string>();
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<Budget>().HasIndex(budget => budget.Start).IsUnique();
        builder.Entity<BankTransaction>()
            .HasOne(transaction => transaction.Line)
            .WithMany(line => line.Transactions)
            .OnDelete(DeleteBehavior.SetNull);
        builder.Entity<BankTransaction>()
            .HasOne<BudgetLine>()
            .WithMany()
            .HasForeignKey(transaction => transaction.SuggestedLineId)
            .OnDelete(DeleteBehavior.SetNull);
    }
}
