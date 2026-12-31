using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace HomeBudget.Data;

public class BudgetDb(DbContextOptions<BudgetDb> options) : IdentityUserContext<IdentityUser>(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<KnownBalance> Balances => Set<KnownBalance>();
    public DbSet<InvestmentPlan> InvestmentPlans => Set<InvestmentPlan>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Payee> Payees => Set<Payee>();
    public DbSet<RecurringItem> RecurringItems => Set<RecurringItem>();
    public DbSet<Transaction> Transactions => Set<Transaction>();
    public DbSet<BankConnection> BankConnections => Set<BankConnection>();
    public DbSet<PlaidClient> PlaidClients => Set<PlaidClient>();
    public DbSet<PlaidSignIn> PlaidSignIns => Set<PlaidSignIn>();
    public DbSet<BankAccount> BankAccounts => Set<BankAccount>();
    public DbSet<BankTransaction> BankTransactions => Set<BankTransaction>();
    public DbSet<Rule> Rules => Set<Rule>();
    public DbSet<Label> Labels => Set<Label>();
    public DbSet<PatternAnswer> PatternAnswers => Set<PatternAnswer>();
    public DbSet<SplitLine> SplitLines => Set<SplitLine>();
    public DbSet<EmailConnection> EmailConnections => Set<EmailConnection>();
    public DbSet<GoogleClient> GoogleClients => Set<GoogleClient>();
    public DbSet<DriveConnection> DriveConnections => Set<DriveConnection>();
    public DbSet<RecoveryKey> RecoveryKeys => Set<RecoveryKey>();
    public DbSet<Invite> Invites => Set<Invite>();
    public DbSet<ProfilePicture> ProfilePictures => Set<ProfilePicture>();
    public DbSet<Receipt> Receipts => Set<Receipt>();
    public DbSet<ReceiptPhoto> ReceiptPhotos => Set<ReceiptPhoto>();

    /// <summary>Not money, so it isn't rounded to cents. Lenders and tax offices use up to three decimals.</summary>
    private static readonly ValueConverter<decimal?, long?> Rate = new(percent => (long?)decimal.Round(percent!.Value * 1000m), stored => stored / 1000m);

    protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
    {
        // SQLite has no decimal type. Whole cents keep money exact and let the database add it up.
        configuration.Properties<decimal>().HaveConversion<CentsConverter>();
        configuration.Properties<AccountType>().HaveConversion<string>();
        configuration.Properties<AccountUse>().HaveConversion<string>();
        configuration.Properties<BudgetLength>().HaveConversion<string>();
        configuration.Properties<MoneyType>().HaveConversion<string>();
        configuration.Properties<ItemKind>().HaveConversion<string>();
        configuration.Properties<PatternKind>().HaveConversion<string>();
        configuration.Properties<ReceiptState>().HaveConversion<string>();
        configuration.Properties<Budgeting.Repeats>().HaveConversion<string>();
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<Account>(account =>
        {
            account.Property(a => a.Name).UseCollation("NOCASE");
            account.HasIndex(a => a.Name).IsUnique();
            account.Property(a => a.InterestRate).HasConversion(Rate);
            account.HasOne(a => a.Investment).WithOne().HasForeignKey<InvestmentPlan>(plan => plan.AccountId);
        });
        builder.Entity<InvestmentPlan>().HasMany(plan => plan.Loans).WithOne().HasForeignKey(loan => loan.AccountId);
        builder.Entity<KnownBalance>().HasKey(known => new { known.AccountId, known.Date });
        builder.Entity<BudgetDates>().HasIndex(dates => new { dates.AccountId, dates.Start }).IsUnique();

        builder.Entity<Category>(category =>
        {
            category.Property(c => c.Name).UseCollation("NOCASE");
            category.HasIndex(c => new { c.IsIncome, c.Name }).IsUnique();
        });
        builder.Entity<Payee>(payee =>
        {
            payee.Property(p => p.Name).UseCollation("NOCASE");
            payee.HasIndex(p => p.Name).IsUnique();
        });

        builder.Entity<RecurringTerms>(terms =>
        {
            terms.HasIndex(t => new { t.RecurringItemId, t.From }).IsUnique();
            terms.ComplexProperty(t => t.Schedule);
        });
        builder.Entity<FundCategory>(more =>
        {
            more.HasKey(m => new { m.RecurringItemId, m.CategoryId });
            more.HasOne<RecurringItem>().WithMany(item => item.MoreCategories).HasForeignKey(m => m.RecurringItemId);
        });
        builder.Entity<ServiceExtra>().HasOne<RecurringItem>().WithMany(item => item.Extras).HasForeignKey(extra => extra.RecurringItemId);
        builder.Entity<OneTimeChange>().HasIndex(change => new { change.RecurringItemId, change.Scheduled }).IsUnique();
        builder.Entity<Transaction>().HasIndex(transaction => transaction.Date);

        builder.Entity<BankAccount>(account =>
        {
            account.HasIndex(a => a.ExternalId).IsUnique();
            account.HasOne(a => a.Connection).WithMany(c => c.Accounts).HasForeignKey(a => a.ConnectionId);
            account.HasOne(a => a.Account).WithOne(a => a.BankAccount).HasForeignKey<BankAccount>(a => a.AccountId);
        });
        builder.Entity<BankConnection>().HasIndex(c => c.ItemId).IsUnique();
        builder.Entity<BankTransaction>(bank =>
        {
            bank.HasIndex(b => new { b.BankAccountId, b.ExternalId }).IsUnique();
            // One recorded transaction can't stand for two on the same account.
            bank.HasIndex(b => new { b.TransactionId, b.BankAccountId }).IsUnique();
        });

        builder.Entity<Receipt>(receipt =>
        {
            receipt.HasOne(r => r.Photo).WithOne().HasForeignKey<ReceiptPhoto>(photo => photo.ReceiptId);
            receipt.HasOne(r => r.Transaction).WithMany(t => t.OwnReceipts).HasForeignKey(r => r.TransactionId);
            receipt.HasOne(r => r.BankTransaction).WithMany(b => b.Receipts).HasForeignKey(r => r.BankTransactionId);
        });
        builder.Entity<ReceiptLine>().Property(line => line.TaxRate).HasConversion(Rate);
        builder.Entity<ProfilePicture>().HasOne<IdentityUser>().WithOne().HasForeignKey<ProfilePicture>(picture => picture.UserId);
        builder.Entity<Invite>().HasIndex(invite => invite.TokenHash).IsUnique();
        builder.Entity<Label>().HasIndex(label => label.Text).IsUnique();
        builder.Entity<PatternAnswer>().HasIndex(answer => answer.Key).IsUnique();

        // Deleting something never takes history with it. Only the parts of a record go with the record.
        foreach (var key in builder.Model.GetEntityTypes().SelectMany(type => type.GetForeignKeys()))
        {
            var isPart = key.DeclaringEntityType.ClrType == typeof(BudgetDates)
                || key.DeclaringEntityType.ClrType == typeof(KnownBalance)
                || key.DeclaringEntityType.ClrType == typeof(InvestmentPlan)
                || key.DeclaringEntityType.ClrType == typeof(InvestmentLoan)
                || key.DeclaringEntityType.ClrType == typeof(PlaidSignIn)
                || key.DeclaringEntityType.ClrType == typeof(RecurringTerms)
                || key.DeclaringEntityType.ClrType == typeof(OneTimeChange)
                || key.DeclaringEntityType.ClrType == typeof(ServiceExtra)
                || (key.DeclaringEntityType.ClrType == typeof(FundCategory) && key.PrincipalEntityType.ClrType == typeof(RecurringItem))
                || key.PrincipalEntityType.ClrType == typeof(Receipt)
                || (key.DeclaringEntityType.ClrType == typeof(SplitLine) && key.PrincipalEntityType.ClrType == typeof(Transaction));
            var isLogin = key.PrincipalEntityType.ClrType == typeof(IdentityUser);
            // What the AI guessed can lose its category. A receipt can lose what it was for, and then someone is asked again.
            if (key.PrincipalEntityType.ClrType == typeof(BankConnection) && !isPart) key.DeleteBehavior = DeleteBehavior.SetNull;
            else if (!isPart && key.DeclaringEntityType.ClrType is var type && (type == typeof(Label) || type == typeof(Receipt) || type == typeof(ReceiptLine))) key.DeleteBehavior = DeleteBehavior.SetNull;
            else if (!isPart && !isLogin) key.DeleteBehavior = DeleteBehavior.Restrict;
        }
    }
}
