namespace Poc.Flow.Tests;

public class TemplateTests
{
    [Fact]
    public void Whole_expression_keeps_its_type()
    {
        var t = Template.Parse("${{ params.x }}");
        Assert.True(t.Whole);
        Assert.Equal(" params.x ", Assert.Single(t.Parts).Expression);
    }

    [Fact]
    public void Text_with_expressions_is_interpolation()
    {
        var t = Template.Parse("Pedido ${{ a }} de ${{ b }}");
        Assert.False(t.Whole);
        Assert.Equal(2, t.Parts.Count);
    }

    [Fact]
    public void Double_dollar_escapes_the_marker()
    {
        Assert.Empty(Template.Parse("$${{ literal }}").Parts);
        Assert.Equal("${{ literal }}", Template.Literal("$${{ literal }}"));
    }

    [Fact]
    public void Braces_inside_the_expression_do_not_close_it()
    {
        var t = Template.Parse("${{ {'a': {'b': 1}}.a.b == 1 }}");
        Assert.True(t.Whole);
        Assert.Equal(" {'a': {'b': 1}}.a.b == 1 ", t.Parts[0].Expression);
        Assert.True(Template.Parse("${{ '}}' + x }}").Whole);
    }

    [Fact]
    public void Unclosed_marker_is_an_error()
    {
        Assert.NotNull(Template.Parse("${{ a ").Error);
    }
}
