using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Sattleme.Checkout.Internal;
using Xunit;

namespace Sattleme.Checkout.Tests;

/// <summary>
/// JSON as SPEC.md §2 reads it everywhere (an answer, a record, a stored invoice), as JavaScript
/// does: the last member of a name counts, a number is a double whatever its spelling, a boolean is
/// never a number, a lone surrogate stays one; RFC 8259 and nothing more; and as JavaScript's
/// JSON.stringify writes it.
/// </summary>
public sealed class JsonTests
{
    private static JsonObject Object(string text) => Assert.IsType<JsonObject>(Json.Parse(text));

    [Fact]
    public void Takes_the_last_member_of_a_name_names_differing_in_case_being_others()
    {
        var value = Object("""{"a":1,"A":2,"a":3}""");
        Assert.Equal(3, JsonRead.SafeInteger(value["a"]));
        Assert.Equal(2, JsonRead.SafeInteger(value["A"]));
        // The name keeps the place it first had, as a JavaScript object does.
        Assert.Equal(["a", "A"], value.Names);
        Assert.Equal("""{"a":3,"A":2}""", value.Write());
    }

    [Theory]
    [InlineData("500")]
    [InlineData("500.0")]
    [InlineData("5e2")]
    [InlineData("5E+2")]
    [InlineData("50000e-2")]
    public void Reads_a_number_as_its_value_whatever_its_spelling(string spelling) =>
        Assert.Equal(500, JsonRead.SafeInteger(Object($$"""{"n":{{spelling}}}""")["n"]));

    [Fact]
    public void Reads_numbers_as_doubles_and_bounds_integers()
    {
        // Beyond 2^53, no integer this document asks for: never rounded into one.
        Assert.Null(JsonRead.SafeInteger(Object("""{"n":9007199254740992}""")["n"]));
        Assert.Equal(9_007_199_254_740_991, JsonRead.SafeInteger(Object("""{"n":9007199254740991}""")["n"]));
        Assert.Null(JsonRead.SafeInteger(Object("""{"n":1.5}""")["n"]));
        Assert.Equal(double.PositiveInfinity, JsonRead.Number(Object("""{"n":1e400}""")["n"]));
        Assert.Null(JsonRead.SafeInteger(Object("""{"n":1e400}""")["n"]));
        Assert.Equal(0, JsonRead.SafeInteger(Object("""{"n":-0}""")["n"]));
        // A boolean is never a number, nor a string of digits one.
        Assert.Null(JsonRead.SafeInteger(Object("""{"n":true}""")["n"]));
        Assert.Null(JsonRead.SafeInteger(Object("""{"n":"500"}""")["n"]));
    }

    [Fact]
    public void Keeps_a_lone_surrogate_an_escape_makes_and_writes_it_escaped()
    {
        var value = Object("""{"s":"a\ud800b","t":"\ud83d\ude00"}""");
        Assert.Equal("a\ud800b", JsonRead.String(value["s"]));
        Assert.Equal("😀", JsonRead.String(value["t"]));
        Assert.Equal("""{"s":"a\ud800b","t":"😀"}""", value.Write());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("{")]
    [InlineData("""{"a":1,}""")]
    [InlineData("[1,]")]
    [InlineData("{'a':1}")]
    [InlineData("""{"a":NaN}""")]
    [InlineData("""{"a":Infinity}""")]
    [InlineData("""{"a":01}""")]
    [InlineData("""{"a":+1}""")]
    [InlineData("""{"a":.5}""")]
    [InlineData("""{"a":1.}""")]
    [InlineData("""{"a":1e}""")]
    [InlineData("""{"a":1} // comment""")]
    [InlineData("""{"a":1}{"b":2}""")]
    [InlineData("""{"a":"\u00"}""")]
    [InlineData("""{"a":"\x41"}""")]
    [InlineData("{\"a\":\"line\nbreak\"}")]
    [InlineData("{\"a\":\"tab\there\"}")]
    [InlineData("\u00a0{}")]
    [InlineData("\ufeff{}")]
    [InlineData("{}\u2028")]
    [InlineData("[01]")]
    [InlineData("""{"a":-01}""")]
    [InlineData("""{"a":00}""")]
    [InlineData("[1,2,]")]
    [InlineData("""{"a":[1],}""")]
    [InlineData("[1,\u00a02]")]
    [InlineData("{\"a\":\ufeff1}")]
    [InlineData("{\"a\"\u00a0:1}")]
    [InlineData("[1]\ufeff")]
    [InlineData("[1\u2003]")]
    [InlineData("[1\v]")]
    [InlineData("[1\f]")]
    [InlineData("tru")]
    [InlineData("nul")]
    [InlineData("""{"a" 1}""")]
    [InlineData("""{1:1}""")]
    public void Refuses_what_is_not_rfc_8259(string text) => Assert.Null(Json.Parse(text));

    [Fact]
    public void Takes_rfc_8259_whitespace_alone()
    {
        Assert.NotNull(Json.Parse(" \t\r\n{ \"a\" : [ 1 , 2 ] }\n"));
        Assert.Equal("""{"a":"\/"}""".Replace("\\/", "/", StringComparison.Ordinal), Json.Parse("""{"a":"\/"}""")!.Write());
    }

    [Fact]
    public void Reads_strict_utf8_and_keeps_a_byte_order_mark_as_a_character()
    {
        Assert.NotNull(Json.Parse("{\"a\":\"é\"}"u8));
        // Invalid UTF-8 (a lone continuation byte, an overlong form, a surrogate's encoding): no JSON.
        Assert.Null(Json.Parse(new byte[] { (byte)'"', 0x80, (byte)'"' }));
        Assert.Null(Json.Parse(new byte[] { (byte)'"', 0xc0, 0xaf, (byte)'"' }));
        Assert.Null(Json.Parse(new byte[] { (byte)'"', 0xed, 0xa0, 0x80, (byte)'"' }));
        // A byte order mark is U+FEFF, which JSON's whitespace is not (only an HTTP body drops one).
        Assert.Null(Json.Parse([0xef, 0xbb, 0xbf, .. "{}"u8]));
        Assert.Equal("\ufeffx", JsonRead.String(Json.Parse([(byte)'"', 0xef, 0xbb, 0xbf, (byte)'x', (byte)'"'])));
    }

    /// <summary>Arrays and objects nested <paramref name="depth"/> deep, every other level an object.</summary>
    private static string Nested(int depth)
    {
        var open = new StringBuilder();
        var close = new StringBuilder();
        for (var level = 0; level < depth; level++)
        {
            open.Append(level % 2 == 0 ? "[" : "{\"a\":");
            close.Insert(0, level % 2 == 0 ? "]" : "}");
        }
        return open.Append("\"[{x\\\"}]\"").Append(close).ToString();
    }

    [Fact]
    public void Reads_arrays_and_objects_nested_64_deep_counted_together_and_no_deeper()
    {
        // SPEC.md §2: a text nested more than 64 deep is not JSON, as a pre-scan tells (brackets in
        // a string, an escaped quote's included, count for nothing).
        var deepest = Json.Parse(Nested(64));
        Assert.NotNull(deepest);
        Assert.Equal(Nested(64), deepest.Write());
        Assert.Null(Json.Parse(Nested(65)));
        Assert.Null(Json.Parse(new string('[', 65) + new string(']', 65)));
        Assert.NotNull(Json.Parse(new string('[', 64) + new string(']', 64)));
        Assert.Null(Json.Parse(Encoding.UTF8.GetBytes(Nested(65))));
        Assert.True(Json.NestsTooDeep(Nested(65)));
        Assert.False(Json.NestsTooDeep(Nested(64)));
        // Siblings do not add up: 64 deep twice over.
        Assert.NotNull(Json.Parse($"[{Nested(63)},{Nested(63)}]"));
    }

    [Fact]
    public void Has_a_reader_that_takes_any_depth_without_recursion()
    {
        // The reader itself takes at least 65 levels (and far more): only the pre-scan bounds them.
        const int Depth = 200_000;
        var text = new string('[', Depth) + new string(']', Depth);
        var watch = Stopwatch.StartNew();
        var value = new JsonReader(text).ReadDocument();
        Assert.Equal(text, value.Write());
        Assert.Equal(Nested(65), new JsonReader(Nested(65)).ReadDocument().Write());
        Assert.True(watch.ElapsedMilliseconds < 5000, $"{watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Reads_an_integer_of_any_length_as_a_double()
    {
        // 5000 digits: beyond a double, Infinity (as JavaScript reads it); never an error.
        var huge = "1" + new string('0', 4999);
        Assert.Equal(double.PositiveInfinity, JsonRead.Number(Object($$"""{"n":{{huge}}}""")["n"]));
        Assert.Equal(double.NegativeInfinity, JsonRead.Number(Object($$"""{"n":-{{huge}}}""")["n"]));
        var long300 = "9" + new string('7', 299);
        Assert.Equal(double.Parse(long300, System.Globalization.CultureInfo.InvariantCulture), JsonRead.Number(Object($$"""{"n":{{long300}}}""")["n"]));
        Assert.Equal(double.PositiveInfinity, JsonRead.Number(Object("""{"n":1e400}""")["n"]));
        Assert.Equal(double.NegativeInfinity, JsonRead.Number(Object("""{"n":-1e400}""")["n"]));
        Assert.Null(JsonRead.SafeInteger(Object($$"""{"n":{{huge}}}""")["n"]));
    }

    [Fact]
    public void Takes_a_member_name_holding_u_0000_for_an_ordinary_name()
    {
        var value = Object("""{"\u0000":1,"a\u0000b":2,"":3}""");
        Assert.Equal(["\0", "a\0b", ""], value.Names);
        Assert.Equal(1, JsonRead.SafeInteger(value["\0"]));
        Assert.Equal(2, JsonRead.SafeInteger(value["a\0b"]));
        Assert.Equal("""{"\u0000":1,"a\u0000b":2,"":3}""", value.Write());
    }

    [Theory]
    [InlineData(100d, "100")]
    [InlineData(0.1, "0.1")]
    [InlineData(-0d, "0")]
    [InlineData(1e21, "1e+21")]
    [InlineData(1e20, "100000000000000000000")]
    [InlineData(5e-7, "5e-7")]
    [InlineData(0.000001, "0.000001")]
    [InlineData(123456789012345680000d, "123456789012345680000")]
    [InlineData(2.5, "2.5")]
    [InlineData(9007199254740993d, "9007199254740992")]
    public void Writes_numbers_as_javascript_does(double value, string written) =>
        Assert.Equal(written, new JsonNumber(value).Write());

    [Fact]
    public void Writes_strings_as_json_stringify_does()
    {
        Assert.Equal("\"\\\"\\\\\\b\\f\\n\\r\\t\\u0001\\u001f é/\u2028\"", Json.Of("\"\\\b\f\n\r\t\u0001\u001f é/\u2028").Write());
        Assert.Equal("\"\\udc00\\ud800\"", Json.Of("\udc00\ud800").Write());
    }

    [Fact]
    public void Holds_what_a_relay_may_send_in_a_message_of_1_mib()
    {
        // A string of a mebibyte of escapes reads back as it was written.
        var big = string.Concat(Enumerable.Repeat("\\u0041", (1 << 20) / 6));
        var value = Json.Parse($"[\"{big}\"]");
        Assert.Equal((1 << 20) / 6, JsonRead.String(Assert.IsType<JsonArray>(value)[0])!.Length);
        Assert.True(Encoding.UTF8.GetByteCount(big) <= 1 << 20);
    }

    public static TheoryData<string> Escapes => new() { "\\u0000", "\\u0000é" };

    [Theory]
    [MemberData(nameof(Escapes))]
    public void Reads_a_string_of_1_mib_of_escapes_in_time_linear_in_its_size(string unit)
    {
        // SPEC.md §13, Limits: reading what a relay or a server sends costs time linear in its size.
        // A reader that indexes characters from the start of its text at each escape is quadratic:
        // seconds, minutes, for a message of 1 MiB. Here, as .NET's own parser does, far less.
        var count = (1 << 20) / Encoding.UTF8.GetByteCount(unit);
        var text = "\"" + string.Concat(Enumerable.Repeat(unit, count)) + "\"";
        Assert.True(Encoding.UTF8.GetByteCount(text) <= (1 << 20) + 2);
        var watch = Stopwatch.StartNew();
        using (System.Text.Json.JsonDocument.Parse(text))
        {
        }
        var platform = watch.ElapsedMilliseconds;
        watch.Restart();
        var value = Assert.IsType<JsonString>(Json.Parse(text));
        var elapsed = watch.ElapsedMilliseconds;
        Assert.Equal(count * (unit.Length == 6 ? 1 : 2), value.Value.Length);
        Assert.True(elapsed < 2000, $"{elapsed} ms ({platform} ms for System.Text.Json)");
    }
}
