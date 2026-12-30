using System.Globalization;
using System.Text.RegularExpressions;

namespace HomeBudget.Rules;

public static partial class RuleText
{
    /// <summary>
    /// Ignores capitals, extra spaces and the slash some banks put wherever a line was full. All of them change from
    /// one day to the next.
    /// </summary>
    public static string Clean(string? text) =>
        string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Where(word => word != "/")).ToUpperInvariant();

    /// <summary>
    /// The part of a description likely to be there next time: who it was, without the bank's own wording, the store
    /// number, the street or the card. The tidy payee name wins when the description starts with it.
    /// </summary>
    public static string Suggest(string description, string? payee)
    {
        // Columns are padded with spaces, so a wide gap is where the name ends. A slash inside one means nothing.
        var text = SlashPattern().Replace(description.ToUpperInvariant(), " ").Trim();
        for (var length = 0; length != text.Length;)
        {
            length = text.Length;
            text = WordingPattern().Replace(text, "");
        }
        if (text.Count(char.IsLetter) < 4) text = description;

        // What the other account ends in is the only thing that tells one transfer from another.
        if (AccountPattern().Match(Clean(text)) is { Success: true } account && !IsReference(Clean(text), account)) return Clean(text)[..(account.Index + account.Length)];

        // With nothing left out, a short note such as "Withdrawal Boat" is safer whole than as "Boat".
        if (!text.Any(char.IsDigit) && !text.Trim().Contains("  ")) return Clean(text.Count(char.IsLetter) < 12 ? description : text);

        if (Clean(payee) is { Length: >= 4 } name && Clean(text).StartsWith(name) && !name.Split(' ')[^1].Any(char.IsDigit)) return name;

        var found = "";
        foreach (Match part in WordPattern().Matches(text))
        {
            // A few characters after a star are an order number, even without a digit.
            var word = OrderPattern().Replace(part.Value, "$1");
            var isEnough = found.Count(char.IsLetter) >= 4;
            if (isEnough && (part.Index > 0 && GapBefore(text, part.Index) || word == "-")) break;
            if (word.Any(char.IsDigit))
            {
                if (isEnough) break;
                // A store number can be stuck to the name.
                var letters = OrderPattern().Replace(string.Concat(word.TakeWhile(letter => !char.IsDigit(letter))), "$1").TrimEnd('#', '*', '-', '+');
                if (letters.Count(char.IsLetter) >= 4) return Clean(letters);
                if (found.Length > 0) break;
                continue;
            }
            found = found.Length == 0 ? word : $"{found} {word}";
        }
        found = found.TrimEnd(' ', '-', '.', ',', ':', '*', '#');
        return found.Count(char.IsLetter) >= 3 && Clean(description).Contains(found) ? found : Clean(description);
    }

    /// <summary>The same words as a name, such as "Bank of Example" for "BANK OF EXAMPLE".</summary>
    public static string Readable(string text) => string.Join(' ', Clean(text).ToLowerInvariant().Split(' ')
        .Select((word, i) => i > 0 && word is ("of" or "the" or "and" or "for" or "in" or "at") ? word : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(word)));

    /// <summary>Who the bank's own words name, for when nothing better does. Null for a transfer, a check, a fee, cash or a note, which name nobody.</summary>
    public static string? NameIn(string description)
    {
        var all = Clean(description);
        if (PaymentService(null, all) is { } service) return service;
        if (AccountPattern().Match(all) is { Success: true } account && !IsReference(all, account) || TransferPattern().IsMatch(all) || CostPattern().IsMatch(all)) return null;
        if (NotePattern().IsMatch(all) && !all.Any(char.IsDigit) && !description.Trim().Contains("  ")) return null;

        var text = Suggest(description, null);
        for (var length = 0; length != text.Length;)
        {
            length = text.Length;
            text = WordingPattern().Replace(text, "");
        }
        if (text.Split(' ').Where(word => !word.Any(char.IsDigit) && !BankWordPattern().IsMatch(word)).Sum(word => word.Count(char.IsLetter)) < 3) return null;

        // Banks pass on 16 letters of a company's name, so a lone letter right at the end is the start of a word that was cut.
        if (text.Length == 16 && text[^2] == ' ' && char.IsLetter(text[^1]) && text[^3] != '&') text = text[..^2];
        return Readable(text);
    }

    /// <summary>A service that pays many different companies, such as PayPal. The bank then doesn't say who the money was for. Null when it's anything else.</summary>
    public static string? PaymentService(string? payee, string text) => ServicePattern().Match(Clean(payee) is { Length: > 0 } name ? name : Clean(text)) is { Success: true } found
        ? found.Value[..3] switch { "PAY" => "PayPal", "VEN" => "Venmo", "CAS" => "Cash App", "ZEL" => "Zelle", _ => "Privacy.com" } : null;

    /// <summary>The digits after the X's in a hidden account number, such as "XXXX1234". Null if there isn't one.</summary>
    public static string? AccountEnding(string text) =>
        AccountPattern().Match(text.ToUpperInvariant()) is { Success: true } found ? found.Value.TrimStart('X') : null;

    /// <summary>A move to or from an account number, which is the person's own even when that account isn't connected here.</summary>
    public static bool IsOwnMove(string description) => Clean(description) is var all && AccountEnding(all) is not null && TransferPattern().IsMatch(all);

    /// <summary>Money sent to an account, even when the bank leaves out its number. One through a service such as Zelle can pay anybody.</summary>
    public static bool IsTransferOut(string description) => IsOwnMove(description) || Clean(description) is var all && TransferOutPattern().IsMatch(all) && PaymentService(null, all) is null;

    /// <summary>A hidden number as long as a card's is often only the payment's own, unless the words before it say where the money went.</summary>
    private static bool IsReference(string text, Match number) => number.Value.TakeWhile(letter => letter == 'X').Count() >= 12 && !ToPattern().IsMatch(text[..number.Index]);

    /// <summary>Money coming in that may have been theirs already, or the bank's: a transfer, a note on one, or cover for a shortfall.</summary>
    public static bool MayBeOwnMoney(string description) => Clean(description) is var all
        && (TransferPattern().IsMatch(all) || NotePattern().IsMatch(all) && all.Split(' ').Any(word => !BankWordPattern().IsMatch(word) && !word.Any(char.IsDigit)) && !all.Any(char.IsDigit) && !description.Trim().Contains("  "));

    /// <summary>Money that went to a debt or to someone's account at another bank, going by the bank's words.</summary>
    public static bool IsMove(string description) => IsTransferOut(description) || DebtPattern().IsMatch(Clean(description)) && !Clean(description).StartsWith("ATM ") && !Clean(description).Contains(" ATM ");

    /// <summary>What to call such a move, because the bank's own words are hard to read. Null for anything else.</summary>
    public static string? MoveName(string description, bool isMoneyIn) =>
        IsOwnMove(description) ? $"Transfer {(isMoneyIn ? "from" : "to")} account ending in {AccountEnding(description)}" : null;

    private static bool GapBefore(string text, int index) => index > 1 && text[index - 1] == ' ' && text[index - 2] == ' ';

    [GeneratedRegex(@"\s/\s")]
    private static partial Regex SlashPattern();

    /// <summary>How a bank says what kind of payment it was, and what card readers put before a shop's name.</summary>
    [GeneratedRegex(@"^\s*(POINT OF SALE|POS|ELECTRONIC|ACH|DEBIT CARD|CREDIT CARD|CHECK CARD|PRINCIPAL|RECURRING|WITHDRAWAL|WITHDRAW|DEPOSIT|DEBIT|CREDIT|PURCHASE|RETURN|DISBURSEMENT|REGULAR PAYMENT|CARD HOLD|SP|\d+)\s+|^\s*(SQ|TST|PY) ?\*\s*")]
    private static partial Regex WordingPattern();

    /// <summary>Money moved between someone's own accounts, which banks also call a regular payment, lent for a day by the bank, or taken out as cash.</summary>
    [GeneratedRegex(@"\b(TRANSFER|XFER|TRNSFR|TFR|REGULAR PAYMENT|OVERDRAFT|UNCOLLECTED|ATM)\b")]
    private static partial Regex TransferPattern();

    [GeneratedRegex(@"\b(TRANSFER|XFER|TRNSFR|TFR) TO\b")]
    private static partial Regex TransferOutPattern();

    [GeneratedRegex(@"\b(TO|FROM|CARD|ACCOUNT|ACCT|TRANSFER|XFER)\b[^A-Z0-9]*$")]
    private static partial Regex ToPattern();

    [GeneratedRegex(@"\b(FCU|CREDIT UNION|LOAN (PAYMENT|PMT)|(CREDIT CARD|MORTGAGE) (PAYMENT|PMT)|CRCARDPMT)\b")]
    private static partial Regex DebtPattern();

    /// <summary>What it lends is a debt of its own, and what follows a star is who was paid.</summary>
    [GeneratedRegex(@"\b(PAYPAL|VENMO|CASH ?APP|ZELLE|PRIVACY[. ]?COM)\b(?! ?(CREDIT|CARD|\*))")]
    private static partial Regex ServicePattern();

    /// <summary>What the bank itself charges or lends. It can name what it was for, which isn't who was paid.</summary>
    [GeneratedRegex(@"\bFEES?\b|\bINTEREST CHARGE|\bDISBURSEMENT\b")]
    private static partial Regex CostPattern();

    /// <summary>What people write on money they move themselves, such as "Withdrawal Boat".</summary>
    [GeneratedRegex(@"^(DEPOSIT|WITHDRAWAL|WITHDRAW)\b(?! (ACH|POS|POINT|DEBIT|CREDIT|ELECTRONIC)\b)")]
    private static partial Regex NotePattern();

    /// <summary>Words that say what happened and not who it was with.</summary>
    [GeneratedRegex(@"^(CHECK|SHARE|DRAFT|DEPOSIT|WITHDRAWAL|WITHDRAW|PAYMENT|PMT|AUTOPAY|INTEREST|DIVIDEND|CHARGE|CHARGES|CHARGED|FEE|FEES|LATE|ANNUAL|MONTHLY|SERVICE|MAINTENANCE|FOREIGN|TRANSACTION|RETURNED|FINANCE|PURCHASES|ADVANCES|BALANCE|MEMBERSHIP|CASH|ATM|REMOTE|DESCRIPTIVE|REF|MOBILE|ONLINE|BANKING|ELECTRONIC|ACH|POS|DEBIT|CREDIT|CARD|PRINCIPAL|LOAN|HELOC|LOC|ADVANCE|PURCHASE|REVERSAL|ADJUSTMENT|PAID|EARNED|RECEIVED|THANK|YOU|NO|DESCRIPTION|FROM|TO|BY|OF|THE|AND|FOR|ON|-)[.,:#*-]*$")]
    private static partial Regex BankWordPattern();

    /// <summary>Some banks also hide part of a payment's own number, such as "ID:XXXXX1234", and it can be another one each time.</summary>
    [GeneratedRegex(@"(?<!X|(?<!\b(ACCT|ACCOUNT)\W+)\b(ID|REF|REFERENCE|CONF|CONFIRMATION|TRACE)\W*((NO|NUM|NUMBER)\b\W*)?)X{2,}\d{3,}")]
    private static partial Regex AccountPattern();

    [GeneratedRegex(@"^(.*\w{4,})[+]?\*\w{0,3}$")]
    private static partial Regex OrderPattern();

    [GeneratedRegex(@"\S+")]
    private static partial Regex WordPattern();
}
