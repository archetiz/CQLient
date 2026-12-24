using System.Numerics;
using CQLient.Core.Cql;
using CQLient.Core.Schema;

namespace CQLient.Core.Tests;

public class CqlTests
{
    [Fact]
    public void Split_ignores_semicolons_in_strings_comments_and_functions()
    {
        const string text = "SELECT ';' FROM \"a;b\"; -- x;y\n/* ; */ INSERT INTO t (a) VALUES ('it''s;');\nCREATE FUNCTION f() AS $$ a; b; $$; // end;";
        var statements = CqlScript.Split(text);
        Assert.Equal(3, statements.Count);
        Assert.Equal("SELECT ';' FROM \"a;b\"", statements[0].Text);
        Assert.StartsWith("INSERT", statements[1].Text);
        Assert.All(statements, s => Assert.Equal(s.Text, text.Substring(s.Start, s.Text.Length)));
    }

    [Fact]
    public void Split_keeps_batches_whole()
    {
        var statements = CqlScript.Split("BEGIN UNLOGGED BATCH INSERT INTO a (x) VALUES (1); DELETE FROM b WHERE x=1; APPLY BATCH; SELECT * FROM a");
        Assert.Equal(2, statements.Count);
        Assert.EndsWith("APPLY BATCH", statements[0].Text);
    }

    [Theory]
    [InlineData(0, "SELECT 1")]
    [InlineData(8, "SELECT 1")]
    [InlineData(9, "SELECT 1")]
    [InlineData(12, "SELECT 2")]
    public void At_finds_statement_under_caret(int caret, string expected) => Assert.Equal(expected, CqlScript.At("SELECT 1;\n  SELECT 2;", caret)!.Text);

    [Theory]
    [InlineData("DROP TABLE x", true)]
    [InlineData("truncate x", true)]
    [InlineData("ALTER TABLE x DROP y", true)]
    [InlineData("ALTER TABLE x ADD y int", false)]
    [InlineData("SELECT 'DROP' FROM x", false)]
    public void Destructive_statements_are_recognised(string cql, bool expected) => Assert.Equal(expected, CqlScript.Split(cql)[0].IsDestructive);

    [Theory]
    [InlineData("USE \"MyKs\"", "MyKs")]
    [InlineData("use MyKs", "myks")]
    [InlineData("SELECT 1", null)]
    public void Use_target_is_parsed(string cql, string? expected) => Assert.Equal(expected, CqlScript.Split(cql)[0].UseKeyspace);

    [Theory]
    [InlineData("name", "name")]
    [InlineData("Name", "\"Name\"")]
    [InlineData("table", "\"table\"")]
    [InlineData("a\"b", "\"a\"\"b\"")]
    [InlineData("1a", "\"1a\"")]
    public void Names_are_quoted_when_needed(string name, string expected) => Assert.Equal(expected, CqlName.Quote(name));

    [Theory]
    [InlineData("int")]
    [InlineData("map<text, frozen<list<int>>>")]
    [InlineData("tuple<int, text, frozen<set<uuid>>>")]
    [InlineData("vector<float, 3>")]
    [InlineData("frozen<\"My Type\">")]
    [InlineData("address")]
    public void Types_round_trip(string text) => Assert.Equal(text, CqlType.Parse(text).ToString());

    [Theory]
    [InlineData("list<int")]
    [InlineData("map<int>")]
    [InlineData("int int")]
    [InlineData("")]
    [InlineData("vector<float>")]
    public void Bad_types_are_rejected(string text) => Assert.Throws<FormatException>(() => CqlType.Parse(text));

    [Theory]
    [InlineData("it's", "text", "'it''s'")]
    [InlineData("", "text", "''")]
    [InlineData(" 42 ", "int", "42")]
    [InlineData("99999999999999999999", "varint", "99999999999999999999")]
    [InlineData("1.50", "decimal", "1.50")]
    [InlineData("NaN", "double", "NaN")]
    [InlineData("TRUE", "boolean", "true")]
    [InlineData("0xAB", "blob", "0xAB")]
    [InlineData("2025-01-31 12:00:00", "timestamp", "'2025-01-31 12:00:00.000Z'")]
    [InlineData("2025-01-31T12:00:00+02:00", "timestamp", "'2025-01-31 10:00:00.000Z'")]
    [InlineData("1h30m", "duration", "1h30m")]
    [InlineData("::1", "inet", "'::1'")]
    [InlineData("['a', 'b;']", "list<text>", "['a', 'b;']")]
    [InlineData("now()", "timeuuid", "now()")]
    public void Input_becomes_literal(string input, string type, string expected) => Assert.Equal(expected, CqlValue.ParseInput(input, CqlType.Parse(type)));

    [Theory]
    [InlineData("300", "tinyint")]
    [InlineData("1; DROP TABLE x", "int")]
    [InlineData("0xABC", "blob")]
    [InlineData("nope", "uuid")]
    [InlineData("1", "inet")]
    [InlineData("[1] WHERE x = 1", "list<int>")]
    [InlineData("[1], b = [2]", "list<int>")]
    [InlineData("{1}", "list<int>")]
    [InlineData("['a]", "list<text>")]
    [InlineData("é", "ascii")]
    public void Bad_input_is_rejected(string input, string type) => Assert.Throws<FormatException>(() => CqlValue.ParseInput(input, CqlType.Parse(type)));

    [Fact]
    public void Structured_values_become_literals_and_json()
    {
        var type = CqlType.Parse("map<text, frozen<set<int>>>");
        var value = new CqlMap([new("k'1", new CqlSequence([1, 2]))]);
        Assert.Equal("{'k''1': {1, 2}}", CqlValue.ToLiteral(value, type));
        Assert.Contains("\"k'1\": [", CqlValue.ToDetail(value));
        Assert.Equal("(1, null)", CqlValue.ToLiteral(new CqlTuple([1, null]), CqlType.Parse("tuple<int, text>")));
        Assert.Equal(BigInteger.Pow(10, 30).ToString(), CqlValue.ToLiteral(BigInteger.Pow(10, 30), null));
    }

    private static readonly SchemaSnapshot Schema = new([new KeyspaceInfo("shop", new Dictionary<string, string>(), true)
    {
        Tables = [new TableInfo("shop", "orders", [new("id", CqlType.Of("uuid"), ColumnKind.PartitionKey), new("total", CqlType.Of("int"), ColumnKind.Regular)])],
        Functions = [new("shop", "vat", [("a", CqlType.Of("int"))], CqlType.Of("int"), "lua", "", true)]
    }]);

    [Theory]
    [InlineData("SELECT * FROM shop.or|", "orders", "FROM")]
    [InlineData("SELECT * FROM |", "orders", "WHERE")]
    [InlineData("SELECT to| FROM shop.orders", "total", "orders")]
    [InlineData("SELECT * FROM orders WHERE i|", "id", "total")]
    [InlineData("SELECT v|", "vat()", "orders")]
    [InlineData("SELECT shop.v|", "vat()", "orders")]
    [InlineData("SELECT * FROM shop.|", "orders", "vat()")]
    public void Completion_follows_context(string marked, string expected, string absent)
    {
        var caret = marked.IndexOf('|');
        var items = CqlCompletion.Suggest(marked.Remove(caret, 1), caret, Schema, "shop").Items.Select(i => i.Text).ToArray();
        Assert.Contains(expected, items);
        Assert.DoesNotContain(absent, items);
    }

    [Fact]
    public void Completion_is_silent_inside_strings() => Assert.Empty(CqlCompletion.Suggest("SELECT 'fr", 10, Schema, null).Items);
}
