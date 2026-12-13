// <copyright file="ReferenceTreeLoader.cs" company="Datadog">
// Unless explicitly stated otherwise all files in this repository are licensed under the Apache 2 License.
// This product includes software developed at Datadog (https://www.datadoghq.com/). Copyright 2022 Datadog, Inc.
// </copyright>

using System.Text;
using System.Text.Json;

namespace ReferenceChainModel;

/// <summary>
/// Loads a <see cref="ReferenceTree"/> from JSON content or a file path.
/// </summary>
public static class ReferenceTreeLoader
{
    // Each level adds an object and a child array. The last expanded level
    // (128) still emits its children, plus the document and roots array.
    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 512, AllowDuplicateProperties = false };

    /// <summary>
    /// Parse a reference tree from a JSON string.
    /// </summary>
    public static ReferenceTree Load(string jsonContent)
    {
        using var doc = JsonDocument.Parse(jsonContent, JsonOptions);
        return ParseDocument(doc);
    }

    /// <summary>
    /// Load a reference tree from a file on disk.
    /// Auto-detects binary (DDRT magic) vs JSON format.
    /// </summary>
    public static ReferenceTree LoadFromFile(string path)
    {
        using var fs = File.OpenRead(path);
        Span<byte> header = stackalloc byte[4];
        var length = fs.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        fs.Position = 0;
        if (header[..length].SequenceEqual("DDRT"u8))
        {
            return ReferenceTreeBinaryLoader.Load(fs);
        }

        // Accept the UTF-8 preamble without switching to a replacement decoder.
        using var reader = new StreamReader(fs, new UTF8Encoding(true, true), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        return Load(reader.ReadToEnd());
    }

    private static ReferenceTree ParseDocument(JsonDocument doc)
    {
        var root = doc.RootElement;

        int version = root.TryGetProperty("v", out var vProp) ? vProp.GetInt32() : 0;

        // Parse the type table ("tt" array)
        var typeTable = Array.Empty<string>();
        if (root.TryGetProperty("tt", out var ttProp))
        {
            typeTable = new string[ttProp.GetArrayLength()];
            int i = 0;
            foreach (var entry in ttProp.EnumerateArray())
            {
                typeTable[i++] = entry.GetString() ?? string.Empty;
            }
        }

        // Parse the roots array ("r")
        var roots = new List<ReferenceRootNode>();
        if (!root.TryGetProperty("r", out var rProp))
        {
            throw new InvalidDataException("Missing reference tree roots.");
        }

        foreach (var rootElement in rProp.EnumerateArray())
        {
            roots.Add(ParseRootNode(rootElement));
        }

        return new ReferenceTree(version, typeTable, roots);
    }

    private static ReferenceRootNode ParseRootNode(JsonElement element)
    {
        int typeIndex = element.TryGetProperty("t", out var tProp) ? tProp.GetInt32() : -1;
        if (!element.TryGetProperty("c", out var cProp) || cProp.GetString() is not { } categoryCode ||
            !element.TryGetProperty("ic", out var icProp))
        {
            throw new InvalidDataException("Missing root category or instance count.");
        }

        long instanceCount = icProp.GetInt64();
        long totalSize = element.TryGetProperty("ts", out var tsProp) ? tsProp.GetInt64() : 0;
        string? fieldName = element.TryGetProperty("fn", out var fnProp) ? fnProp.GetString() : null;

        var children = ParseChildren(element);

        return new ReferenceRootNode(typeIndex, instanceCount, totalSize, categoryCode, fieldName, children);
    }

    private static ReferenceNode ParseNode(JsonElement element)
    {
        int typeIndex = element.TryGetProperty("t", out var tProp) ? tProp.GetInt32() : -1;
        long instanceCount = element.TryGetProperty("ic", out var icProp) ? icProp.GetInt64() : 0;
        long totalSize = element.TryGetProperty("ts", out var tsProp) ? tsProp.GetInt64() : 0;

        var children = ParseChildren(element);

        return new ReferenceNode(typeIndex, instanceCount, totalSize, children);
    }

    private static IReadOnlyList<ReferenceNode> ParseChildren(JsonElement element)
    {
        if (!element.TryGetProperty("ch", out var chProp))
        {
            return Array.Empty<ReferenceNode>();
        }

        var children = new List<ReferenceNode>();
        foreach (var childElement in chProp.EnumerateArray())
        {
            children.Add(ParseNode(childElement));
        }

        return children;
    }
}
