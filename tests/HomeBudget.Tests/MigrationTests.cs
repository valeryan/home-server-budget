using HomeBudget.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace HomeBudget.Tests;

/// <summary>What was saved before a change must still be there after it.</summary>
public class MigrationTests
{
    [Fact]
    public void Spending_limits_and_answers_from_before_become_funds_and_answers()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new BudgetDb(new DbContextOptionsBuilder<BudgetDb>().UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();
        migrator.Migrate("AccountsChosen");
        Add(connection, "Accounts", ("Id", 1), ("Name", "Checking"), ("Type", "Checking"), ("Use", "Budgeted"));
        Add(connection, "Categories", ("Id", 1), ("Name", "Groceries"));
        Add(connection, "RecurringItems", ("Id", 1), ("Name", "Food"), ("Kind", "SpendingLimit"), ("FromAccountId", 1), ("CategoryId", 1));
        Add(connection, "RecurringItems", ("Id", 2), ("Name", "Rent"), ("Kind", "Bill"), ("FromAccountId", 1), ("CategoryId", 1));
        Add(connection, "Rules", ("Id", 1), ("Name", "Corner Market"), ("Type", "Expense"), ("CategoryId", 1), ("SpendingLimitId", 1));
        Add(connection, "NotRecurring", ("Id", 1), ("Key", "1|out|CORNER MARKET|"));

        migrator.Migrate();

        Assert.Equal([ItemKind.SpendingFund, ItemKind.Bill], db.RecurringItems.OrderBy(item => item.Id).Select(item => item.Kind));
        Assert.Equal(1, db.Rules.Single().SpendingFundId);
        Assert.Equal(("1|out|CORNER MARKET|", PatternKind.NotRecurring), db.PatternAnswers.AsEnumerable().Select(answer => (answer.Key, answer.Kind)).Single());

        migrator.Migrate("AccountsChosen");
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT (SELECT Kind FROM RecurringItems WHERE Id = 1) || ' ' || (SELECT SpendingLimitId FROM Rules) || ' ' || (SELECT \"Key\" FROM NotRecurring)";
        Assert.Equal("SpendingLimit 1 1|out|CORNER MARKET|", command.ExecuteScalar());
    }

    [Fact]
    public void The_live_apps_database_loses_only_the_old_connection()
    {
        // A file with foreign keys on, like the real one, because SQLite makes whole tables again for some changes.
        var folder = Directory.CreateTempSubdirectory("home-budget-");
        try
        {
            using var connection = new SqliteConnection($"Data Source={Path.Combine(folder.FullName, "budget.db")};Pooling=False;Foreign Keys=True");
            connection.Open();
            using var db = new BudgetDb(new DbContextOptionsBuilder<BudgetDb>().UseSqlite(connection).Options);
            var migrator = db.GetService<IMigrator>();
            // Where the live app is.
            migrator.Migrate("Investments");
            Add(connection, "BankConnections", ("Id", 3), ("ProtectedSecret", "kept"), ("RequestDay", "2026-12-28"));
            Add(connection, "Accounts", ("Id", 1), ("Name", "Checking"), ("Type", "Checking"), ("Use", "Budgeted"), ("BalanceDate", "2026-12-28"));
            Add(connection, "Accounts", ("Id", 2), ("Name", "Savings"), ("Type", "Savings"), ("Use", "BalanceOnly"), ("BalanceDate", "2026-12-28"));
            Add(connection, "BankAccounts", ("Id", 1), ("ExternalId", "C"), ("Name", "Checking"), ("AccountId", 1), ("Balance", 100000), ("LoadedThrough", "2026-12-28"));
            Add(connection, "BankAccounts", ("Id", 2), ("ExternalId", "S"), ("Name", "Savings"), ("AccountId", 2));
            Add(connection, "BankAccounts", ("Id", 3), ("ExternalId", "X"), ("Name", "Not used"));
            Add(connection, "Categories", ("Id", 1), ("Name", "Groceries"));
            Add(connection, "Payees", ("Id", 1), ("Name", "Corner Market"));
            Add(connection, "Rules", ("Id", 1), ("Name", "Market"), ("Contains", "CORNER MARKET"), ("Type", "Expense"), ("CategoryId", 1), ("PayeeId", 1));
            Add(connection, "Transactions", ("Id", 1), ("Date", "2026-12-20"), ("Amount", 2000), ("FromAccountId", 1), ("PayeeId", 1));
            Add(connection, "SplitLines", ("Id", 1), ("TransactionId", 1), ("Amount", 2000), ("CategoryId", 1));
            Add(connection, "Transactions", ("Id", 2), ("Date", "2026-12-21"), ("Amount", 5000), ("FromAccountId", 1), ("ToAccountId", 2));
            Add(connection, "BankTransactions", ("Id", 1), ("BankAccountId", 1), ("ExternalId", "T1"), ("Date", "2026-12-20"), ("Amount", -2000), ("Description", "CORNER MARKET"), ("TransactionId", 1), ("RuleId", 1));
            Add(connection, "BankTransactions", ("Id", 2), ("BankAccountId", 1), ("ExternalId", "T2"), ("Date", "2026-12-21"), ("Amount", -5000), ("Description", "TRANSFER"), ("TransactionId", 2));
            Add(connection, "BankTransactions", ("Id", 3), ("BankAccountId", 2), ("ExternalId", "T3"), ("Date", "2026-12-21"), ("Amount", 5000), ("Description", "TRANSFER"), ("TransactionId", 2));
            Add(connection, "BankTransactions", ("Id", 4), ("BankAccountId", 1), ("ExternalId", "T4"), ("Date", "2026-12-22"), ("Amount", -700), ("Description", "KIOSK"));
            Add(connection, "Receipts", ("Id", 1), ("AddedOn", "2026-12-20"), ("State", "Used"), ("BankTransactionId", 1));
            Add(connection, "EmailConnections", ("Id", 1), ("Host", "mail"), ("Address", "a"), ("ProtectedPassword", "b"));

            migrator.Migrate();

            Assert.Empty(db.BankConnections);
            Assert.Equal([("C", 1, true, null), ("S", 2, true, null), ("X", null, true, (int?)null)], db.BankAccounts.OrderBy(a => a.Id).AsEnumerable().Select(a => (a.ExternalId, a.AccountId, a.IsMissing, a.ConnectionId)));
            Assert.Equal([("T1", 1, 1), ("T2", 2, null), ("T3", 2, null), ("T4", (int?)null, (int?)null)], db.BankTransactions.OrderBy(b => b.Id).AsEnumerable().Select(b => (b.ExternalId, b.TransactionId, b.RuleId)));
            Assert.Equal((1, 1, 1, 1), (db.SplitLines.Count(), db.Receipts.Count(r => r.BankTransactionId == 1), db.Rules.Count(), db.EmailConnections.Count()));
            Assert.Equal(1000m, db.BankAccounts.Single(a => a.Id == 1).Balance);
            Assert.False(db.Database.HasPendingModelChanges());
            using var check = connection.CreateCommand();
            check.CommandText = "SELECT (SELECT COUNT(*) FROM pragma_foreign_key_check) || (SELECT * FROM pragma_integrity_check)";
            Assert.Equal("0ok", check.ExecuteScalar());
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void Banks_connected_through_plaid_keep_their_accounts()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        connection.Open();
        using var db = new BudgetDb(new DbContextOptionsBuilder<BudgetDb>().UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();
        migrator.Migrate("LabelVersions");
        foreach (var (id, item) in new[] { (1, "item-1"), (2, "item-2") })
        {
            Add(connection, "BankConnections", ("Id", id), ("ProtectedSecret", "kept"), ("Service", "Plaid"), ("ItemId", item), ("RequestDay", "2026-12-28"));
            Add(connection, "BankAccounts", ("Id", id), ("ExternalId", $"A{id}"), ("Name", "Checking"), ("ConnectionId", id));
        }
        Add(connection, "PlaidSignIns", ("Id", 1), ("ProtectedLinkToken", "t"), ("Started", "2026-12-28 12:00:00+00:00"), ("ConnectionId", 2));

        migrator.Migrate();

        Assert.Equal([("item-1", "A1", false), ("item-2", "A2", false)], db.BankConnections.Include(c => c.Accounts).OrderBy(c => c.Id).AsEnumerable().Select(c => (c.ItemId, c.Accounts.Single().ExternalId, c.Accounts.Single().IsMissing)));
        Assert.Equal(2, db.PlaidSignIns.Single().ConnectionId);
    }

    /// <summary>A row as an older version wrote it, with something plain in every other column that needs a value.</summary>
    private static void Add(SqliteConnection connection, string table, params (string Column, object Value)[] values)
    {
        var row = values.ToDictionary(value => value.Column, value => value.Value);
        using (var columns = connection.CreateCommand())
        {
            columns.CommandText = $"SELECT name, type FROM pragma_table_info('{table}') WHERE \"notnull\" = 1 AND dflt_value IS NULL";
            using var reader = columns.ExecuteReader();
            while (reader.Read()) row.TryAdd(reader.GetString(0), reader.GetString(1) == "TEXT" ? "" : 0);
        }
        using var command = connection.CreateCommand();
        command.CommandText = $"INSERT INTO \"{table}\" ({string.Join(", ", row.Keys.Select(name => $"\"{name}\""))}) VALUES ({string.Join(", ", row.Keys.Select((_, i) => $"$v{i}"))})";
        foreach (var (value, i) in row.Values.Select((value, i) => (value, i))) command.Parameters.AddWithValue($"$v{i}", value);
        command.ExecuteNonQuery();
    }
}
