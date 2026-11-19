using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Sattleme.Checkout.Spec;

/// <summary>
/// <c>check</c>: whether spec/ is PIN.json's, file for file (SpecPinTests runs it too).
/// <c>import &lt;checkout-spec clone&gt;</c>: replaces spec/ with the files of a clean clone, at the
/// commit it is on, and writes PIN.json. The clone's manifest.json must be its files'. Clone and
/// check out the version yourself: no network.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        var root = RepositoryRoot();
        var copy = Path.Combine(root, "spec");
        if (args is ["check"])
        {
            var problems = SpecCopy.Check(copy);
            foreach (var problem in problems)
            {
                Console.Error.WriteLine(problem);
            }
            if (problems.Count == 0)
            {
                Console.WriteLine("spec/ is the copy PIN.json pins");
            }
            return problems.Count == 0 ? 0 : 1;
        }
        if (args is ["import", var clone])
        {
            var (version, commit) = Import(Path.GetFullPath(clone), copy);
            Console.WriteLine($"spec/ is checkout-spec {version} at {commit}");
            return 0;
        }
        Console.Error.WriteLine("Usage: dotnet run --project tools/Sattleme.Checkout.Spec -- check | import <checkout-spec clone>");
        return 2;
    }

    /// <summary>The repository: the nearest directory up from here holding the solution.</summary>
    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(Environment.CurrentDirectory); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Sattleme.Checkout.sln")))
            {
                return directory.FullName;
            }
        }
        throw new InvalidOperationException("Run it inside the repository (no Sattleme.Checkout.sln found)");
    }

    private static (string Version, string Commit) Import(string clone, string copy)
    {
        if (Git(clone, "status", "--porcelain") != "")
        {
            throw new InvalidOperationException($"{clone} is not clean");
        }
        var commit = Git(clone, "rev-parse", "HEAD");
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(clone, "manifest.json")));
        var files = new List<(string File, string Hash)>();
        foreach (var file in manifest.RootElement.GetProperty("files").EnumerateObject())
        {
            var hash = file.Value.GetString()!;
            if (SpecCopy.Sha256(Path.Combine(clone, file.Name)) != hash)
            {
                throw new InvalidOperationException($"{file.Name} is not the manifest's");
            }
            files.Add((file.Name, hash));
        }
        if (Directory.Exists(copy))
        {
            Directory.Delete(copy, recursive: true);
        }
        foreach (var (file, _) in files)
        {
            var target = Path.Combine(copy, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(clone, file), target);
        }
        var version = manifest.RootElement.GetProperty("version").GetString()!;
        var protocol = manifest.RootElement.GetProperty("protocol").GetInt32();
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions
        {
            Indented = true,
            NewLine = "\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            writer.WriteStartObject();
            writer.WriteString("repository", SpecCopy.Repository);
            writer.WriteString("commit", commit);
            writer.WriteString("version", version);
            writer.WriteNumber("protocol", protocol);
            writer.WriteStartObject("files");
            foreach (var (file, hash) in files)
            {
                writer.WriteString(file, hash);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        File.WriteAllText(Path.Combine(copy, SpecCopy.Pin), Encoding.UTF8.GetString(output.ToArray()) + "\n");
        return (version, commit);
    }

    private static string Git(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add("-C");
        start.ArgumentList.Add(directory);
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        using var git = Process.Start(start) ?? throw new InvalidOperationException("git did not start");
        var text = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        if (git.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed in {directory}");
        }
        return text.Trim();
    }
}
