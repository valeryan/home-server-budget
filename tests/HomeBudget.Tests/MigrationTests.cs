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
    public void Accounts_from_before_several_banks_belong_to_the_connection_there_was()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new BudgetDb(new DbContextOptionsBuilder<BudgetDb>().UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();
        migrator.Migrate("Investments");
        Add(connection, "BankConnections", ("Id", 3), ("ProtectedSecret", "kept"), ("RequestDay", "2026-12-28"));
        Add(connection, "BankAccounts", ("Id", 1), ("ExternalId", "C"), ("Name", "Checking"));

        migrator.Migrate();

        var kept = db.BankConnections.Include(c => c.Accounts).Single();
        Assert.Equal((BankService.SimpleFin, "kept", "C"), (kept.Service, kept.ProtectedSecret, Assert.Single(kept.Accounts).ExternalId));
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
