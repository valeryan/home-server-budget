using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Spending;
using Microsoft.EntityFrameworkCore;

namespace HomeBudget.Suggestions;

/// <summary>
/// Has the AI name whatever no rule sorts, in the background, so a suggestion is waiting before anyone looks. Asks once
/// for each thing the bank writes, not once for each transaction.
/// </summary>
public class Labeling(IDbContextFactory<BudgetDb> databases, ILabeler labeler, BudgetChanges changes, ILogger<Labeling> log) : BackgroundService
{
    private static readonly TimeSpan BetweenUpdates = TimeSpan.FromSeconds(4), BeforeTryingAgain = TimeSpan.FromMinutes(5);

    /// <summary>Goes up when the instructions change enough that everything is worth asking again.</summary>
    public const int Version = 1;

    private readonly SemaphoreSlim wake = new(1, 1);
    private readonly HashSet<string> again = [];
    private HashSet<string> left = [], improving = [];

    public bool IsOn => labeler.IsOn;

    /// <summary>How many it still has to look at.</summary>
    public int Left => left.Count;

    /// <summary>What it's waiting for, in words. Null when it's fine.</summary>
    public string? Problem { get; private set; }

    /// <summary>Whether there is nothing to show for it yet. One that only gets a better answer keeps the old one until then.</summary>
    public bool IsBusyWith(string text) => left.Contains(text) && !improving.Contains(text);

    /// <summary>Forgets an answer and asks for another.</summary>
    public async Task AskAgainAsync(string text)
    {
        lock (again) again.Add(text);
        improving = [.. improving.Where(other => other != text)];
        left = [.. left, text];
        await using (var db = await databases.CreateDbContextAsync()) await db.Labels.Where(label => label.Text == text).ExecuteDeleteAsync();
        changes.Announce();
    }

    /// <summary>
    /// Which bill a bank transaction was for and the text to look for next time. The AI only picks: a bill far from the
    /// amount or words the bank didn't write aren't used, and the rest of a rule is worked out from the history.
    /// </summary>
    public async Task<(Occurrence? Due, string Text)> SuggestRuleAsync(BankTransaction bank, IReadOnlyList<Occurrence> due, CancellationToken stop)
    {
        var usual = RuleText.Suggest(bank.Description, bank.Payee);
        var amount = Math.Abs(bank.Amount);
        due = [.. due.Take(25)];
        var answer = await labeler.AskForRuleAsync(new(bank.Description, amount, bank.Date, [.. due.Select(one => $"{one.Item.Name}, {Show.Money(one.Amount)}, due {Show.Day(one.Date)}")]), stop);
        var picked = answer?.Bill is { } number ? due[number] : null;
        if (picked is not null && Math.Abs(picked.Amount - amount) > picked.Amount * 0.5m) picked = null;
        var words = RuleText.Clean(answer?.Words);
        var isGood = words.Count(char.IsLetter) >= 3 && RuleText.Clean(bank.Description).Contains(words) && (usual.Contains(words) || words.Contains(usual))
            && !words.Split(' ').Any(word => word.Count(char.IsDigit) >= 4);
        return (picked, isGood ? words : usual);
    }

    /// <summary>What the AI would call something, asked for right away.</summary>
    public async Task<(string Payee, Category Category)?> NameAsync(BankTransaction bank, IEnumerable<Category> categories, CancellationToken stop)
    {
        List<Category> open = [.. categories.Where(c => c is { IsIncome: false, IsRetired: false })];
        return await labeler.AskAsync(new(bank.Description, "Seen once.", bank.Payee, false), [.. open.Select(c => c.Name)], stop) is { } answer
            ? (answer.Payee, open.First(c => c.Name == answer.Category)) : null;
    }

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
                    log.LogWarning("The AI couldn't be used: {Problem}", problem.Message);
                    Tell($"{problem.Message} It will be tried again in a few minutes.");
                }
                catch (Exception problem) when (problem is not OperationCanceledException)
                {
                    log.LogError(problem, "The AI suggestions stopped");
                    Tell("Something went wrong with the AI. It will be tried again in a few minutes.");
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

    /// <summary>Goes through everything that has no label yet, and then what was labeled with older instructions. Nothing a person saved is changed.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        List<Category> categories;
        List<Pattern> open;
        HashSet<string> had;
        await using (var db = await databases.CreateDbContextAsync(stop))
        {
            var data = await SpendingData.LoadAsync(db);
            categories = [.. data.Categories.Where(c => c is { IsIncome: false, IsRetired: false })];
            had = Answered(data).Select(label => label.Text).ToHashSet();
            open = categories.Count == 0 ? [] : Open(data);
        }
        (improving, left) = ([.. open.Select(pattern => pattern.Text).Where(had.Contains)], [.. open.Select(pattern => pattern.Text)]);
        if (open.Count == 0) return;

        await labeler.PrepareAsync(Tell, stop);
        Tell(null);
        var told = DateTime.UtcNow;
        foreach (var pattern in open)
        {
            bool isAgain;
            lock (again) isAgain = again.Remove(pattern.Text);
            var answer = await labeler.AskAsync(new(pattern.Last.Description, pattern.Reason, pattern.Last.Payee, isAgain), [.. categories.Select(c => c.Name)], stop);
            await using (var db = await databases.CreateDbContextAsync(stop))
            {
                var label = await db.Labels.SingleOrDefaultAsync(l => l.Text == pattern.Text, stop) ?? db.Labels.Add(new Label { Text = pattern.Text }).Entity;
                var category = categories.Find(c => c.Name == answer?.Category)?.Id;
                // It may have been deleted or merged while the AI was thinking.
                var isThere = category is not null && await db.Categories.AnyAsync(c => c.Id == category, stop);
                label.Version = Version;
                // No answer this time is no reason to lose the one there is.
                if (isThere || label.CategoryId is null) (label.Payee, label.CategoryId, label.IsBill, label.Failed) = (answer?.Payee, isThere ? category : null, answer?.IsBill ?? false, answer is null);
                await db.SaveChangesAsync(stop);
            }
            left = [.. left.Where(text => text != pattern.Text)];
            if (left.Count > 0 && DateTime.UtcNow - told < BetweenUpdates) continue;
            told = DateTime.UtcNow;
            changes.Announce();
        }
    }

    /// <summary>A label without a category lost it when the category was deleted.</summary>
    private static IEnumerable<Label> Answered(SpendingData data) => data.Labels.Where(label => label.Failed || label.CategoryId is not null);

    /// <summary>What needs a label, with what waits for review first.</summary>
    private static List<Pattern> Open(SpendingData data)
    {
        var had = Answered(data).ToDictionary(label => label.Text, label => label.Version);
        var rules = data.Rules.Where(rule => !rule.IsOff).ToList();
        return [.. Patterns.Find(data)
            .Where(pattern => pattern is { IsMoneyIn: false, Other: null } && !RuleText.IsTransferOut(pattern.Last.Description) && !(had.TryGetValue(pattern.Text, out var version) && version >= Version)
                && pattern.Seen.Any(bank => bank.Transaction is null && !rules.Exists(rule => Matcher.Fits(rule, bank))))
            .GroupBy(pattern => pattern.Text).Select(group => group.MaxBy(pattern => pattern.Seen.Count)!)
            .OrderBy(pattern => had.ContainsKey(pattern.Text)).ThenByDescending(pattern => pattern.Seen.Any(SpendingData.IsForReview)).ThenByDescending(pattern => pattern.Last.Date)];
    }
}
