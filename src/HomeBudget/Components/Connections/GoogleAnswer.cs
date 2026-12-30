namespace HomeBudget.Components.Connections;

/// <summary>What to say when someone comes back from Google. The address only ever holds one of these words.</summary>
public static class GoogleAnswer
{
    public static string? Problem(string? answer) => answer switch
    {
        "failed" => "Google sign-in didn't finish. Try again.",
        "unknown" => "That Google account isn't added to a login here. Log in with your password, then add it on your Profile page.",
        "locked" => "That login is locked after five wrong passwords. Wait 15 minutes, then try again.",
        "taken" => "That Google account is already added to another login here.",
        "again" => "That took too long, so Google has to check again. Press Continue with Google.",
        "password" => "Set a password first, so you can still log in.",
        _ => null,
    };

    public static string? Done(string? answer) => answer switch
    {
        "added" => "Your Google account is added. You can log in with it now.",
        "removed" => "Your Google account is removed.",
        _ => null,
    };
}
