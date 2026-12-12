using Xunit;

namespace Reign.Relationships.Tests;

public sealed class MarriageLetterTests
{
    private const string Wish = "I hope our two houses might grow old arguing over whose hall serves the better ale.";
    private const string Closing = "I would welcome a plain answer.";

    [Fact]
    public void RhydanAddressesMichaelWithoutRepeatingOrChangingTheBargain()
    {
        var letter = MarriageInvitationText.Render("Rhydan", "Michael",
            MarriageInvitationText.Candidate("Owelis", false, true, true, true), "you", false, true);
        Assert.StartsWith("Michael,\n\nI ask you to consider marrying my daughter Owelis.", letter);
        Assert.Contains("thirty days from the day this letter reaches you", letter);
        Assert.EndsWith("\n\nRhydan", letter);
        Assert.Contains(MarriageInvitationText.Fallback, letter);
        Assert.DoesNotContain("denars", letter);
        Assert.DoesNotContain("Armor", letter);
        Assert.Equal(Wish + "\n\n" + Closing, MarriageLetter.Appeal("", Wish, Closing));
    }

    [Fact]
    public void LeadersCanRepresentThemselvesTheirChildrenOrUnrelatedMembers()
    {
        var member = MarriageInvitationText.Candidate("Alda", false, false, true, true);
        var son = MarriageInvitationText.Candidate("Eran", false, true, false, false);
        Assert.Contains("between Alda and your son Eran.", MarriageInvitationText.Render("A", "B", member, son, false, false));
        Assert.Contains("I seek your son Eran’s hand", MarriageInvitationText.Render("A", "B", "me", son, true, false));
        Assert.Contains("consider marrying me.", MarriageInvitationText.Render("A", "B",
            MarriageInvitationText.Candidate("A", true, false, false, true), "you", true, true));
        Assert.Equal("Alda", MarriageInvitationText.Candidate("Alda", false, true, null, true));
    }

    [Theory]
    [InlineData("Michael pays Rhydan 1933 denars.")]
    [InlineData("Rhydan transfers 1 Chain Mail Horse Armor to Michael.")]
    [InlineData("Owelis will stay with Sulwych.")]
    [InlineData("My daughter has agreed.")]
    [InlineData("I promise an alliance.")]
    [InlineData("You remember our first hunt.")]
    [InlineData("Answer by tomorrow.")]
    [InlineData("<img src='private'/>")]
    public void AnyAdditionalClaimRejectsTheEntireAppeal(string claim)
    {
        Assert.Empty(MarriageLetter.Appeal(claim, Wish, Closing));
        Assert.Empty(MarriageLetter.Appeal("", Wish + " " + claim, Closing));
        Assert.Empty(MarriageLetter.Appeal("", Wish, Closing + claim));
    }
}
