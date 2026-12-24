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

// ---- Excel Structured Table Schema ----

public sealed class AiTableDocument
{
    public string SheetName { get; set; } = "Sheet1";
    public List<string> Merges { get; set; } = []; // e.g. ["A1:D1", "A2:A3"]
    public List<AiTableRow> Rows { get; set; } = [];
}

public sealed class AiTableRow
{
    public bool IsHeader { get; set; }
    public List<AiTableCell> Cells { get; set; } = [];
}

public sealed class AiTableCell
{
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
