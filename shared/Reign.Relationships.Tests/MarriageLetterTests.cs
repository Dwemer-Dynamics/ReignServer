using Xunit;

namespace Reign.Relationships.Tests;

public sealed class MarriageLetterTests
{
    private const string Original = "I picture a road between our halls so familiar that the grass might never grow across it. " +
        "What better measure of a marriage could you ask for?";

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
        Assert.Equal(Original, MarriageLetter.Appeal(Original));
    }

    [Fact]
    public void OriginalImagesAndDifferentSentenceOrdersSurviveVerbatim()
    {
        const string novel = "How might we judge the worth of this match? " +
            "I imagine both our houses arguing over the last loaf and laughing as we break it.";
        Assert.Equal(novel, MarriageLetter.Appeal(novel));
        Assert.Empty(MarriageLetter.Appeal(novel + " I hope you agree to my terms."));
        Assert.Empty(MarriageLetter.Appeal(novel + " I picture our union in 30 days."));
    }

    [Theory]
    [InlineData("How might two houses weigh a marriage fairly? I hope you would judge this match by the respect each might hold for the other.")]
    [InlineData("I picture two hands keeping a ledger in good order. I hope you might weigh the worth of a steady companion as carefully as I do.")]
    [InlineData("I imagine a river between our houses and a bridge of familiar voices. Could you picture our guests walking across it in every season?")]
    [InlineData("I imagine two households arguing over the last cup of ale. What better reason could you find to keep a second cup near the fire?")]
    public void OrdinaryWordFormsAndExtraSpacesKeepTheOriginalParagraph(string appeal)
    {
        string spaced = "  " + appeal.Replace(" ", "  ") + " ";
        Assert.Equal(appeal, MarriageLetter.Appeal(appeal));
        Assert.Equal(spaced, MarriageLetter.Appeal(spaced));
    }

    [Fact]
    public void SpacingCannotHideTermsOrTurnAnOrdinalIntoADeadline()
    {
        Assert.Empty(MarriageLetter.Appeal(Original + "  I hope you answer by the second."));
        Assert.Empty(MarriageLetter.Appeal(Original + "  I hope  you  send gold."));
        Assert.Empty(MarriageLetter.Appeal(Original.Replace(" ", "\n")));
        Assert.Empty(MarriageLetter.Appeal(Original.Replace(" ", "\t")));
        Assert.Empty(MarriageLetter.Appeal("  I hope  for  peace.  Could you imagine it?  "));
        Assert.Empty(MarriageLetter.Appeal(Original + new string(' ', 480)));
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
    [InlineData("I hope you send me a thousand denars.")]
    [InlineData("I imagine she has already agreed.")]
    [InlineData("I picture my daughter at your side as she promised.")]
    [InlineData("I hope you remember our hunt last autumn.")]
    [InlineData("I hope we might exchange land for peace.")]
    [InlineData("I hope you will wed before winter.")]
    [InlineData("I hope we might have an alliance.")]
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
        Assert.Empty(MarriageLetter.Appeal(claim + " " + Original));
        Assert.Empty(MarriageLetter.Appeal(Original + " " + claim));
        Assert.Empty(MarriageLetter.Appeal(Original.Replace("grass", claim)));
    }
}
