using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.JsonElements;
using Soenneker.Extensions.String;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.Json;
using Soenneker.Utils.PooledStringBuilders;
using Soenneker.Utils.Yaml.Abstract;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Soenneker.Utils.Yaml;

public sealed class YamlUtil : IYamlUtil
{
    private static readonly SearchValues<char> _specialLineCharacters = SearchValues.Create("\t\v\f\u0085\u2028\u2029");
    private const string TabIndentReplacement = "  ";

    private static readonly ISerializer _serializer = new SerializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance)
                                                                             .Build();

    private static readonly IDeserializer _deserializer = new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance)
                                                                                   .WithAttemptingUnquotedStringTypeDeserialization()
                                                                                   .IgnoreUnmatchedProperties()
                                                                                   .Build();

    private static readonly IDeserializer _jsonDeserializer = new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance)
                                                                                       .WithAttemptingUnquotedStringTypeDeserialization()
                                                                                       .IgnoreUnmatchedProperties()
                                                                                       .WithDuplicateKeyChecking()
                                                                                       .WithMaximumRecursion(128)
                                                                                       .Build();

    private readonly IFileUtil _fileUtil;

    public YamlUtil(IFileUtil fileUtil)
    {
        _fileUtil = fileUtil;
    }

    public string ToYaml(object? value)
    {
        if (value is null)
            return string.Empty;

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        _serializer.Serialize(writer, value);
        return writer.ToString();
    }

    public T? FromYaml<T>(string? yaml)
    {
        if (yaml.IsNullOrWhiteSpace())
            return default;

        return _deserializer.Deserialize<T>(yaml);
    }

    public object? FromYaml(string? yaml)
    {
        if (yaml.IsNullOrWhiteSpace())
            return null;

        return _deserializer.Deserialize(yaml);
    }

    public string JsonToYaml(string? json)
    {
        if (json.IsNullOrWhiteSpace())
            return string.Empty;

        using JsonDocument doc = JsonDocument.Parse(json);
        object? graph = doc.RootElement.JsonElementToObject();
        return ToYaml(graph);
    }

    public string? YamlToJson(string? yaml)
    {
        if (yaml.IsNullOrWhiteSpace())
            return "{}";

        object? obj = DeserializeForJson(yaml);
        object? jsonSafe = YamlObjectToJsonSafe(obj, yaml);

        return jsonSafe is null ? null : JsonUtil.Serialize(jsonSafe, LibraryJsonContext.Get<object>());
    }

    public string FixForJson(string? yaml)
    {
        if (yaml.IsNullOrWhiteSpace())
            return string.Empty;

        object? obj = DeserializeForJson(yaml, strict: false);
        object? jsonSafe = YamlObjectToJsonSafe(obj, yaml);

        return ToYaml(jsonSafe);
    }

    public string YamlToJson(string? yaml, JsonSerializerOptions options)
    {
        if (yaml.IsNullOrWhiteSpace())
            return "{}";

        object? obj = DeserializeForJson(yaml);
        object? jsonSafe = YamlObjectToJsonSafe(obj, yaml);

        return JsonSerializer.Serialize(jsonSafe, options);
    }

    private object? DeserializeForJson(string yaml, bool strict = true)
    {
        string text = FixTabsInIndentation(yaml);
        try
        {
            return strict ? ParseDocument(text) : FromYaml(text);
        }
        catch (YamlException ex) when (ex is not MaximumRecursionLevelReachedException)
        {
            // Only repair syntax errors. Duplicate keys and other strict-mode failures must still propagate.
            string repaired = NormalizeYamlLines(text);
            if (ReferenceEquals(text, repaired) || (strict && IsValidYaml(text)))
                throw;

            return strict ? ParseDocument(repaired) : FromYaml(repaired);
        }
    }

    private static object? ParseDocument(string text)
    {
        using var reader = new StringReader(text);
        var parser = new Parser(reader);
        parser.Consume<StreamStart>();
        object? result = _jsonDeserializer.Deserialize<object>(parser);
        parser.Consume<StreamEnd>();
        return result;
    }

    public bool IsValidYaml(string? yaml)
    {
        if (yaml.IsNullOrWhiteSpace())
            return false;

        try
        {
            _deserializer.Deserialize(yaml);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryFromYaml<T>(string? yaml, out T? result)
    {
        result = default;

        if (yaml.IsNullOrWhiteSpace())
            return false;

        try
        {
            result = _deserializer.Deserialize<T>(yaml);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async ValueTask SaveAsYaml(string sourcePath, string destinationPath, bool log = true, CancellationToken cancellationToken = default)
    {
        string content = await _fileUtil.Read(sourcePath, log, cancellationToken).NoSync();
        string yaml = JsonToYaml(content) ?? string.Empty;
        await _fileUtil.WriteAtomically(destinationPath, yaml, log, cancellationToken).NoSync();
    }

    public async ValueTask SaveAsJson(string sourcePath, string destinationPath, bool log = true, CancellationToken cancellationToken = default)
    {
        string content = await _fileUtil.Read(sourcePath, log, cancellationToken).NoSync();
        string json = YamlToJson(content) ?? "{}";
        await _fileUtil.WriteAtomically(destinationPath, json, log, cancellationToken).NoSync();
    }

    public string Normalize(string? yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
            return string.Empty;

        string normalized = FixTabsInIndentation(yaml);
        // Repair heuristics cannot safely interpret every YAML scalar or flow collection.
        // Preserve valid documents instead of rewriting their content as plain mappings.
        if (IsValidYaml(normalized))
            return normalized;

        return NormalizeYamlLines(normalized);
    }

    private static string NormalizeYamlLines(string yaml)
    {
        var builder = new PooledStringBuilder(stackalloc char[256]);
        try
        {
            return NormalizeYamlLinesCore(yaml, ref builder);
        }
        finally
        {
            builder.Dispose();
        }
    }

    private static string NormalizeYamlLinesCore(string yaml, ref PooledStringBuilder builder)
    {
        int copied = 0;
        bool inDoubleQuotedScalar = false;
        int blockScalarIndent = -1;
        int lineStart = 0;

        while (lineStart <= yaml.Length)
        {
            int relativeNewLine = yaml.AsSpan(lineStart).IndexOf('\n');
            bool hasNewLine = relativeNewLine >= 0;
            int lineEnd = hasNewLine ? lineStart + relativeNewLine : yaml.Length;
            ReadOnlySpan<char> original = yaml.AsSpan(lineStart, lineEnd - lineStart);
            int indentation = CountLeadingWhitespace(original);
            bool isWhitespace = indentation == original.Length;
            bool inBlockScalar = blockScalarIndent >= 0 && (isWhitespace || indentation > blockScalarIndent);

            if (blockScalarIndent >= 0 && !inBlockScalar)
                blockScalarIndent = -1;

            int quoteStart = isWhitespace || inDoubleQuotedScalar || inBlockScalar ? -1 : FindUnsafeScalar(original);

            if (!inBlockScalar && IsBlockScalarHeader(original))
                blockScalarIndent = indentation;

            if (!inBlockScalar && HasOddUnescapedDoubleQuoteCount(original))
                inDoubleQuotedScalar = !inDoubleQuotedScalar;

            if (quoteStart >= 0 || (isWhitespace && !original.IsEmpty))
            {
                if (copied == 0 && quoteStart >= 0)
                    builder.EnsureCapacity(yaml.Length);
                builder.Append(yaml.AsSpan(copied, lineStart - copied));
                if (quoteStart >= 0)
                    AppendQuotedScalar(ref builder, original, quoteStart);
                copied = lineEnd;
            }

            if (!hasNewLine)
                break;

            lineStart = lineEnd + 1;
        }

        if (copied == 0)
            return yaml;

        builder.Append(yaml.AsSpan(copied));
        return builder.ToString();
    }

    private static int CountLeadingWhitespace(ReadOnlySpan<char> line)
    {
        int count = 0;
        while (count < line.Length && char.IsWhiteSpace(line[count]))
            count++;
        return count;
    }

    private static bool IsBlockScalarHeader(ReadOnlySpan<char> line)
    {
        int separator = line.IndexOf(':');
        if (separator < 0)
            return false;

        ReadOnlySpan<char> value = line[(separator + 1)..].Trim();
        return value.SequenceEqual("|") || value.SequenceEqual("|-") || value.SequenceEqual("|+") ||
               value.SequenceEqual(">") || value.SequenceEqual(">-") || value.SequenceEqual(">+");
    }

    private static bool HasOddUnescapedDoubleQuoteCount(ReadOnlySpan<char> line)
    {
        int count = 0;

        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] != '"')
                continue;

            int precedingBackslashes = 0;
            for (int previous = i - 1; previous >= 0 && line[previous] == '\\'; previous--)
                precedingBackslashes++;

            if (precedingBackslashes % 2 == 0)
                count++;
        }

        return count % 2 != 0;
    }

    private static int FindUnsafeScalar(ReadOnlySpan<char> line)
    {
        int contentStart = 0;
        while (contentStart < line.Length && char.IsWhiteSpace(line[contentStart]))
            contentStart++;

        if (contentStart >= line.Length || line[contentStart] == '#')
            return -1;

        if (line[contentStart] == '-' && contentStart + 1 < line.Length && char.IsWhiteSpace(line[contentStart + 1]))
        {
            contentStart++;
            while (contentStart < line.Length && char.IsWhiteSpace(line[contentStart]))
                contentStart++;
        }

        int separatorRelative = line[contentStart..].IndexOf(':');
        int separator = separatorRelative < 0 ? -1 : contentStart + separatorRelative;
        if (separator < 0 || separator + 1 >= line.Length || !char.IsWhiteSpace(line[separator + 1]))
            return -1;

        for (int i = contentStart; i < separator; i++)
        {
            if (char.IsWhiteSpace(line[i]))
                return -1;
        }

        int valueStart = separator + 1;
        while (valueStart < line.Length && char.IsWhiteSpace(line[valueStart]))
            valueStart++;

        if (valueStart >= line.Length || line[valueStart] is '\'' or '"' or '|' or '>' or '[' or '{' or '&' or '*' or '!' or '#')
            return -1;

        return line[valueStart..].Contains(": ", StringComparison.Ordinal) ? valueStart : -1;
    }

    private static void AppendQuotedScalar(ref PooledStringBuilder builder, ReadOnlySpan<char> line, int valueStart)
    {
        ReadOnlySpan<char> tail = line[valueStart..];
        int comment = tail.IndexOf(" #", StringComparison.Ordinal);
        ReadOnlySpan<char> value = (comment < 0 ? tail : tail[..comment]).TrimEnd();

        builder.Append(line[..valueStart]);
        builder.Append('"');
        // Use the default JSON encoder directly so repaired lines need no intermediate strings.
        Span<char> buffer = stackalloc char[256];
        while (!value.IsEmpty)
        {
            JavaScriptEncoder.Default.Encode(value, buffer, out int consumed, out int written);
            builder.Append(buffer[..written]);
            value = value[consumed..];
        }
        builder.Append('"');
        if (comment >= 0)
            builder.Append(tail[comment..]);
    }

    public string FixTabsInIndentation(string? yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
            return string.Empty;

        int start = yaml[0] == '\uFEFF' ? 1 : 0;
        int first = yaml.AsSpan(start).IndexOfAny('\r', '\t');
        if (first < 0)
            return start == 0 ? yaml : yaml[1..];

        // ReplaceLineEndings also rewrites Unicode separators. Preserve them as scalar content.
        if (start == 0 && yaml[first] == '\r' && !yaml.AsSpan().ContainsAny(_specialLineCharacters))
            return yaml.ReplaceLineEndings("\n");

        ReadOnlySpan<char> text = yaml.AsSpan(start);
        // For many short lines, one scalar pass is cheaper than repeatedly searching for separators.
        ReadOnlySpan<char> sample = text.Slice(first, Math.Min(128, text.Length - first));
        if (sample.Length >= 24 && sample.Count('\t') + sample.Count('\r') > sample.Length / 24)
            return NormalizeDense(yaml);

        int length = NormalizeIndentation(text, first, default);
        if (length < 0)
            return start == 0 ? yaml : yaml[1..];

        return string.Create(length, (yaml, start, first), static (destination, state) =>
            NormalizeIndentation(state.yaml.AsSpan(state.start), state.first, destination));
    }

    // Measure first, then write unchanged runs directly into the result. A negative
    // length means all tabs were scalar content and no line endings needed repair.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int NormalizeIndentation(ReadOnlySpan<char> text, int first, Span<char> destination)
    {
        int start = 0;
        int written = 0;
        int index = first;
        while (index < text.Length)
        {
            bool tab = text[index] == '\t';
            if (tab)
            {
                // The previous replacement ended at a line boundary or in the indentation.
                int previous = index - 1;
                while (previous >= start && text[previous] == ' ')
                    previous--;

                if (previous >= start && text[previous] != '\n')
                {
                    int next = text[(index + 1)..].IndexOfAny('\r', '\t');
                    if (next < 0)
                        break;

                    index += next + 1;
                    continue;
                }
            }

            int count = index - start;
            if (!destination.IsEmpty)
            {
                text.Slice(start, count).CopyTo(destination[written..]);
                if (tab)
                    TabIndentReplacement.CopyTo(destination[(written + count)..]);
                else
                    destination[written + count] = '\n';
            }

            written = checked(written + count + (tab ? TabIndentReplacement.Length : 1));
            start = index + 1;
            if (!tab && start < text.Length && text[start] == '\n')
                start++;

            int offset = text[start..].IndexOfAny('\r', '\t');
            if (offset < 0)
                break;

            index = start + offset;
        }

        if (start == 0)
            return -1;

        if (!destination.IsEmpty)
            text[start..].CopyTo(destination[written..]);

        return checked(written + (text.Length - start));
    }

    private static string NormalizeDense(string yaml)
    {
        var requiresNormalization = yaml[0] == '\uFEFF';
        var atLineStart = true;

        for (var i = 0; i < yaml.Length && !requiresNormalization; i++)
        {
            char c = yaml[i];
            requiresNormalization = c == '\r' || (atLineStart && c == '\t');

            if (c == '\n')
                atLineStart = true;
            else if (c != ' ' && c != '\t')
                atLineStart = false;
        }

        if (!requiresNormalization)
            return yaml;

        using var builder = new PooledStringBuilder(yaml.Length);
        atLineStart = true;

        for (int i = yaml[0] == '\uFEFF' ? 1 : 0; i < yaml.Length; i++)
        {
            char c = yaml[i];

            if (c == '\r')
            {
                builder.Append('\n');
                if (i + 1 < yaml.Length && yaml[i + 1] == '\n')
                    i++;
                atLineStart = true;
            }
            else if (c == '\n')
            {
                builder.Append(c);
                atLineStart = true;
            }
            else if (atLineStart && c == '\t')
            {
                builder.Append(TabIndentReplacement);
            }
            else
            {
                builder.Append(c);
                if (c != ' ')
                    atLineStart = false;
            }
        }

        return builder.ToString();
    }

    private static object? YamlObjectToJsonSafe(object? value, string yaml)
    {
        // Only anchors and aliases can produce a cyclic graph.
        bool mayHaveAliases = yaml.Contains('&') && yaml.Contains('*');
        if (mayHaveAliases && value is IDictionary document && (document.Contains("openapi") || document.Contains("swagger")) &&
            YamlOpenApiSchemaNormalizer.Normalize(document) is { } normalized)
        {
            using JsonDocument json = JsonSerializer.SerializeToDocument(normalized, LibraryJsonContext.Get<System.Text.Json.Nodes.JsonObject>());
            return json.RootElement.JsonElementToObject();
        }
        return YamlObjectToJsonSafe(value, mayHaveAliases ? new HashSet<object>(ReferenceEqualityComparer.Instance) : null);
    }

    private static object? YamlObjectToJsonSafe(object? value, HashSet<object>? recursionStack)
    {
        if (value is null)
            return null;

        // primitives fast-path
        if (value is string or bool)
            return value;

        if (value is int or long or double or float or decimal or short or byte or sbyte or uint or ulong or ushort)
            return value;

        bool shouldTrack = recursionStack is not null && ShouldTrackByReference(value);

        if (shouldTrack && !recursionStack!.Add(value))
            return null;

        try
        {
            if (value is List<object?> items)
            {
                // Without aliases the parser owns an unshared list that can be converted in place.
                if (recursionStack is null)
                {
                    for (int i = 0; i < items.Count; i++)
                        items[i] = YamlObjectToJsonSafe(items[i], recursionStack);
                    return items;
                }

                var result = new List<object?>(items.Count);
                foreach (object? item in items)
                    result.Add(YamlObjectToJsonSafe(item, recursionStack));
                return result;
            }

            if (value is Dictionary<object, object?> mapping)
            {
                var result = new Dictionary<string, object?>(mapping.Count, StringComparer.Ordinal);
                foreach ((object key, object? item) in mapping)
                    result[key as string ?? key.ToString() ?? string.Empty] = YamlObjectToJsonSafe(item, recursionStack);
                return result;
            }

            if (value is IDictionary dict)
            {
                var result = new Dictionary<string, object?>(dict.Count, StringComparer.Ordinal);

                foreach (DictionaryEntry entry in dict)
                {
                    string key = entry.Key switch
                    {
                        null => string.Empty,
                        string s => s,
                        _ => entry.Key.ToString() ?? string.Empty
                    };

                    result[key] = YamlObjectToJsonSafe(entry.Value, recursionStack);
                }

                return result;
            }

            if (value is IEnumerable enumerable && value is not string)
            {
                if (value is ICollection col)
                {
                    var list = new List<object?>(col.Count);
                    foreach (object? item in enumerable)
                        list.Add(YamlObjectToJsonSafe(item, recursionStack));
                    return list;
                }

                var list2 = new List<object?>();

                foreach (object? item in enumerable)
                    list2.Add(YamlObjectToJsonSafe(item, recursionStack));
                return list2;
            }

            return value;
        }
        finally
        {
            if (shouldTrack)
                recursionStack!.Remove(value);
        }
    }

    private static bool ShouldTrackByReference(object value)
    {
        return value is not string && !value.GetType().IsValueType;
    }
}
