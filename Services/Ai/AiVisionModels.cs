using System.Text.Json;
using System.Text.Json.Serialization;

namespace SnapCraft.Services.Ai;

public enum AiConversionMode
{
    ExcelTable,
    EditablePpt,
    WordDoc,
    MarkdownDoc
}

public sealed record AiProviderPreset(
    string Id,
    string DisplayName,
    string DefaultBaseUrl,
    string DefaultModel,
    IReadOnlyList<string> SuggestedModels,
    bool IsGeminiNative,
    bool RequiresApiKey);

/// <summary>
/// Tolerates AI models returning bare JSON numbers, booleans, or null for string cell values.
/// </summary>
public sealed class FlexibleStringJsonConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString() ?? string.Empty,
            JsonTokenType.Number => reader.TryGetInt64(out long l)
                ? l.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : reader.GetDouble().ToString(System.Globalization.CultureInfo.InvariantCulture),
            JsonTokenType.True => "true",
            JsonTokenType.False => "false",
            JsonTokenType.Null => string.Empty,
            _ => JsonDocument.ParseValue(ref reader).RootElement.ToString()
        };
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value ?? string.Empty);
    }
}

/// <summary>
/// Tolerates AI models returning a table row either as a full object ({ rowRole, isHeader, cells })
/// or as a compact JSON array of cells (["Col1", "Col2", 123]).
/// </summary>
public sealed class FlexibleTableRowJsonConverter : JsonConverter<AiTableRow>
{
    public override AiTableRow Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var row = new AiTableRow();
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                var cell = JsonSerializer.Deserialize<AiTableCell>(ref reader, options) ?? new AiTableCell();
                row.Cells.Add(cell);
            }
            return row;
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                string prop = reader.GetString() ?? string.Empty;
                reader.Read();
                if (prop.Equals("isHeader", StringComparison.OrdinalIgnoreCase))
                {
                    if (reader.TokenType == JsonTokenType.True) row.IsHeader = true;
                    else if (reader.TokenType == JsonTokenType.False) row.IsHeader = false;
                }
                else if (prop.Equals("rowRole", StringComparison.OrdinalIgnoreCase) || prop.Equals("role", StringComparison.OrdinalIgnoreCase))
                {
                    row.RowRole = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? string.Empty) : string.Empty;
                }
                else if (prop.Equals("cells", StringComparison.OrdinalIgnoreCase) && reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        var cell = JsonSerializer.Deserialize<AiTableCell>(ref reader, options) ?? new AiTableCell();
                        row.Cells.Add(cell);
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
            return row;
        }

        reader.Skip();
        return row;
    }

    public override void Write(Utf8JsonWriter writer, AiTableRow value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteBoolean("isHeader", value.IsHeader);
        writer.WriteString("rowRole", value.RowRole);
        writer.WritePropertyName("cells");
        JsonSerializer.Serialize(writer, value.Cells, options);
        writer.WriteEndObject();
    }
}

/// <summary>
/// Tolerates AI models returning a table cell either as an object ({ value, type, bold, ... })
/// or as a bare primitive (string / number / bool / null).
/// </summary>
public sealed class FlexibleTableCellJsonConverter : JsonConverter<AiTableCell>
{
    public override AiTableCell Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var cell = new AiTableCell();
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                string prop = reader.GetString() ?? string.Empty;
                reader.Read();
                if (prop.Equals("value", StringComparison.OrdinalIgnoreCase) || prop.Equals("text", StringComparison.OrdinalIgnoreCase))
                {
                    cell.Value = ReadPrimitiveAsString(ref reader);
                }
                else if (prop.Equals("type", StringComparison.OrdinalIgnoreCase))
                {
                    cell.Type = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? "string") : "string";
                }
                else if (prop.Equals("bold", StringComparison.OrdinalIgnoreCase))
                {
                    cell.Bold = reader.TokenType == JsonTokenType.True;
                }
                else if (prop.Equals("align", StringComparison.OrdinalIgnoreCase))
                {
                    cell.Align = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? "left") : "left";
                }
                else if (prop.Equals("bgColor", StringComparison.OrdinalIgnoreCase))
                {
                    cell.BgColor = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                }
                else if (prop.Equals("fgColor", StringComparison.OrdinalIgnoreCase))
                {
                    cell.FgColor = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                }
                else
                {
                    reader.Skip();
                }
            }
            return cell;
        }

        cell.Value = ReadPrimitiveAsString(ref reader);
        if (double.TryParse(cell.Value.Replace(",", ""), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out _))
        {
            cell.Type = "number";
        }
        return cell;
    }

    private static string ReadPrimitiveAsString(ref Utf8JsonReader reader) => reader.TokenType switch
    {
        JsonTokenType.String => reader.GetString() ?? string.Empty,
        JsonTokenType.Number => reader.TryGetInt64(out long l)
            ? l.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : reader.GetDouble().ToString(System.Globalization.CultureInfo.InvariantCulture),
        JsonTokenType.True => "true",
        JsonTokenType.False => "false",
        JsonTokenType.Null => string.Empty,
        _ => JsonDocument.ParseValue(ref reader).RootElement.ToString()
    };

    public override void Write(Utf8JsonWriter writer, AiTableCell value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("value", value.Value);
        writer.WriteString("type", value.Type);
        writer.WriteBoolean("bold", value.Bold);
        writer.WriteString("align", value.Align);
        writer.WriteEndObject();
    }
}

// ---- Excel Structured Table Schema ----

public sealed class AiTableDocument
{
    public string SheetName { get; set; } = "Sheet1";
    public List<string> Merges { get; set; } = []; // e.g. ["A1:D1", "A2:A3"]
    public List<AiTableRow> Rows { get; set; } = [];
}

[JsonConverter(typeof(FlexibleTableRowJsonConverter))]
public sealed class AiTableRow
{
    public bool IsHeader { get; set; }
    /// <summary>
    /// Semantic row role: title | subtitle | header | section | data | total
    /// </summary>
    public string RowRole { get; set; } = string.Empty;
    public List<AiTableCell> Cells { get; set; } = [];

    public string EffectiveRole
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(RowRole))
                return RowRole.Trim().ToLowerInvariant();
            return IsHeader ? "header" : "data";
        }
    }
}

[JsonConverter(typeof(FlexibleTableCellJsonConverter))]
public sealed class AiTableCell
{
    [JsonConverter(typeof(FlexibleStringJsonConverter))]
    public string Value { get; set; } = string.Empty;
    public string Type { get; set; } = "string"; // string | number | percent
    public bool Bold { get; set; }
    public string Align { get; set; } = "left";  // left | center | right
    public string? BgColor { get; set; }         // #RRGGBB
    public string? FgColor { get; set; }         // #RRGGBB
}

// ---- Editable PowerPoint Slide Schema ----

public sealed class AiSlideDocument
{
    public string Title { get; set; } = "SnapCraft Slide";
    public string BackgroundColor { get; set; } = "#FFFFFF";
    public List<AiSlideElement> Elements { get; set; } = [];
}

public sealed class AiSlideElement
{
    public string Kind { get; set; } = "text_box"; // text_box | shape | table | image_region
    public double X { get; set; }                  // Normalized 0..1
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }
    [JsonConverter(typeof(FlexibleStringJsonConverter))]
    public string Text { get; set; } = string.Empty;
    public double FontSize { get; set; } = 16;
    public bool Bold { get; set; }
    public string Align { get; set; } = "left";
    public string? TextColor { get; set; }
    public string? FillColor { get; set; }
    public string? BorderColor { get; set; }
    public AiTableDocument? Table { get; set; }
}

// ---- Word Document Schema ----

public sealed class AiWordDocument
{
    public string Title { get; set; } = "SnapCraft Document";
    public List<AiWordBlock> Blocks { get; set; } = [];
}

public sealed class AiWordBlock
{
    public string Kind { get; set; } = "paragraph"; // heading1 | heading2 | paragraph | bullet | table | image_region
    [JsonConverter(typeof(FlexibleStringJsonConverter))]
    public string Text { get; set; } = string.Empty;
    public AiTableDocument? Table { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }
}

public sealed record AiConversionResult(
    AiConversionMode Mode,
    string RawText,
    AiTableDocument? TableDoc,
    AiSlideDocument? SlideDoc,
    AiWordDocument? WordDoc,
    long ElapsedMs);
