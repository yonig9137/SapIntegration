using Foundation.Data;
using Xunit;

namespace Foundation.Tests;

public class SqlIdentifierTests
{
    [Theory]
    [InlineData("GRN_ITN_Config", "[GRN_ITN_Config]")]
    [InlineData("dbo.GRN_DIQ_Queue", "[dbo].[GRN_DIQ_Queue]")]
    [InlineData("_x1", "[_x1]")]
    public void Quote_accepts_safe_names(string name, string expected) =>
        Assert.Equal(expected, SqlIdentifier.Quote(name));

    [Theory]
    [InlineData("")]
    [InlineData("1abc")]
    [InlineData("a b")]
    [InlineData("x]; DROP TABLE y; --")]
    [InlineData("a.b.c")]
    [InlineData("[a]")]
    [InlineData("a'b")]
    public void Quote_rejects_anything_else(string name)
    {
        Assert.False(SqlIdentifier.IsValid(name));
        Assert.Throws<ArgumentException>(() => SqlIdentifier.Quote(name));
    }
}

public class SqlScriptTests
{
    [Fact]
    public void Splits_on_go_lines_only()
    {
        var script = "CREATE TABLE a (x INT)\nGO\n  go  \nCREATE VIEW v AS SELECT 1 AS GO_COL\nGO -- end";
        var batches = SqlScript.SplitBatches(script);
        Assert.Equal(2, batches.Count);
        Assert.Equal("CREATE TABLE a (x INT)", batches[0]);
        Assert.StartsWith("CREATE VIEW v", batches[1]);
    }

    [Fact]
    public void Go_inside_string_or_block_comment_is_not_a_separator()
    {
        var script = "SELECT 'line1\nGO\nline3'\n/* comment\nGO\n*/\nSELECT 2\nGO\nSELECT 3";
        var batches = SqlScript.SplitBatches(script);
        Assert.Equal(2, batches.Count);
        Assert.Contains("SELECT 2", batches[0]);
        Assert.Equal("SELECT 3", batches[1]);
    }

    [Fact]
    public void Go_with_count_is_rejected() =>
        Assert.Throws<NotSupportedException>(() => SqlScript.SplitBatches("SELECT 1\nGO 5"));

    [Fact]
    public void Schema_script_checksum_ignores_line_endings() =>
        Assert.Equal(new SchemaScript(1, "a", "SELECT 1\r\nGO").Checksum, new SchemaScript(1, "a", "SELECT 1\nGO").Checksum);
}
