namespace HomeBudget.Rules;

public static class RuleText
{
    /// <summary>Ignores capitals and extra spaces, which banks change from one day to the next.</summary>
    public static string Clean(string? text) =>
        string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    /// <summary>
    /// The part of a description likely to be there next time. Store numbers, dates and card numbers change, so
    /// it's the longest run of words without a digit. The tidy payee name wins when the description has it.
    /// </summary>
    public static string Suggest(string description, string? payee)
    {
        if (Clean(payee) is { Length: >= 4 } name && Clean(description).Contains(name) && !name.Any(char.IsDigit)) return name;

        var best = "";
        var run = new List<string>();
        foreach (var word in Clean(description).Split(' ').Append("0"))
        {
            if (!word.Any(char.IsDigit))
            {
                run.Add(word);
                continue;
            }
            var text = string.Join(' ', run);
            if (text.Count(char.IsLetter) > best.Count(char.IsLetter)) best = text;
            run.Clear();
        }
        return best.Count(char.IsLetter) >= 4 ? best : Clean(description);
    }
}
