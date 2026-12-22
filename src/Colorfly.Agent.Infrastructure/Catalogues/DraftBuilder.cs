using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Colorfly.Agent.Catalogue.Loading;
using Colorfly.Agent.Catalogue.Model;
using Colorfly.Agent.Core.Catalogues;
using Colorfly.Agent.Core.Runs;
using Colorfly.Agent.Core.Tenancy;

namespace Colorfly.Agent.Infrastructure.Catalogues;

/// <summary>A row of <c>ai.v_dynamic_report_registry</c>.</summary>
/// <param name="TableName"><c>report_table_name</c>: <c>DTBL_&lt;ROLE&gt;_&lt;ReportName&gt;</c>.</param>
/// <param name="ReportName"><c>report_name</c>.</param>
/// <param name="ReportIn"><c>report_in</c>.</param>
/// <param name="Lmd"><c>lmd</c>, to the millisecond.</param>
internal sealed record RegistryRow(string TableName, string ReportName, string? ReportIn, DateTime? Lmd);

/// <summary>A row of <c>ai.v_dynamic_report_columns</c>.</summary>
internal sealed record RegistryColumn(string Name, int Ordinal, string SqlType);

/// <summary>
/// The guesses of the harvest (E06 §3.8 steps 3-6), the publish checks (BR-ADM-E14-25) and the report entry a published
/// draft becomes. Every guess is marked suggested until a reviewer confirms it.
/// </summary>
internal static partial class DraftBuilder
{
    public const string TableNotFound = "table not found";
    public const string UnitScaleNote = "check: portal banners say Cr but values may be rupees";

    private const int MaxIdLength = 64;
    private const int MaxTitle = 80;
    private const int MaxWord = 60;

    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly HashSet<string> Money = new(["VAL", "VALUE", "AMT", "AMOUNT", "RS", "INR", "RUPEES"], StringComparer.Ordinal);
    private static readonly HashSet<string> Quantity = new(["QTY", "VOL", "QUANTITY", "VOLUME", "UNITS", "PCS"], StringComparer.Ordinal);
    private static readonly HashSet<string> Share = new(["PER", "PCT", "PERCENT", "PERCENTAGE"], StringComparer.Ordinal);
    private static readonly HashSet<string> Phone = new(["MOBILE", "PHONE", "MOB", "CONTACT", "WHATSAPP"], StringComparer.Ordinal);
    private static readonly HashSet<string> Email = new(["EMAIL", "MAIL"], StringComparer.Ordinal);
    private static readonly HashSet<string> GovtId = new(["PAN", "AADHAR", "AADHAAR", "PANNO"], StringComparer.Ordinal);
    private static readonly HashSet<string> Address = new(["ADDRESS", "ADDR"], StringComparer.Ordinal);

    /// <summary>A <c>NAME</c> next to one of these is the name of a thing, not of a person.</summary>
    private static readonly HashSet<string> Things = new(
        ["MODEL", "PRODUCT", "ITEM", "BRAND", "STATE", "CITY", "DISTRICT", "ZONE", "REGION", "BRANCH", "REPORT", "SCHEME", "CATEGORY", "SEGMENT", "FILE", "AREA", "BEAT", "NETWORK"],
        StringComparer.Ordinal);

    /// <summary>The draft entry of a registry row, with its columns in their order.</summary>
    public static DraftEntry Build(RegistryRow row, IReadOnlyList<RegistryColumn> columns)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(columns);
        var (role, name) = Split(row.TableName);
        var stem = Snake($"{role}_{name}");
        var id = Cut($"dyn_{stem}", MaxIdLength);
        var roles = new List<string>();
        foreach (var candidate in new[] { role.ToUpperInvariant(), (row.ReportIn ?? "").Trim().ToUpperInvariant() })
        {
            if (PortalRoles.IsKnown(candidate) && !roles.Contains(candidate))
            {
                roles.Add(candidate);
            }
        }

        var output = columns.OrderBy(column => column.Ordinal).Select(ColumnOf).ToList();
        var units = output.Select(column => column.Unit.Value).ToHashSet(StringComparer.Ordinal);
        var unitScale = units.Contains("INR") ? "INR" : units.Contains("units") ? "units" : units.Contains("percent") ? "percent" : "none";
        var words = Snake(name).Replace('_', ' ');
        var title = Cut(row.ReportName.Trim() is { Length: > 0 } reportName ? reportName : words, MaxTitle);
        return new(
            id,
            new(title, null),
            new(
                Words(words, title.ToLowerInvariant(), $"{words} report"),
                [],
                Words($"{words} dikhao", $"{words} report batao", $"mera {words}"),
                Suggested: true),
            new(roles, true),
            null,
            [],
            new(unitScale, true) { Note = unitScale == "INR" ? UnitScaleNote : null },
            Cut($"ai.v_dtbl_{stem}", 3 + 128),
            output);
    }

    /// <summary>SHA-256 of the columns and their types in their order (E06 §6 <c>columns_hash</c>).</summary>
    public static string HashOf(IReadOnlyList<RegistryColumn> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var text = string.Concat(columns.OrderBy(column => column.Ordinal).Select(column => $"{column.Name}\t{column.SqlType}\n"));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>The area of <c>excluded-areas.yaml</c> that the report falls in [DR-0226], or null.</summary>
    public static string? AreaOf(RegistryRow row, DraftEntry entry, IReadOnlyList<ExcludedArea> areas)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(areas);
        var texts = new[] { row.TableName, row.ReportName, entry.Id, entry.Title.En };
        return areas.FirstOrDefault(area => area.Patterns.Any(pattern => Array.Exists(
            texts, text => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PatternTimeout))))?.Id;
    }

    /// <summary>What keeps the draft from being published whatever the reviewer does (E06 §3.8 3a).</summary>
    public static IReadOnlyList<string> FindingsOf(IReadOnlyList<RegistryColumn> columns) => columns.Count == 0 ? [TableNotFound] : [];

    public static string WriteEntry(DraftEntry entry) => YamlJson.Write(JsonSerializer.SerializeToNode(entry, Json));

    /// <exception cref="FormatException">The stored text is not an entry.</exception>
    public static DraftEntry ReadEntry(string yaml)
    {
        try
        {
            return YamlJson.Read(yaml).Deserialize<DraftEntry>(Json) ?? throw new FormatException("The draft entry is empty.");
        }
        catch (JsonException ex)
        {
            throw new FormatException($"The draft entry cannot be read at {ex.Path}.");
        }
    }

    /// <summary>The entry with the reviewer's fields; they count as confirmed.</summary>
    /// <exception cref="TenantAdminException">VALIDATION_FAILED for a column that the draft does not have.</exception>
    public static DraftEntry Apply(DraftEntry entry, DraftEdit edit)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(edit);
        var names = entry.Output.Select(column => column.Name).ToHashSet(StringComparer.Ordinal);
        if (edit.Columns.Keys.FirstOrDefault(name => !names.Contains(name)) is { } unknown)
        {
            throw Invalid($"columns.{unknown}", "is no output column of the draft");
        }

        if (edit.SetsScopeColumn && edit.ScopeColumn?.Column is { } scope && !names.Contains(scope))
        {
            throw Invalid("scopeColumn.column", "is no output column of the draft");
        }

        return entry with
        {
            Title = edit.Title ?? entry.Title,
            Synonyms = edit.Synonyms ?? entry.Synonyms,
            AllowedRoles = edit.AllowedRoles is { } roles ? new(roles, false) : entry.AllowedRoles,
            ScopeColumn = edit.SetsScopeColumn ? edit.ScopeColumn : entry.ScopeColumn,
            FreshnessDataset = edit.FreshnessDataset ?? entry.FreshnessDataset,
            UnitScale = edit.UnitScale is { } unitScale ? new(unitScale, false) : entry.UnitScale,
            Output = [.. entry.Output.Select(column => edit.Columns.TryGetValue(column.Name, out var change)
                ? column with
                {
                    Unit = change.SetsUnit ? new(change.Unit, false) : column.Unit,
                    Pii = change.Pii is { } pii ? new(pii, false) : column.Pii,
                }
                : column)],
        };
    }

    /// <summary>Every reason why the draft cannot be published (BR-ADM-E14-25, E06 §3.8 step 8); empty when it can.</summary>
    public static IReadOnlyList<FieldError> ProblemsOf(CatalogueDraft draft, string? reviewer)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var problems = new List<FieldError>();
        if (draft.Status == DraftStatuses.Excluded)
        {
            problems.Add(new("status", $"excluded: the area {draft.ExcludedArea} is out of scope in R1 (DR-0226)"));
        }

        if (draft.Findings.Count > 0)
        {
            problems.Add(new("columns", string.Join("; ", draft.Findings)));
        }

        if (string.IsNullOrWhiteSpace(reviewer))
        {
            problems.Add(new("reviewer", "is required"));
        }
        else if (reviewer.Trim().Length > 100)
        {
            problems.Add(new("reviewer", "must have at most 100 characters"));
        }

        var entry = draft.Entry;
        if (entry.AllowedRoles.Value.Count == 0)
        {
            problems.Add(new("allowedRoles", "is required: at least one portal role"));
        }

        if (entry.ScopeColumn is null)
        {
            problems.Add(new("scopeColumn", "is required"));
        }

        if (entry.FreshnessDataset.Count == 0)
        {
            problems.Add(new("freshnessDataset", "is required"));
        }

        foreach (var column in entry.Output)
        {
            if (column.IsNumeric && (column.Unit.Value is null || column.Unit.Suggested))
            {
                problems.Add(new($"columns.{column.Name}.unit", column.Unit.Value is null ? "is required for a numeric column" : $"is only suggested ({column.Unit.Value}); confirm it"));
            }

            if (column.Pii.Suggested)
            {
                problems.Add(new($"columns.{column.Name}.pii", $"is not reviewed (suggested: {column.Pii.Value}); confirm it"));
            }
        }

        return problems;
    }

    /// <summary>
    /// The report entry for the catalogue PR (E06 §5.2), with <c>status: active</c> proposed. It is active only after the PR
    /// merges, a DBA reviews the backing view and the version is published (E06 §3.8 step 9).
    /// </summary>
    public static JsonObject Export(DraftEntry entry, CatalogueDraft draft)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(draft);
        var scope = entry.ScopeColumn!;
        return new JsonObject
        {
            ["schemaVersion"] = 1,
            ["kind"] = "report",
            ["id"] = entry.Id,
            ["version"] = 1,
            ["status"] = "active",
            ["title"] = new JsonObject { ["en"] = entry.Title.En, ["hi"] = entry.Title.Hi ?? entry.Title.En },
            ["description"] = new JsonObject
            {
                ["en"] = Cut($"Dynamic report {draft.ReportName} of the portal (table {draft.TableName}), harvested and reviewed (FR-CAT-013).", 400),
            },
            ["synonyms"] = new JsonObject { ["en"] = Array(entry.Synonyms.En), ["hi"] = Array(entry.Synonyms.Hi), ["hinglish"] = Array(entry.Synonyms.Hinglish) },
            ["allowedRoles"] = Array(entry.AllowedRoles.Value),
            ["owner"] = "colorfly-catalogue",
            ["grain"] = Cut($"one row of {draft.TableName}", 200),
            ["scopeColumn"] = new JsonObject { ["column"] = scope.Column, ["keyType"] = scope.KeyType, ["mode"] = scope.Mode },
            ["freshnessDataset"] = Array(entry.FreshnessDataset),
            ["unitScale"] = entry.UnitScale.Value,
            ["backing"] = new JsonObject { ["kind"] = "view", ["object"] = entry.BackingObject },
            ["parameters"] = new JsonArray(),
            ["output"] = new JsonArray([.. entry.Output.Select(column =>
            {
                var label = Cut(column.Source.Replace('_', ' ').Trim() is { Length: > 0 } text ? text : column.Name, MaxTitle);
                var item = new JsonObject { ["name"] = column.Name, ["label"] = new JsonObject { ["en"] = label, ["hi"] = label }, ["type"] = column.Type.Value };
                if (column.Unit.Value is { } unit)
                {
                    item["unit"] = unit;
                }

                item["pii"] = column.Pii.Value;
                return (JsonNode)item;
            })]),
        };

        static JsonArray Array(IEnumerable<string> values) => new([.. values.Select(value => (JsonNode)JsonValue.Create(value))]);
    }

    /// <summary>Role and report name of <c>DTBL_&lt;ROLE&gt;_&lt;ReportName&gt;</c>.</summary>
    private static (string Role, string Name) Split(string table)
    {
        var rest = table.StartsWith("DTBL_", StringComparison.OrdinalIgnoreCase) ? table[5..] : table;
        var at = rest.IndexOf('_', StringComparison.Ordinal);
        return at <= 0 ? ("", rest) : (rest[..at], rest[(at + 1)..]);
    }

    private static DraftColumn ColumnOf(RegistryColumn column)
    {
        var tokens = Tokens(column.Name);
        var type = TypeOf(column.SqlType);
        string? unit = null;
        if (DraftColumn.NumericTypes.Contains(type, StringComparer.Ordinal))
        {
            if (column.Name.Contains('%', StringComparison.Ordinal) || tokens.Overlaps(Share))
            {
                (unit, type) = ("percent", "percent");
            }
            else if (tokens.Overlaps(Money))
            {
                (unit, type) = ("INR", "currency");
            }
            else if (tokens.Overlaps(Quantity))
            {
                unit = "units";
            }
        }

        var pii = tokens.Overlaps(Phone) ? "phone"
            : tokens.Overlaps(Email) ? "email"
            : tokens.Overlaps(GovtId) ? "govt_id"
            : tokens.Overlaps(Address) ? "address"
            : tokens.Contains("NAME") && !tokens.Overlaps(Things) ? "name"
            : "none";
        var name = Cut(Snake(column.Name.Replace("%", "_pct", StringComparison.Ordinal)), 128);
        return new(
            name.Length > 0 && char.IsAsciiLetterLower(name[0]) ? name : Cut($"c_{name}", 128),
            column.Name,
            column.SqlType,
            new(type, true),
            new(unit, true),
            new(pii, true));
    }

    private static string TypeOf(string sqlType)
    {
        var at = sqlType.IndexOf('(', StringComparison.Ordinal);
        return (at < 0 ? sqlType : sqlType[..at]).Trim().ToLowerInvariant() switch
        {
            "int" or "bigint" or "smallint" or "tinyint" => "int",
            "decimal" or "numeric" or "money" or "smallmoney" or "float" or "real" => "decimal",
            "bit" => "bool",
            "date" => "date",
            "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" => "datetime",
            _ => "string",
        };
    }

    /// <summary>The words of a name in upper case: <c>SaleValue_INR</c> gives SALE, VALUE and INR.</summary>
    private static HashSet<string> Tokens(string name) =>
        new(NotWord().Split(WordBreak().Replace(name, " ")).Where(word => word.Length > 0).Select(word => word.ToUpperInvariant()), StringComparer.Ordinal);

    /// <summary>Lower snake case: <c>QA_Tertiary Report</c> gives <c>qa_tertiary_report</c>.</summary>
    private static string Snake(string text) =>
        string.Join('_', NotWord().Split(WordBreak().Replace(text, "_").ToLowerInvariant()).Where(word => word.Length > 0));

    private static List<string> Words(params string[] candidates) =>
        [.. candidates.Select(word => word.Trim()).Where(word => word.Length is > 0 and <= MaxWord).Distinct(StringComparer.Ordinal)];

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max].TrimEnd('_', ' ');

    private static TenantAdminException Invalid(string field, string message) =>
        new(TenantAdminError.ValidationFailed, "Nothing was changed.") { Fields = [new(field, message)] };

    /// <summary>Between a lower-case letter or digit and an upper-case letter.</summary>
    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex WordBreak();

    [GeneratedRegex("[^A-Za-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex NotWord();
}
