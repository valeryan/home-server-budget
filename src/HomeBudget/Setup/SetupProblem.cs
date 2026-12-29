namespace HomeBudget.Setup;

/// <summary>A reason something can't be saved, written for the person who tried.</summary>
public class SetupProblem(string message) : Exception(message);
