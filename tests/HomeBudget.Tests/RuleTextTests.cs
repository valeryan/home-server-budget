using HomeBudget.Budgeting;
using HomeBudget.Rules;

namespace HomeBudget.Tests;

public class RuleTextTests
{
    [Theory]
    [InlineData("Point Of Sale Withdrawal CORNER MARKET 0412 12 MAIN ST", "Corner Market", "CORNER MARKET")]
    [InlineData("GREENLEAF SVCS 8812", "Greenleaf Services", "GREENLEAF SVCS")]
    [InlineData("ACH 1234 CITY WATER 99", null, "CITY WATER")]
    [InlineData("7-11 22", null, "7-11 22")]
    // What follows "ID" or "Confirmation" is the payment's own number, not an account.
    [InlineData("CITY POWER DES:BILLPAY ID:XXXXX15785 INDN:PAT DOE", null, "CITY POWER DES:BILLPAY")]
    [InlineData("ONLINE TRANSFER TO SAV 7788 CONFIRMATION# XXXXX15785", null, "ONLINE TRANSFER TO SAV")]
    [InlineData("ONLINE TRANSFER TO SAV CONFIRMATION NUMBER XXXXX15785", null, "ONLINE TRANSFER TO SAV CONFIRMATION NUMBER")]
    [InlineData("PAYMENT ACCT ID XXXX1234 REF 88", null, "PAYMENT ACCT ID XXXX1234")]
    [InlineData("ONLINE TRANSFER TO SAVINGS XXXXXX9087 REF #IB0", null, "ONLINE TRANSFER TO SAVINGS XXXXXX9087")]
    public void A_rule_starts_from_the_part_that_stays_the_same(string description, string? payee, string expected) =>
        Assert.Equal(expected, RuleText.Suggest(description, payee));

    [Theory]
    [InlineData("Electronic Deposit KEEPERS OF / THE L 4100000000 VE - PAYROLL", "Keepers of the")]
    [InlineData("ELECTRONIC DEPOSIT ACME", "Acme")]
    [InlineData("Point Of Sale Withdrawal CORNER MARKET 0412 12 MAIN ST", "Corner Market")]
    [InlineData("VITAMIN C 0412 MAIN ST", "Vitamin C")]
    [InlineData("Withdrawal Transfer To XXXX1234", null)]
    [InlineData("TRANSFER FROM COUSIN", null)]
    [InlineData("Withdrawal Boat", null)]
    [InlineData("Deposit", null)]
    [InlineData("CHECK 1234", null)]
    [InlineData("Principal Payment", null)]
    [InlineData("INTEREST CHARGE ON PURCHASES", null)]
    [InlineData("Interest Charge On Promotional Balances", null)]
    [InlineData("International Fee CORNER MARKET", null)]
    [InlineData("Title &amp;amp; Ucc Fee", null)]
    [InlineData("New Loan Disbursement", null)]
    [InlineData("Descriptive Deposit Remote Deposit Ref 12", null)]
    [InlineData("Principal Disbursement House", null)]
    [InlineData("Uncollected Protection Deposit", null)]
    [InlineData("ACME POWER XXXXXXXXXXXX1515 PURCHASE", "Acme Power")]
    [InlineData("PAYMENT TO XXXXXXXXXXXX1515", null)]
    [InlineData("Late Fee", null)]
    [InlineData("Overdraft Protection Deposit", null)]
    [InlineData("Regular Payment House 1", null)]
    [InlineData("ATM Withdrawal SOME CREDIT UNION 12 MAIN ST", null)]
    [InlineData("Internet Transfer From : XXXX1234", null)]
    [InlineData("Card Hold CORNER MARKET 0412 12 MAIN ST", "Corner Market")]
    public void The_banks_words_name_who_it_was_when_they_can(string description, string? expected) =>
        Assert.Equal(expected, RuleText.NameIn(description));

    [Theory]
    [InlineData(1.00, new[] { 1.0, 1, 1 }, new[] { 0.34, 0.33, 0.33 })]
    [InlineData(0.01, new[] { 5.0, 10 }, new[] { 0, 0.01 })]
    [InlineData(10, new[] { 0.0, 0 }, new[] { 10.0, 0 })]
    public void Sharing_always_adds_up(double total, double[] weights, double[] expected) =>
        Assert.Equal(expected.Select(part => (decimal)part), Cents.Share((decimal)total, [.. weights.Select(weight => (decimal)weight)]));
}
