using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Sattleme.Checkout.Internal;
using Sattleme.Checkout.Internal.Crypto;
using Sattleme.Checkout.Internal.Nostr;
using Xunit;

namespace Sattleme.Checkout.Tests.Helpers;

/// <summary>
/// The pinned copy of the specification (spec/, PIN.json): its vectors, read from the repository,
/// never from the network, never edited here (SpecPinTests).
/// </summary>
internal static class Vectors
{
    /// <summary>The repository: the nearest directory up from the tests holding the solution.</summary>
    public static string Root { get; } = FindRoot();

    public static string SpecDir => Path.Combine(Root, "spec");

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Sattleme.Checkout.sln")))
            {
                return directory.FullName;
            }
        }
        throw new InvalidOperationException("No Sattleme.Checkout.sln above the tests");
    }

    /// <summary>A file of the pinned copy as text (<paramref name="path"/> relative to spec/).</summary>
    public static string Text(string path) => File.ReadAllText(Path.Combine(SpecDir, path));

    /// <summary>A file of the pinned copy, as the package reads JSON (§2: the last of a name counts, numbers are doubles).</summary>
    internal static JsonObject Read(string path) =>
        Json.Parse(File.ReadAllBytes(Path.Combine(SpecDir, path))) as JsonObject ?? throw new InvalidDataException($"{path} is not a JSON object");

    /// <summary>The cases of <paramref name="path"/> at <paramref name="name"/> (an array), for a theory: their indices and names.</summary>
    public static TheoryData<int, string> Cases(string path, string name = "cases") => RowsOf((JsonArray)Read(path)[name]!);

    /// <summary>The cases of <paramref name="path"/> at <paramref name="name"/> for which <paramref name="where"/> holds, by their indices among all.</summary>
    public static TheoryData<int, string> Cases(string path, string name, Func<JsonObject, bool> where) =>
        RowsOf((JsonArray)Read(path)[name]!, where);

    private static TheoryData<int, string> RowsOf(JsonArray cases, Func<JsonObject, bool>? where = null)
    {
        var rows = new TheoryData<int, string>();
        for (var index = 0; index < cases.Count; index++)
        {
            if (where is null || (cases[index] is JsonObject c && where(c)))
            {
                rows.Add(index, NameOf(cases[index]));
            }
        }
        return rows;
    }

    /// <summary>What names a case in the test's display: its <c>name</c>, else its JSON (cut).</summary>
    private static string NameOf(Json value)
    {
        var text = value is JsonObject o && JsonRead.String(o["name"]) is { } name ? name : value.Write();
        return text.Length > 100 ? text[..100] + "…" : text;
    }

    /// <summary>The case <paramref name="index"/> of <paramref name="path"/> at <paramref name="name"/>.</summary>
    internal static JsonObject Case(string path, int index, string name = "cases") => (JsonObject)((JsonArray)Read(path)[name]!)[index];

    /// <summary>The cases of a list nested in <paramref name="path"/> (<paramref name="names"/> from the root).</summary>
    public static TheoryData<int, string> NestedCases(string path, params string[] names)
    {
        Json? value = Read(path);
        foreach (var name in names)
        {
            value = ((JsonObject)value!)[name];
        }
        return RowsOf((JsonArray)value!);
    }

    internal static JsonObject NestedCase(string path, int index, params string[] names)
    {
        Json? value = Read(path);
        foreach (var name in names)
        {
            value = ((JsonObject)value!)[name];
        }
        return (JsonObject)((JsonArray)value!)[index];
    }

    /// <summary>A string member.</summary>
    internal static string S(this JsonObject value, string name) => JsonRead.String(value[name]) ?? throw new InvalidDataException($"{name} is not a string");

    /// <summary>A string member, or null.</summary>
    internal static string? SOrNull(this JsonObject value, string name) => JsonRead.String(value[name]);

    /// <summary>An integer member.</summary>
    internal static long L(this JsonObject value, string name) => JsonRead.SafeInteger(value[name]) ?? throw new InvalidDataException($"{name} is not an integer");

    /// <summary>An object member.</summary>
    internal static JsonObject O(this JsonObject value, string name) => value[name] as JsonObject ?? throw new InvalidDataException($"{name} is not an object");

    /// <summary>An array member.</summary>
    internal static JsonArray A(this JsonObject value, string name) => value[name] as JsonArray ?? throw new InvalidDataException($"{name} is not an array");

    /// <summary>A string array member.</summary>
    internal static List<string> Strings(this JsonObject value, string name) => [.. value.A(name).Items.Select(item => JsonRead.String(item)!)];

    /// <summary>Two JSON values are equal as JSON (members in any order; numbers by value).</summary>
    internal static bool JsonEquals(Json? a, Json? b) => (a, b) switch
    {
        (null, null) => true,
        (JsonNull, JsonNull) => true,
        (JsonBool x, JsonBool y) => x.Value == y.Value,
        (JsonNumber x, JsonNumber y) => x.Value.Equals(y.Value),
        (JsonString x, JsonString y) => x.Value == y.Value,
        (JsonArray x, JsonArray y) => x.Count == y.Count && x.Items.Zip(y.Items).All(pair => JsonEquals(pair.First, pair.Second)),
        (JsonObject x, JsonObject y) => x.Count == y.Count && x.Names.All(name => y.Has(name) && JsonEquals(x[name], y[name])),
        _ => false,
    };

    /// <summary>The JSON of <paramref name="value"/> with its members sorted: for an assertion's message.</summary>
    internal static string Canonical(Json? value) => value switch
    {
        null => "undefined",
        JsonObject o => "{" + string.Join(",", o.Names.OrderBy(name => name, StringComparer.Ordinal).Select(name => $"\"{name}\":{Canonical(o[name])}")) + "}",
        JsonArray a => "[" + string.Join(",", a.Items.Select(Canonical)) + "]",
        _ => value.Write(),
    };

    /// <summary>An event of the vectors, as the package's event (checked: its id and signature).</summary>
    internal static NostrEvent EventOf(Json value) => Events.Valid(value) ?? throw new InvalidDataException("not a valid event");

    /// <summary>The bytes of hex <paramref name="hex"/>.</summary>
    public static byte[] Hex(string hex) => Internal.Text.FromHex(hex);
}

/// <summary>A declaration, opened as the merchant's app does: with the registry key and the reading key.</summary>
internal static class Owner
{
    public static JsonObject OpenAsOwner(NostrEvent @event, byte[] registryKey, byte[] readerSecret)
    {
        var address = @event.TagValue("d")!;
        var outside = (JsonObject)Json.Parse(Nip44.Decrypt(@event.Content, Derive.OuterKey(registryKey, address, @event.Pubkey)))!;
        if (JsonRead.String(outside["t"]) != "registry-declaration")
        {
            throw new InvalidDataException("Not a declaration");
        }
        var sealedText = JsonRead.String(((JsonObject)outside["v"]!)["sealed"])!;
        return (JsonObject)Json.Parse(Nip44.Decrypt(sealedText, Nip44.ConversationKey(readerSecret, @event.Pubkey)))!;
    }

    public static JsonObject OpenAsOwner(JsonObject @event, byte[] registryKey, byte[] readerSecret) =>
        OpenAsOwner(Vectors.EventOf(@event), registryKey, readerSecret);
}
