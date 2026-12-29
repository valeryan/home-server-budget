using HomeBudget.Budgeting;
using HomeBudget.Data;
using HomeBudget.Rules;
using HomeBudget.Setup;
using HomeBudget.Suggestions;

namespace HomeBudget.Components.Wizard;

/// <summary>A spending fund as it's being put together: one that is there already, or one to add.</summary>
public class FundPlan
{
    /// <summary>The saved one. Its name and amount are changed on its own page.</summary>
    public RecurringItem? Item { get; set; }

    /// <summary>The account the money is set aside in. Only purchases from it can count.</summary>
    public int AccountId { get; init; }

    public string? Name { get; set; }
    public decimal? Amount { get; set; }

    /// <summary>What it covers, the main one first.</summary>
    public List<int> Categories { get; set; } = [];

    /// <summary>Whether to add it. One that nobody wants stays on the page as something they could make a fund for.</summary>
    public bool IsKept { get; set; }

    /// <summary>Someone changed it, so a new suggestion can't replace what they chose.</summary>
    public bool IsTouched { get; set; }

    /// <summary>Someone typed the amount. Until then it follows what the places in the fund come to.</summary>
    public bool IsAmountSet { get; set; }

    /// <summary>What was spent on it in each budget so far.</summary>
    public decimal Average { get; set; }

    public List<Place> Places { get; set; } = [];
}

/// <summary>Somewhere money was spent, however many ways the bank writes it. Or another account it was moved to.</summary>
public class Place(string name, List<Draft> drafts)
{
    public string Name => name;
    public List<Draft> Drafts => drafts;
    public bool IsTransfer => drafts[0].IsTransfer;
    public bool IsPayment => drafts[0].IsPayment;
    public int AccountId => drafts[0].Finding.Pattern.Account.Id;
    public int Times => drafts.Sum(draft => draft.Finding.Pattern.Seen.Count);
    public decimal Total => drafts.Sum(draft => draft.Finding.Pattern.Total);

    /// <summary>A debt or an account that isn't connected here, so it isn't shopping. It only goes in a fund if someone says so. The bank can write it several ways, and most of them decide.</summary>
    public bool IsMove => !IsTransfer && drafts.Where(draft => draft.Finding.IsMove).Sum(Count) is > 0 and var moved
        && moved >= drafts.Where(draft => !draft.Finding.IsMove && draft.CategoryId is not null).Sum(Count);

    private static int Count(Draft draft) => draft.Finding.Pattern.Seen.Count;

    /// <summary>The service it was paid through, when nobody can tell what for.</summary>
    public string? Service => IsTransfer ? null : drafts[0].Finding.Suggestion.Service;
    public bool SellsManyThings => !IsTransfer && drafts.Exists(draft => draft.Finding.Suggestion.SellsManyThings);

    /// <summary>The category of most of what was bought there.</summary>
    public int? CategoryId => drafts.Where(draft => draft.CategoryId is not null).GroupBy(draft => draft.CategoryId)
        .MaxBy(group => group.Sum(draft => draft.Finding.Pattern.Seen.Count))?.Key;

    /// <summary>The fund its purchases count toward.</summary>
    public FundPlan? Fund { get; set; }

    /// <summary>For a transfer or a payment on a debt that counts toward no fund, but doesn't need a look either.</summary>
    public bool IsJustMoved { get; set; }

    public bool IsSorted => Fund is { IsKept: true } || IsJustMoved;
}

/// <summary>Groups what someone spends into funds. Starts from what the history shows, and keeps whatever a person changed.</summary>
public class FundBoard
{
    private enum Choice { Ask, JustMoved, Fund }

    private readonly Dictionary<string, (Choice Choice, FundPlan? Fund)> chosen = [];
    private List<Category> categories = [];

    /// <summary>Which place of the page everything had when it first came up.</summary>
    private readonly Dictionary<string, int> shown = [];
    private bool? isFirst;

    /// <summary>Saved ones first, then new ones by how much goes to them. Once shown, each keeps its place, and what comes later goes last.</summary>
    public List<FundPlan> Funds { get; private set; } = [];
    public List<Place> Places { get; private set; } = [];

    public IEnumerable<FundPlan> Kept => Funds.Where(fund => fund.IsKept);
    public IEnumerable<FundPlan> New => Funds.Where(fund => fund is { IsKept: true, Item: null });

    /// <summary>What nobody keeps a fund for, but could.</summary>
    public IEnumerable<FundPlan> Possible => Funds.Where(fund => !fund.IsKept && fund.Places.Count > 0);

    /// <summary>What someone looks at each time it comes up.</summary>
    public IEnumerable<Place> Asked => Places.Where(place => place is { IsTransfer: false, IsMove: false, Fund: null });

    /// <summary>What went to a debt or an account the app doesn't know.</summary>
    public IEnumerable<Place> MovedOut => Places.Where(place => place is { IsMove: true, Fund: null });
    public IEnumerable<Place> Transfers => Places.Where(place => place.IsTransfer);

    /// <summary>Works everything out again from what is there now.</summary>
    /// <param name="everyday">What the history shows that isn't on a schedule.</param>
    /// <param name="saved">Every fund that is still in use.</param>
    /// <param name="perBudget">What spending on an account comes to in each budget.</param>
    /// <param name="sorted">What was already sorted into a saved fund.</param>
    public void Refresh(IReadOnlyList<Draft> everyday, IReadOnlyList<RecurringItem> saved, List<Category> all,
        Func<int, decimal, decimal> perBudget, Func<RecurringItem, decimal> sorted)
    {
        categories = all;
        Places = [.. everyday.GroupBy(draft => draft.IsTransfer ? draft.Key : draft.Finding.Pattern.Account.Id + "|" + (draft.Payee ?? draft.Finding.Pattern.Text).Trim().ToUpperInvariant())
            .Select(group => group.OrderByDescending(draft => draft.Finding.Pattern.Seen.Count).ToList())
            .Select(drafts => new Place(drafts[0].IsTransfer ? drafts[0].Finding.Suggestion.Other!.Name : drafts[0].Payee ?? RuleText.MoveName(drafts[0].Finding.Pattern.Last.Description, false) ?? drafts[0].Finding.Pattern.Text, drafts))
            .OrderBy(place => place.Drafts.Min(draft => shown.GetValueOrDefault(draft.Key, int.MaxValue))).ThenByDescending(place => place.Total)];
        foreach (var draft in Places.SelectMany(place => place.Drafts)) shown.TryAdd(draft.Key, shown.Count);

        var order = Funds;
        var before = Funds.Where(fund => fund.Item is null).ToList();
        Funds = [.. saved.Select(item =>
        {
            // The same one as before, because what someone moved into it points to it.
            var fund = order.Find(there => there.Item?.Id == item.Id && there.AccountId == item.FromAccountId) ?? new FundPlan { AccountId = item.FromAccountId!.Value, IsKept = true };
            (fund.Item, fund.Name, fund.Amount) = (item, item.Name, item.LatestTerms.Amount);
            fund.Categories = [.. new[] { item.CategoryId }.Concat(item.MoreCategories.Select(more => (int?)more.CategoryId)).OfType<int>()];
            return fund;
        })];
        // A new fund that has been saved since is now the saved one.
        foreach (var fund in before)
        {
            if (fund.IsKept && Funds.Find(there => there.Item is not null && there.AccountId == fund.AccountId && string.Equals(there.Name, fund.Name?.Trim(), StringComparison.OrdinalIgnoreCase)) is { } same)
            {
                Swap(fund, same);
                if (!order.Contains(same)) order[order.IndexOf(fund)] = same;
            }
            else if (fund.IsTouched) Funds.Add(fund);
        }
        // Saved or not, one the history suggested and nobody touched is only as good as the latest suggestion.
        foreach (var (account, id) in Places.Where(place => IsPlain(place) && place.CategoryId is not null).Select(place => (place.AccountId, place.CategoryId!.Value)).Distinct())
        {
            if (Funds.Exists(fund => fund.AccountId == account && fund.Categories.Contains(id)) || all.Find(c => c.Id == id) is not { } category) continue;
            Funds.Add(before.Find(fund => !fund.IsTouched && fund.AccountId == account && fund.Categories.SequenceEqual([id])) is { } had ? had : new FundPlan { AccountId = account, Name = category.Name, Categories = [id] });
        }

        Settle();
        isFirst ??= saved.Count == 0;
        foreach (var fund in Funds)
        {
            fund.Average = Math.Round(perBudget(fund.AccountId, fund.Places.Where(place => !place.IsTransfer).Sum(place => place.Total) + (fund.Item is null ? 0 : sorted(fund.Item))));
            if (fund.Item is not null) continue;
            if (!fund.IsAmountSet && fund.Places.Count > 0) fund.Amount = Rounded(fund.Average);
            if (fund.IsTouched) continue;
            // Once there are funds, someone has already decided what gets one.
            // A dollar or two in each budget isn't worth an envelope.
            // "Other" is what nobody could place, so it says nothing about what the money is for.
            fund.IsKept = isFirst == true && fund.Places.Sum(place => place.Times) > 2 && fund.Average >= 3 && fund.Name != "Other";
        }
        Funds.RemoveAll(fund => fund is { Item: null, IsTouched: false, Places.Count: 0 });
        // Nothing moves away from under someone who is changing it.
        Funds = [.. order.Where(Funds.Contains), .. Funds.Except(order).OrderBy(fund => fund.Item is null).ThenByDescending(fund => fund.Average)];
    }

    /// <summary>What someone spends, rounded up to the next 5.</summary>
    public static decimal? Rounded(decimal average) => average > 0 ? Math.Ceiling(average / 5) * 5 : null;

    /// <summary>Clear enough from the history that its category says where it goes.</summary>
    private static bool IsPlain(Place place) => !place.IsTransfer && !place.IsMove && !place.SellsManyThings && place.Service is null && !place.Drafts.Exists(draft => draft.Finding.AsksEachTime);

    /// <summary>Puts each place where someone chose, or where its category says.</summary>
    private void Settle()
    {
        foreach (var fund in Funds) fund.Places = [];
        foreach (var place in Places)
        {
            var choice = place.Drafts.Where(draft => chosen.ContainsKey(draft.Key)).Select(draft => ((Choice, FundPlan?)?)chosen[draft.Key]).FirstOrDefault();
            (place.Fund, place.IsJustMoved) = choice switch
            {
                (Choice.Fund, { } fund) when Funds.Contains(fund) => (fund, false),
                (Choice.JustMoved, _) => (null, true),
                null when place.IsTransfer => (null, place.Times > 1 && !place.Drafts.Exists(draft => draft.Finding.AsksEachTime)),
                // Recorded under its category, unless there is none or it's "Other", which only says that nobody could place it.
                // Less than a dollar is a bank checking that the account is there, not a payment.
                null when place.IsMove => (null, place.CategoryId is { } known && NameOf(known) != "Other"
                    && place.Drafts.Sum(draft => draft.Finding.Pattern.Seen.Count(bank => Math.Abs(bank.Amount) >= 1)) > 2 && !place.Drafts.Exists(draft => draft.Finding.AsksEachTime)),
                null when IsPlain(place) => (Funds.Find(fund => fund.AccountId == place.AccountId && place.CategoryId is { } id && fund.Categories.Contains(id)), false),
                _ => (null, false),
            };
            place.Fund?.Places.Add(place);
        }
    }

    /// <summary>Counts a place's purchases toward a fund. Null to look at each one instead.</summary>
    public void Move(Place place, FundPlan? fund) => Choose(place, fund is null ? Choice.Ask : Choice.Fund, fund);

    /// <summary>Starts a new fund from one place.</summary>
    public void Make(Place place)
    {
        var fund = new FundPlan { AccountId = place.AccountId, Name = place.CategoryId is { } id ? NameOf(id) : place.Name, Categories = [.. new[] { place.CategoryId }.OfType<int>()] };
        // Whatever already covers that category gives it up only if someone says so.
        if (Funds.Exists(other => other.AccountId == fund.AccountId && other.Categories.Intersect(fund.Categories).Any())) (fund.Name, fund.Categories) = (place.Name, []);
        Funds.Add(fund);
        Move(place, fund);
    }

    /// <summary>For a transfer that is only money moving between accounts, or a payment on a debt that isn't here.</summary>
    public void JustMove(Place place) => Choose(place, Choice.JustMoved, null);

    private void Choose(Place place, Choice choice, FundPlan? fund)
    {
        // Someone who empties a new fund still wants the fund.
        if (place.Fund is { Item: null, IsKept: true } left && left != fund) left.IsTouched = true;
        foreach (var draft in place.Drafts)
        {
            draft.IsTouched = true;
            chosen[draft.Key] = (choice, fund);
        }
        if (fund is { Item: null }) fund.IsKept = fund.IsTouched = true;
        Settle();
    }

    /// <summary>Puts everything of one new fund into another, and drops the first.</summary>
    public void Combine(FundPlan fund, FundPlan into)
    {
        if (fund.Item is not null || fund == into || fund.AccountId != into.AccountId) return;
        foreach (var place in fund.Places) foreach (var draft in place.Drafts) chosen[draft.Key] = (Choice.Fund, into);
        Swap(fund, into);
        if (into.Item is null)
        {
            into.Categories.AddRange(fund.Categories.Except(into.Categories));
            into.Amount = fund.Amount + into.Amount;
            into.IsAmountSet |= fund.IsAmountSet;
            into.Average += fund.Average;
            into.IsKept = into.IsTouched = true;
        }
        Funds.Remove(fund);
        Settle();
    }

    private void Swap(FundPlan fund, FundPlan into)
    {
        foreach (var (key, choice) in chosen.Where(one => one.Value.Fund == fund).ToList()) chosen[key] = (choice.Choice, into);
    }

    /// <summary>Has a fund cover one more category. A new fund that had only that one gives way.</summary>
    public void Cover(FundPlan fund, int categoryId)
    {
        foreach (var other in Funds.Where(other => other != fund && other.Item is null && other.AccountId == fund.AccountId && other.Categories.Remove(categoryId)).ToList())
            if (other.Categories.Count == 0) { Swap(other, fund); Funds.Remove(other); }
        if (!fund.Categories.Contains(categoryId)) fund.Categories.Add(categoryId);
        fund.IsTouched = true;
        Settle();
    }

    public void Uncover(FundPlan fund, int categoryId)
    {
        fund.Categories.Remove(categoryId);
        fund.IsTouched = true;
        Settle();
    }

    public void Keep(FundPlan fund, bool isKept)
    {
        // One made from the list below goes last, right above that list.
        if (isKept && !fund.IsKept && Funds.Remove(fund)) Funds.Add(fund);
        (fund.IsKept, fund.IsTouched) = (isKept, true);
        if (!isKept && fund.Places.Count == 0) Funds.Remove(fund);
    }

    /// <param name="start">The day the first budget of an account starts.</param>
    public List<NewFund> NewFunds(Func<int, DateOnly> start) =>
        [.. New.Select(fund => made[fund] = new(fund.AccountId, fund.Categories.Count > 0 ? [.. fund.Categories] : throw new SetupProblem($"Choose a category for {fund.Name}."), fund.Name?.Trim() is { Length: > 0 } name ? name : throw new SetupProblem("Give each new spending fund a name."),
            fund.Amount is > 0 ? fund.Amount : throw new SetupProblem($"Enter how much to set aside for {fund.Name}."), start(fund.AccountId)))];

    private readonly Dictionary<FundPlan, NewFund> made = [];

    /// <summary>What will be sorted without anyone looking. Needs <see cref="NewFunds"/> first.</summary>
    public List<Agreed> Sorted() => [.. Places.Where(place => place.IsSorted).SelectMany(place => place.Drafts.Select(draft =>
    {
        var suggestion = draft.Finding.Suggestion;
        var fund = place.Fund;
        // Something moved into a fund by hand is what the fund is for, unless the fund covers its own category too.
        var category = place.IsTransfer ? null : fund is null ? place.CategoryId : fund.Categories.Contains(draft.CategoryId ?? 0) ? draft.CategoryId : fund.Categories[0];
        return new Agreed(suggestion.Rule with
        {
            Name = place.IsTransfer ? Show.MoveTo(suggestion.To) : draft.Payee, Payee = place.IsTransfer ? null : draft.Payee, CategoryId = category,
            RecurringItemId = null, SpendingFundId = fund?.Item?.Id, OtherAccountId = suggestion.Other?.Id,
        }, Fund: fund is { Item: null } ? made[fund] : null, AlsoTexts: draft.Finding.Pattern.AlsoTexts);
    }))];

    /// <summary>What a person said to look at each time.</summary>
    public List<string> ToAsk() => [.. chosen.Where(one => one.Value.Choice == Choice.Ask).Select(one => one.Key)];

    public string NameOf(int categoryId) => categories.Find(category => category.Id == categoryId)?.Name ?? "";

    /// <summary>Starts over from what is saved.</summary>
    public void Forget()
    {
        chosen.Clear();
        made.Clear();
        isFirst = false;
        Funds.RemoveAll(fund => fund.Item is null);
    }
}
