using Almatter.App.Views;
using Xunit;

namespace Almatter.App.Tests;

public class MessageSelectionTests
{
    [Fact]
    public void Within_one_block_the_share_is_the_drag_itself() =>
        Assert.Equal((3, 8), MessageSelection.ShareOf(1, 20, (1, 3), (1, 8)));

    [Fact]
    public void A_forward_drag_takes_the_end_of_the_first_block_all_of_the_middle_and_the_start_of_the_last()
    {
        var anchor = (0, 4);
        var focus = (2, 6);
        Assert.Equal((4, 10), MessageSelection.ShareOf(0, 10, anchor, focus));
        Assert.Equal((0, 15), MessageSelection.ShareOf(1, 15, anchor, focus));
        Assert.Equal((0, 6), MessageSelection.ShareOf(2, 30, anchor, focus));
    }

    [Fact]
    public void A_backward_drag_covers_the_same_text_drawn_the_other_way()
    {
        var anchor = (2, 6);
        var focus = (0, 4);
        Assert.Equal((10, 4), MessageSelection.ShareOf(0, 10, anchor, focus));
        Assert.Equal((15, 0), MessageSelection.ShareOf(1, 15, anchor, focus));
        Assert.Equal((6, 0), MessageSelection.ShareOf(2, 30, anchor, focus));
    }

    [Fact]
    public void Blocks_outside_the_range_get_nothing()
    {
        Assert.Null(MessageSelection.ShareOf(0, 10, (1, 0), (2, 3)));
        Assert.Null(MessageSelection.ShareOf(3, 10, (1, 0), (2, 3)));
    }

    [Fact]
    public void Paragraphs_are_joined_by_a_blank_line_and_list_items_by_a_line_break()
    {
        var (text, html, hasLink) = MessageSelection.Join(
        [
            new("Points à retenir :", "Points à retenir :", false, false),
            new("• budget validé", "• budget validé", false, true),
            new("• livraison en mars", "• livraison en mars", false, true),
            new("Merci.", "Merci.", false, false),
        ]);
        Assert.Equal("Points à retenir :\n\n• budget validé\n• livraison en mars\n\nMerci.", text);
        Assert.Equal("Points à retenir :<br><br>• budget validé<br>• livraison en mars<br><br>Merci.", html);
        Assert.False(hasLink);
    }

    [Theory]
    [InlineData("le compte rendu", 3, 9)]   // start of "compte" -> its end
    [InlineData("le compte rendu", 6, 9)]   // middle of "compte" -> its end
    [InlineData("le compte rendu", 9, 9)]   // on the space -> stays
    [InlineData("le compte rendu", 10, 15)] // start of "rendu" -> its end
    [InlineData("vu, merci", 2, 3)]         // on the comma -> takes it
    [InlineData("fin", 3, 3)]               // at the end -> stays
    public void WordEnd_moves_to_the_end_of_the_word(string text, int position, int expected) =>
        Assert.Equal(expected, MessageSelection.WordEnd(text, position));

    [Theory]
    [InlineData("le compte rendu", 8, 3)]  // middle of "compte" -> its start
    [InlineData("le compte rendu", 3, 3)]  // at its start -> stays
    [InlineData("le compte rendu", 15, 10)] // end of "rendu" -> its start
    [InlineData("vu, merci", 3, 2)]         // after the comma -> takes it
    [InlineData("début", 0, 0)]
    public void WordStart_moves_to_the_start_of_the_word(string text, int position, int expected) =>
        Assert.Equal(expected, MessageSelection.WordStart(text, position));

    [Fact]
    public void One_link_anywhere_makes_the_copy_carry_html() =>
        Assert.True(MessageSelection.Join(
        [
            new("a", "a", false, false),
            new("site", "<a href=\"https://example.com\">site</a>", true, false),
        ]).HasLink);
}
