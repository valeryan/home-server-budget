namespace HomeBudget.Setup;

/// <summary>A reason something can't be saved, written for the person who tried.</summary>
/// <param name="about">The name of the value it's about, when it's about one.</param>
/// <param name="at">Which one of a list that value belongs to, counted from zero.</param>
public class SetupProblem(string message, string? about = null, int? at = null) : Exception(message)
{
    public string? Field => about;
    public int? At => at;
}
