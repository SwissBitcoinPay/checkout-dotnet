using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sattleme.Checkout.Spec;

/// <summary>
/// The pinned copy of the specification (checkout-spec's PORTING.md, "The pinned copy of the
/// specification"): spec/ holds the files its manifest.json lists, unchanged, and spec/PIN.json
/// says which commit they come from, with the SHA-256 of each. The tests run <see cref="Check"/>
/// too (SpecPinTests).
/// </summary>
public static class SpecCopy
{
    /// <summary>The repository the copy comes from.</summary>
    public const string Repository = "https://github.com/sattleme/checkout-spec";

    /// <summary>The file of the copy that pins it.</summary>
    public const string Pin = "PIN.json";

    /// <summary>
    /// What differs between the copy at <paramref name="copy"/> and its PIN.json: empty when the
    /// copy is the pinned one (every file of PIN.json there with its SHA-256, and no other file).
    /// </summary>
    public static IReadOnlyList<string> Check(string copy)
    {
        var problems = new List<string>();
        var pinPath = Path.Combine(copy, Pin);
        if (!File.Exists(pinPath))
        {
            problems.Add($"{Pin} is missing");
            return problems;
        }
        using var pin = JsonDocument.Parse(File.ReadAllBytes(pinPath));
        var root = pin.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            problems.Add($"{Pin} is not an object");
            return problems;
        }
        if (Text(root, "repository") != Repository)
        {
            problems.Add($"{Pin}: repository is not {Repository}");
        }
        if (!Regex.IsMatch(Text(root, "commit") ?? "", "^[0-9a-f]{40}$"))
        {
            problems.Add($"{Pin}: commit is not a commit");
        }
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("files", out var listed) && listed.ValueKind == JsonValueKind.Object)
        {
            foreach (var file in listed.EnumerateObject())
            {
                files[file.Name] = file.Value.ValueKind == JsonValueKind.String ? file.Value.GetString()! : "";
            }
        }
        else
        {
            problems.Add($"{Pin}: no files");
        }
        foreach (var (file, hash) in files)
        {
            var path = Path.Combine(copy, file);
            if (!File.Exists(path))
            {
                problems.Add($"{file} is missing");
            }
            else if (Sha256(path) != hash)
            {
                problems.Add($"{file} differs from {Pin}");
            }
        }
        foreach (var file in FilesUnder(copy))
        {
            if (file != Pin && !files.ContainsKey(file))
            {
                problems.Add($"{file} is not in {Pin}");
            }
        }
        return problems;
    }

    /// <summary>The SHA-256 (lowercase hex) of the file at <paramref name="path"/>.</summary>
    public static string Sha256(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    /// <summary>Every file under <paramref name="directory"/>, relative to it with "/", sorted.</summary>
    public static IReadOnlyList<string> FilesUnder(string directory) =>
        Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/'))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
