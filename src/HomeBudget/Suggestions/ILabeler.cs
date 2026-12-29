namespace HomeBudget.Suggestions;

/// <param name="Text">What the bank wrote.</param>
/// <param name="Seen">How often and for how much, in words.</param>
/// <param name="Name">The bank service's own guess at a name.</param>
/// <param name="Again">Someone asked for another try, so the same answer isn't wanted.</param>
public record LabelQuestion(string Text, string Seen, string? Name, bool Again);

public record LabelAnswer(string Payee, string Category, bool IsBill);

/// <param name="Text">What the bank wrote.</param>
/// <param name="Bills">What was due around then, in words.</param>
public record RuleQuestion(string Text, decimal Amount, DateOnly Date, IReadOnlyList<string> Bills);

/// <param name="Bill">Which of the bills it is, counted from 0. Null when it's none of them.</param>
/// <param name="Words">The part of the bank's text to look for next time.</param>
public record RuleAnswer(int? Bill, string Words);

/// <summary>Names a payee and picks a category. The rest of the app doesn't know which AI does it.</summary>
public interface ILabeler
{
    /// <summary>False when no AI is set up. Everything else works without it.</summary>
    bool IsOn { get; }

    /// <summary>Makes sure it can answer, which the first time can mean a long download.</summary>
    /// <param name="progress">Told how far along it is, in words.</param>
    Task PrepareAsync(Action<string> progress, CancellationToken stop);

    /// <summary>Null when the answer can't be used.</summary>
    Task<LabelAnswer?> AskAsync(LabelQuestion question, IReadOnlyList<string> categories, CancellationToken stop);

    /// <summary>Which bill a payment was for, and what a rule could look for. Null when the answer can't be used.</summary>
    Task<RuleAnswer?> AskForRuleAsync(RuleQuestion question, CancellationToken stop);
}

/// <summary>The AI can't be reached right now. Worth trying again later.</summary>
public class LabelerProblem(string message) : Exception(message);
