namespace HomeBudget.Suggestions;

/// <param name="Text">What the bank wrote.</param>
/// <param name="Seen">How often and for how much, in words.</param>
/// <param name="Name">The bank service's own guess at a name.</param>
/// <param name="Again">Someone asked for another try, so the same answer isn't wanted.</param>
public record LabelQuestion(string Text, string Seen, string? Name, bool Again);

public record LabelAnswer(string Payee, string Category, bool IsBill);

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
}

/// <summary>The AI can't be reached right now. Worth trying again later.</summary>
public class LabelerProblem(string message) : Exception(message);
