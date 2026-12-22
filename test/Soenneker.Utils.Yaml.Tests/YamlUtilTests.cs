using AwesomeAssertions;
using System;
using System.Text;
using System.Text.Json;
using Soenneker.Utils.Yaml.Abstract;
using Soenneker.Tests.HostedUnit;
using Soenneker.Utils.Yaml.Tests.Dtos;
using YamlDotNet.Core;

namespace Soenneker.Utils.Yaml.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public sealed class YamlUtilTests : HostedUnitTest
{
    private readonly IYamlUtil _util;

    public YamlUtilTests(Host host) : base(host)
    {
        _util = Resolve<IYamlUtil>(true);
    }

    [Test]
    public void Tabs_after_content_remain_intact_across_mixed_line_endings()
    {
        const string yaml = "\uFEFF  \t\tkey:\t value\t\t\r\n\tchild:\t1\n \t\tlast:\u2028\t2\r\t";
        _util.FixTabsInIndentation(yaml).Should().Be("      key:\t value\t\t\n  child:\t1\n     last:\u2028\t2\n  ");
    }

    [Test]
    public void Sparse_replacements_preserve_long_values_and_inline_tabs()
    {
        string value = new string('x', 4096);
        string yaml = "\uFEFF\tkey: " + value + "\t\t\r\n \tchild:\t" + value + "\r";
        _util.FixTabsInIndentation(yaml).Should().Be("  key: " + value + "\t\t\n   child:\t" + value + "\n");
    }

    [Test]
    public void Scalar_tabs_reuse_the_input_string()
    {
        string yaml = "key:\t" + new string('x', 4096) + "\t\t\nnext: \t\t";
        _util.FixTabsInIndentation(yaml).Should().BeSameAs(yaml);
    }

    [Test]
    public void Normalize_tracks_escaped_quotes_and_block_content_before_repairing_list_values()
    {
        const string input = "title: \"first \\\" part\n  inside: keep: text\"\nbody: |-\n  inner: keep: text\nitems:\n  - key: fix: this";
        _util.Normalize(input).Should().Be("title: \"first \\\" part\n  inside: keep: text\"\nbody: |-\n  inner: keep: text\nitems:\n  - key: \"fix: this\"");
    }

    [Test]
    public void Normalize_escapes_long_scalars_and_keeps_comments()
    {
        string value = "prefix: " + new string('a', 246) + "😀 café \\path \"quoted\" & <tag>";
        string yaml = $"title: {value}  # note\ndetail: more: text\n";
        string expected = $"title: {JsonSerializer.Serialize(value)} # note\ndetail: \"more: text\"\n";

        _util.Normalize(yaml).Should().Be(expected);
    }

    [Test]
    public void Nested_sequences_preserve_values_and_mapping_keys()
    {
        using var json = JsonDocument.Parse(_util.YamlToJson("items:\n  - [1, 2]\n  - [{key: value}, null]")!);
        JsonElement items = json.RootElement.GetProperty("items");
        items[0][1].GetInt32().Should().Be(2);
        items[1][0].GetProperty("key").GetString().Should().Be("value");
        items[1][1].ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Test]
    [Arguments(false, "root:\n  name: first\n  name: second")]
    [Arguments(true, "root:\n  name: first\n  name: second")]
    [Arguments(false, "root: {name: first, name: second}")]
    [Arguments(true, "root: {name: first, name: second}")]
    [Arguments(false, "name: first\n---\nname: second")]
    [Arguments(true, "name: first\n---\nname: second")]
    public void YamlToJson_rejects_ambiguous_documents(bool customOptions, string yaml)
    {
        Action convert = () => ConvertYaml(yaml, customOptions);
        convert.Should().Throw<YamlException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void YamlToJson_limits_deserialization_recursion(bool customOptions)
    {
        var yaml = new StringBuilder();
        for (int level = 0; level < 200; level++)
            yaml.Append(' ', level * 2).AppendLine("nested:");
        yaml.Append(' ', 400).Append("value: end");

        Action convert = () => ConvertYaml(yaml.ToString(), customOptions);
        convert.Should().Throw<YamlException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void YamlToJson_preserves_normalization_scalars_and_aliases(bool customOptions)
    {
        const string yaml = """
                            description: Supports `kind: example` values.
                            original: &sample
                              count: 7
                              enabled: true
                            alias: *sample
                            """;

        using JsonDocument json = JsonDocument.Parse(ConvertYaml(yaml, customOptions));
        json.RootElement.GetProperty("description").GetString().Should().Be("Supports `kind: example` values.");
        json.RootElement.GetProperty("alias").GetProperty("count").GetInt32().Should().Be(7);
        json.RootElement.GetProperty("alias").GetProperty("enabled").GetBoolean().Should().BeTrue();
    }

    private string ConvertYaml(string yaml, bool customOptions)
    {
        return customOptions ? _util.YamlToJson(yaml, new JsonSerializerOptions { WriteIndented = true }) : _util.YamlToJson(yaml)!;
    }

    [Test]
    public void YamlToJson_preserves_flow_mapping_examples()
    {
        const string yaml = """
                            example:
                              - {'index': 0, 'document': {'text': '{"title":"Llama","text":"Example"}'}}
                              - {'index': 2, 'document': {'text': 'Another example'}}
                            """;

        _util.Normalize(yaml).Should().Be(yaml.ReplaceLineEndings("\n"));
        using JsonDocument document = JsonDocument.Parse(_util.YamlToJson(yaml)!);
        JsonElement examples = document.RootElement.GetProperty("example");
        examples.GetArrayLength().Should().Be(2);
        examples[0].GetProperty("index").GetInt32().Should().Be(0);
        examples[0].GetProperty("document").GetProperty("text").GetString().Should().Be("""{"title":"Llama","text":"Example"}""");
    }

    [Test]
    public void YamlToJson_preserves_quotes_inside_plain_and_multiline_scalars()
    {
        const string yaml = """
                            summary: A plain scalar containing a " quote
                            description: "Question fields:\n
                              `id`: The question ID\n        - `type`: `single_choice` or `multiple_choice`\n"
                            """;

        _util.Normalize(yaml).Should().Be(yaml.ReplaceLineEndings("\n"));
        using JsonDocument document = JsonDocument.Parse(_util.YamlToJson(yaml)!);
        document.RootElement.GetProperty("description").GetString().Should().Contain("`id`: The question ID");
        document.RootElement.GetProperty("summary").GetString().Should().Be("A plain scalar containing a \" quote");
    }

    [Test]
    public void ToYaml_null_returns_empty_string()
    {
        string result = _util.ToYaml(null!);

        result.Should()
              .Be(string.Empty);
    }

    [Test]
    public void ToYaml_object_returns_yaml_string()
    {
        var obj = new { Name = "test", Count = 42 };

        string result = _util.ToYaml(obj);

        result.Should()
              .Contain("name")
              .And.Contain("test")
              .And.Contain("42");
    }

    [Test]
    public void FromYaml_generic_valid_yaml_returns_typed_instance()
    {
        const string yaml = "name: foo\ncount: 10";

        var result = _util.FromYaml<SimpleDto>(yaml);

        result.Should()
              .NotBeNull();
        result!.Name.Should()
               .Be("foo");
        result.Count.Should()
              .Be(10);
    }

    [Test]
    public void FromYaml_generic_null_returns_default()
    {
        var result = _util.FromYaml<string?>(null);

        result.Should()
              .BeNull();
    }

    [Test]
    public void FromYaml_generic_whitespace_returns_default()
    {
        var result = _util.FromYaml<string?>("   ");

        result.Should()
              .BeNull();
    }

    [Test]
    public void FromYaml_untyped_valid_yaml_returns_object_graph()
    {
        const string yaml = "key: value";

        object? result = _util.FromYaml(yaml);

        result.Should()
              .NotBeNull();
    }

    [Test]
    public void FromYaml_untyped_null_returns_null()
    {
        object? result = _util.FromYaml(null);

        result.Should()
              .BeNull();
    }

    [Test]
    public void FromYaml_untyped_whitespace_returns_null()
    {
        object? result = _util.FromYaml("  \t\n  ");

        result.Should()
              .BeNull();
    }

    [Test]
    public void JsonToYaml_valid_json_returns_yaml()
    {
        const string json = """{"name":"bar","count":5}""";

        string result = _util.JsonToYaml(json);

        result.Should()
              .NotBeNullOrWhiteSpace()
              .And.Contain("name")
              .And.Contain("bar");
    }

    [Test]
    public void JsonToYaml_null_returns_empty_string()
    {
        string result = _util.JsonToYaml(null);

        result.Should()
              .Be(string.Empty);
    }

    [Test]
    public void JsonToYaml_whitespace_returns_empty_string()
    {
        string result = _util.JsonToYaml("   ");

        result.Should()
              .Be(string.Empty);
    }

    [Test]
    public void YamlToJson_valid_yaml_returns_json()
    {
        const string yaml = "name: baz\ncount: 7";

        string result = _util.YamlToJson(yaml);

        result.Should()
              .NotBeNullOrWhiteSpace()
              .And.Contain("name")
              .And.Contain("baz")
              .And.Contain("7");
    }

    [Test]
    public void YamlToJson_null_returns_empty_object_json()
    {
        string result = _util.YamlToJson(null);

        result.Should()
              .Be("{}");
    }

    [Test]
    public void YamlToJson_whitespace_returns_empty_object_json()
    {
        string result = _util.YamlToJson("  \n  ");

        result.Should()
              .Be("{}");
    }

    [Test]
    public void FixTabsInIndentation_with_leading_tabs_replaces_tabs_with_spaces()
    {
        string yaml = "root:\n" +
                      "\tchild: value\n" +
                      "  \tgrandChild: value\n" +
                      "  description: \"keeps\tcontent tabs\"";

        string result = _util.FixTabsInIndentation(yaml);

        result.Should()
              .Contain("  child: value")
              .And.Contain("    grandChild: value")
              .And.Contain("keeps\tcontent tabs");
    }

    [Test]
    public void YamlToJson_with_tabs_in_multiline_double_quoted_scalar_returns_json()
    {
        string yaml = "root:\n" +
                      "  description: \"The Description of Goods field is required\n" +
                      "\t\t\t      for all UAE shipments, including Import, Export, and Domestic shipments.\n" +
                      "      \t\t\tThis requirement applies to both Document and Non-Document shipments.\"\n" +
                      "  type: string";

        string? result = _util.YamlToJson(yaml);

        result.Should()
              .Contain("description")
              .And.Contain("for all UAE shipments")
              .And.Contain("Non-Document shipments");
    }

    [Test]
    public void YamlToJson_with_colon_in_plain_mapping_scalar_quotes_the_value()
    {
        const string yaml = """
                            properties:
                              type:
                                description: For `type: pool`, this is the pool name.
                                type: string
                            """;

        string result = _util.YamlToJson(yaml)!;
        using JsonDocument document = JsonDocument.Parse(result);

        document.RootElement.GetProperty("properties").GetProperty("type").GetProperty("description").GetString().Should()
                .Be("For `type: pool`, this is the pool name.");
        document.RootElement.GetProperty("properties").GetProperty("type").GetProperty("type").GetString().Should()
                .Be("string");
    }

    [Test]
    public void YamlToJson_with_whitespace_only_first_literal_line_preserves_the_scalar()
    {
        const string yaml = "info:\n  description: |\n  \n    Paperless document description.";

        string result = _util.YamlToJson(yaml)!;

        result.Should()
              .Contain("Paperless document description.");
    }

    [Test]
    public void IsValidYaml_valid_yaml_returns_true()
    {
        const string yaml = "key: value";

        bool result = _util.IsValidYaml(yaml);

        result.Should()
              .BeTrue();
    }

    [Test]
    public void IsValidYaml_invalid_yaml_returns_false()
    {
        const string invalid = "key: [unclosed";

        bool result = _util.IsValidYaml(invalid);

        result.Should()
              .BeFalse();
    }

    [Test]
    public void IsValidYaml_null_returns_false()
    {
        bool result = _util.IsValidYaml(null);

        result.Should()
              .BeFalse();
    }

    [Test]
    public void IsValidYaml_whitespace_returns_false()
    {
        bool result = _util.IsValidYaml("  \t  ");

        result.Should()
              .BeFalse();
    }

    [Test]
    public void TryFromYaml_valid_yaml_returns_true_and_result()
    {
        const string yaml = "name: qux";

        bool success = _util.TryFromYaml<SimpleDto>(yaml, out SimpleDto? result);

        success.Should()
               .BeTrue();
        result.Should()
              .NotBeNull();
        result!.Name.Should()
               .Be("qux");
    }

    [Test]
    public void TryFromYaml_invalid_yaml_returns_false_and_default()
    {
        const string invalid = "not: valid: yaml: here:";

        bool success = _util.TryFromYaml<object>(invalid, out object? result);

        success.Should()
               .BeFalse();
        result.Should()
              .BeNull();
    }

    [Test]
    public void TryFromYaml_null_returns_false()
    {
        bool success = _util.TryFromYaml<string?>(null, out _);

        success.Should()
               .BeFalse();
    }

    [Test]
    public void Roundtrip_yaml_to_json_to_yaml_preserves_structure()
    {
        const string yaml = "a: 1\nb: two\nlist:\n  - x\n  - y";

        string json = _util.YamlToJson(yaml);
        string backToYaml = _util.JsonToYaml(json);

        backToYaml.Should()
                  .Contain("a")
                  .And.Contain("1")
                  .And.Contain("b")
                  .And.Contain("two")
                  .And.Contain("list");
    }

    [Test]
    public void Roundtrip_json_to_yaml_to_json_preserves_structure()
    {
        const string json = """{"x":1,"y":"hello","items":[1,2,3]}""";

        string yaml = _util.JsonToYaml(json);
        string backToJson = _util.YamlToJson(yaml);

        backToJson.Should()
                  .Contain("x")
                  .And.Contain("1")
                  .And.Contain("y")
                  .And.Contain("hello")
                  .And.Contain("items");
    }

    [Test]
    [Arguments("\uFEFFa: b\n", "a: b\n")]
    [Arguments("a: b\rc: d\r", "a: b\nc: d\n")]
    [Arguments("a: b\r\nc: d\r", "a: b\nc: d\n")]
    [Arguments("a: b\u2028c\r\nd: e\u0085f\r", "a: b\u2028c\nd: e\u0085f\n")]
    public void IndentationPreservesLineBoundaries(string yaml, string expected)
    {
        _util.FixTabsInIndentation(yaml).Should().Be(expected);
    }
}
