using Soenneker.Extensions.ValueTask;
using Soenneker.Extensions.Task;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.PooledStringBuilders;

namespace Soenneker.Quark.Gen.SimpleIcons.BuildTasks;

/// <inheritdoc cref="Abstract.ISimpleIconsWriteRunner" />
public sealed partial class SimpleIconsWriteRunner : Abstract.ISimpleIconsWriteRunner
{
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IFileUtil _fileUtil;

    [GeneratedRegex(
        @"<SimpleIcon\b[^>]*\bName\s*=\s*""(?!@)([A-Za-z_][A-Za-z0-9_]*)""",
        RegexOptions.CultureInvariant)]
    private static partial Regex RazorSimpleIconNamePattern();

    private static readonly HashSet<string> _cSharpKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const", "continue", "decimal",
        "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float",
        "for", "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace", "new",
        "null", "object", "operator", "out", "override", "params", "private", "protected", "public", "readonly", "ref", "return",
        "sbyte", "sealed", "short", "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try",
        "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while"
    };

    public SimpleIconsWriteRunner(IDirectoryUtil directoryUtil, IFileUtil fileUtil)
    {
        _directoryUtil = directoryUtil;
        _fileUtil = fileUtil;
    }

    public async ValueTask<int> Run(string[] args, CancellationToken cancellationToken)
    {
        Dictionary<string, string> map = ParseArgs(args);

        if (!map.TryGetValue("--projectDir", out string? projectDir) || string.IsNullOrWhiteSpace(projectDir))
            return Fail("Missing required --projectDir");

        projectDir = Path.GetFullPath(projectDir.Trim().Trim('"'));

        if (!await _directoryUtil.Exists(projectDir, cancellationToken).NoSync())
            return Fail($"Project directory does not exist: {projectDir}");

        string outputPath = map.TryGetValue("--output", out string? outVal) && !string.IsNullOrWhiteSpace(outVal)
            ? Path.GetFullPath(outVal.Trim().Trim('"'))
            : Path.Combine(projectDir, "obj", "Generated", "SimpleIconSvgMap.g.cs");

        string resourcesDir = map.TryGetValue("--resourcesPath", out string? resPath) && !string.IsNullOrWhiteSpace(resPath)
            ? Path.GetFullPath(resPath.Trim().Trim('"'))
            : Path.Combine(projectDir, "Resources");

        string outputRoot = Path.GetDirectoryName(outputPath) ?? _directoryUtil.GetWorkingDirectory();
        string providerPath = Path.Combine(outputRoot, "SimpleIconSvgProvider.g.cs");
        string extensionsPath = Path.Combine(outputRoot, "SimpleIconServiceCollectionExtensions.g.cs");
        string hashPath = Path.Combine(outputRoot, "simpleicons-generator.inputs.hash");
        string inputHash = await ComputeInputHash(projectDir, resourcesDir, cancellationToken).NoSync();

        if (await CanSkipGeneration(inputHash, hashPath, outputPath, providerPath, extensionsPath, cancellationToken).NoSync())
            return 0;

        HashSet<string> icons = await CollectIconsFromProject(projectDir, cancellationToken).NoSync();

        if (icons.Count > 0 && !await HasSvgResources(resourcesDir, cancellationToken).NoSync())
            return Fail($"Simple Icons resources directory contains no SVG files: {resourcesDir}. Check the Soenneker.SimpleIcons.Icons package contentFiles path.");

        await _directoryUtil.Create(outputRoot, log: false, cancellationToken).NoSync();

        string content = await GenerateSimpleIconSvgMap(icons, resourcesDir, cancellationToken).NoSync();
        await _fileUtil.WriteAtomically(outputPath, content, log: false, cancellationToken).NoSync();
        await _fileUtil.WriteAtomically(providerPath, GenerateSimpleIconSvgProvider(), log: false, cancellationToken).NoSync();
        await _fileUtil.WriteAtomically(extensionsPath, GenerateSimpleIconServiceCollectionExtensions(), log: false, cancellationToken).NoSync();
        await _fileUtil.WriteAtomically(hashPath, inputHash, log: false, cancellationToken).NoSync();

        return 0;
    }

    private async ValueTask<bool> CanSkipGeneration(string inputHash, string hashPath, string outputPath, string providerPath, string extensionsPath,
        CancellationToken cancellationToken)
    {
        if (!await _fileUtil.Exists(outputPath, cancellationToken).NoSync() || !await _fileUtil.Exists(providerPath, cancellationToken).NoSync() ||
            !await _fileUtil.Exists(extensionsPath, cancellationToken).NoSync() || !await _fileUtil.Exists(hashPath, cancellationToken).NoSync())
            return false;

        string previousHash = (await _fileUtil.Read(hashPath, log: false, cancellationToken).NoSync()).Trim();
        return string.Equals(previousHash, inputHash, StringComparison.Ordinal);
    }

    private async ValueTask<string> ComputeInputHash(string projectDir, string resourcesDir, CancellationToken cancellationToken)
    {
        var entries = new List<string>();
        AddFileMetadataEntries(entries, projectDir, [".cs", ".razor"], cancellationToken);
        AddFileMetadataEntries(entries, resourcesDir, [".svg"], cancellationToken);

        string assemblyLocation = System.IO.Path.Combine(AppContext.BaseDirectory, typeof(SimpleIconsWriteRunner).Assembly.GetName().Name + ".dll");
        if (!System.IO.File.Exists(assemblyLocation))
            assemblyLocation = Environment.ProcessPath ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(assemblyLocation) && await _fileUtil.Exists(assemblyLocation, cancellationToken).NoSync())
            entries.Add(BuildMetadataEntry("buildtasks", assemblyLocation, "buildtasks"));

        entries.Sort(StringComparer.Ordinal);

        return MetadataHash.Compute(entries);
    }

    private static void AddFileMetadataEntries(List<string> entries, string rootDir, string[] extensions, CancellationToken cancellationToken)
    {
        foreach ((string file, long length, long lastWriteTimeTicks) in ProjectFileEnumerator.EnumerateMetadata(rootDir, extensions, cancellationToken))
        {
            ReadOnlySpan<char> actualExtension = Path.GetExtension(file.AsSpan());
            foreach (string extension in extensions)
            {
                if (!actualExtension.Equals(extension, StringComparison.OrdinalIgnoreCase))
                    continue;

                entries.Add(ProjectFileEnumerator.MetadataEntry(rootDir, file, extension, length, lastWriteTimeTicks));
                break;
            }
        }
    }

    private async ValueTask<bool> HasSvgResources(string resourcesDir, CancellationToken cancellationToken)
    {
        return await _directoryUtil.Exists(resourcesDir, cancellationToken).NoSync() &&
               (await _directoryUtil.GetFilesByExtension(resourcesDir, ".svg", cancellationToken: cancellationToken).NoSync()).Count > 0;
    }

    private static string BuildMetadataEntry(string rootDir, string filePath, string category)
    {
        var info = new FileInfo(filePath);
        string relativePath = Path.GetRelativePath(rootDir, filePath).Replace('\\', '/');
        return string.Create(CultureInfo.InvariantCulture, $"{category}|{relativePath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}");
    }

    private async Task<HashSet<string>> CollectIconsFromProject(string projectDir, CancellationToken ct)
    {
        var icons = new HashSet<string>(StringComparer.Ordinal);
        IEnumerable<string> files = ProjectFileEnumerator.EnumerateByExtensions(projectDir, [".cs", ".razor"], ct);

        foreach (string file in files)
        {
            ct.ThrowIfCancellationRequested();

            string content = await _fileUtil.Read(file, log: false, ct).NoSync();

            IconUsageScanner.Collect(content, "SimpleIcon.", icons);

            if (Path.GetExtension(file.AsSpan()).Equals(".razor", StringComparison.OrdinalIgnoreCase))
            {
                for (Match match = RazorSimpleIconNamePattern().Match(content); match.Success; match = match.NextMatch())
                {
                    icons.GetAlternateLookup<ReadOnlySpan<char>>().Add(match.Groups[1].ValueSpan);
                }
            }
        }

        return icons;
    }

    private async Task<string> GenerateSimpleIconSvgMap(HashSet<string> iconNames, string resourcesDir, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder(1024 + Math.Min(iconNames.Count, 128) * 256);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("namespace Soenneker.Quark.Gen.SimpleIcons.Generated;");
        sb.AppendLine();
        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// Maps Simple Icons enum names to SVG content from Soenneker.SimpleIcons.Icons.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine("internal static partial class SimpleIconSvgMap");
        sb.AppendLine("{");
        sb.AppendLine("    /// <summary>");
        sb.AppendLine("    /// Returns the SVG markup for the given Simple Icons enum name, or null if not found.");
        sb.AppendLine("    /// </summary>");
        sb.AppendLine("    public static string? GetSvg(string iconName)");
        sb.AppendLine("    {");
        sb.AppendLine("        return iconName switch");
        sb.AppendLine("        {");

        var sortedNames = new string[iconNames.Count];
        iconNames.CopyTo(sortedNames);
        Array.Sort(sortedNames, StringComparer.Ordinal);
        foreach (string iconName in sortedNames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string resourceName = ToResourceName(iconName);
            string path = Path.Combine(resourcesDir, resourceName + ".svg");
            if (!await _fileUtil.Exists(path, cancellationToken).NoSync())
                continue;

            string svgContent = await _fileUtil.Read(path, log: false, cancellationToken).NoSync();
            sb.Append("            \"").Append(iconName).Append("\" => \"");
            AppendEscaped(sb, svgContent);
            sb.AppendLine("\",");
        }

        sb.AppendLine("            _ => null");
        sb.AppendLine("        };");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string ToResourceName(string iconName)
    {
        string resourceName = iconName;

        if (resourceName.StartsWith("Icon", StringComparison.Ordinal) &&
            resourceName.Length > 4 &&
            char.IsDigit(resourceName[4]))
        {
            resourceName = resourceName[4..];
        }

        if (resourceName.EndsWith("Icon", StringComparison.Ordinal) &&
            resourceName.Length > 4)
        {
            string candidate = resourceName[..^4].ToLowerInvariant();
            if (_cSharpKeywords.Contains(candidate))
                resourceName = resourceName[..^4];
        }

        return resourceName.ToLowerInvariant();
    }

    private static readonly System.Buffers.SearchValues<char> _escapeChars = System.Buffers.SearchValues.Create("\\\"\r\n");

    private static void AppendEscaped(StringBuilder output, ReadOnlySpan<char> value)
    {
        int start = 0;
        while (start < value.Length)
        {
            int offset = value[start..].IndexOfAny(_escapeChars);
            if (offset < 0)
                break;

            int i = start + offset;
            char c = value[i];
            output.Append(value[start..i]).Append('\\').Append(c is '\r' or '\n' ? 'n' : c);
            if (c == '\r' && i + 1 < value.Length && value[i + 1] == '\n') i++;
            start = i + 1;
        }
        output.Append(value[start..]);
    }

    private static string GenerateSimpleIconSvgProvider()
    {
        using var sb = new PooledStringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using Soenneker.Quark.Gen.SimpleIcons.Abstractions;");
        sb.AppendLine();
        sb.AppendLine("namespace Soenneker.Quark.Gen.SimpleIcons.Generated;");
        sb.AppendLine();
        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// Implements <see cref=\"ISimpleIconsSvgProvider\"/> using the generated <see cref=\"SimpleIconSvgMap\"/>.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine("internal sealed class SimpleIconSvgProvider : ISimpleIconsSvgProvider");
        sb.AppendLine("{");
        sb.AppendLine("    public string? GetSvg(string iconName) => SimpleIconSvgMap.GetSvg(iconName);");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string GenerateSimpleIconServiceCollectionExtensions()
    {
        using var sb = new PooledStringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection.Extensions;");
        sb.AppendLine("using Soenneker.Quark.Gen.SimpleIcons.Abstractions;");
        sb.AppendLine();
        sb.AppendLine("namespace Soenneker.Quark.Gen.SimpleIcons.Generated;");
        sb.AppendLine();
        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// Extension methods for registering the generated Simple Icons SVG provider.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine("public static class SimpleIconServiceCollectionExtensions");
        sb.AppendLine("{");
        sb.AppendLine("    /// <summary>");
        sb.AppendLine("    /// Registers <see cref=\"ISimpleIconsSvgProvider\"/> and <see cref=\"SimpleIconSvgProvider\"/> as scoped.");
        sb.AppendLine("    /// </summary>");
        sb.AppendLine("    public static IServiceCollection AddSimpleIconsAsScoped(this IServiceCollection services)");
        sb.AppendLine("    {");
        sb.AppendLine("        services.TryAddScoped<ISimpleIconsSvgProvider, SimpleIconSvgProvider>();");
        sb.AppendLine("        return services;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal) && i + 1 < args.Length)
            {
                map[args[i]] = args[i + 1];
                i++;
            }
        }
        return map;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine($"Soenneker.Quark.Gen.SimpleIcons.BuildTasks: {message}");
        return 1;
    }
}
