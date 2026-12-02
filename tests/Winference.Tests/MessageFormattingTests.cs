using Winference.Core.Presentation;

namespace Winference.Tests;

public class MessageFormattingTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Empty_text_has_no_blocks(string? text) => Assert.Empty(MessageFormatting.Parse(text));

    [Fact]
    public void Paragraphs_split_on_blank_lines()
    {
        var blocks = MessageFormatting.Parse("first line\nstill first\n\nsecond");

        Assert.Equal(2, blocks.Count);
        Assert.All(blocks, block => Assert.Equal(MessageBlockKind.Paragraph, block.Kind));
        Assert.Equal("first line\nstill first", blocks[0].Text);
        Assert.Equal("second", blocks[1].Text);
    }

    [Fact]
    public void Headings_keep_their_level()
    {
        var block = Assert.Single(MessageFormatting.Parse("### A heading"));

        Assert.Equal(MessageBlockKind.Heading, block.Kind);
        Assert.Equal("A heading", block.Text);
        Assert.Equal(3, block.Level);
    }

    [Fact]
    public void A_hashtag_without_a_space_is_plain_text()
    {
        var block = Assert.Single(MessageFormatting.Parse("#notaheading"));

        Assert.Equal(MessageBlockKind.Paragraph, block.Kind);
        Assert.Equal("#notaheading", block.Text);
    }

    [Fact]
    public void Fenced_code_keeps_its_body_and_language()
    {
        var block = Assert.Single(MessageFormatting.Parse("```csharp\nvar x = 1;\n```"));

        Assert.Equal(MessageBlockKind.Code, block.Kind);
        Assert.Equal("var x = 1;\n", block.Text);
        Assert.Equal("csharp", block.Detail);
        Assert.Equal("```csharp\nvar x = 1;\n```", block.Source);
    }

    [Fact]
    public void An_unclosed_fence_runs_to_the_end()
    {
        var block = Assert.Single(MessageFormatting.Parse("```\nstill code"));

        Assert.Equal(MessageBlockKind.Code, block.Kind);
        Assert.Equal("still code", block.Text);
    }

    [Fact]
    public void Unordered_and_ordered_items_become_list_items()
    {
        var blocks = MessageFormatting.Parse("- one\n1. two");

        Assert.Equal(2, blocks.Count);
        Assert.All(blocks, block => Assert.Equal(MessageBlockKind.ListItem, block.Kind));
        Assert.Equal("one", blocks[0].Text);
        Assert.Equal("•", blocks[0].Detail);
        Assert.Equal("two", blocks[1].Text);
        Assert.Equal("1.", blocks[1].Detail);
    }

    [Fact]
    public void Consecutive_quote_lines_form_one_block()
    {
        var block = Assert.Single(MessageFormatting.Parse("> first\n> second"));

        Assert.Equal(MessageBlockKind.Quote, block.Kind);
        Assert.Equal("first\nsecond", block.Text);
    }

    [Fact]
    public void A_table_needs_a_separator_row()
    {
        var block = Assert.Single(MessageFormatting.Parse("| Name | Size |\n| --- | --- |\n| a | 1 |"));

        Assert.Equal(MessageBlockKind.Table, block.Kind);
        Assert.NotNull(block.Rows);
        Assert.Equal(2, block.Rows!.Count);
        Assert.Equal(new[] { "a", "1" }, block.Rows[1]);
    }

    [Fact]
    public void A_pipe_line_without_a_separator_stays_a_paragraph()
    {
        var block = Assert.Single(MessageFormatting.Parse("| Name | Size |"));

        Assert.Equal(MessageBlockKind.Paragraph, block.Kind);
    }

    [Fact]
    public void Inline_bold_and_code_are_split_out()
    {
        var parts = MessageFormatting.ParseInline("see **this** and `that`");

        Assert.Equal(4, parts.Count);
        Assert.Equal(new MessageInline(MessageInlineKind.Text, "see "), parts[0]);
        Assert.Equal(new MessageInline(MessageInlineKind.Strong, "this"), parts[1]);
        Assert.Equal(new MessageInline(MessageInlineKind.Text, " and "), parts[2]);
        Assert.Equal(new MessageInline(MessageInlineKind.Code, "that"), parts[3]);
    }

    [Fact]
    public void Unsupported_inline_syntax_stays_literal()
    {
        var part = Assert.Single(MessageFormatting.ParseInline("*not italic*"));

        Assert.Equal(new MessageInline(MessageInlineKind.Text, "*not italic*"), part);
    }
}
