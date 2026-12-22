using System.Data;
using System.Globalization;
using Colorfly.Agent.Core.Queries;

namespace Colorfly.Agent.Catalogue.Compile;

/// <summary>A type as the catalogue writes it, for example <c>nvarchar(64)</c> or <c>decimal(18,2)</c>.</summary>
/// <param name="Type">SQL type.</param>
/// <param name="Size">For text.</param>
/// <param name="Precision">For decimal.</param>
/// <param name="Scale">For decimal.</param>
internal sealed record SqlType(SqlDbType Type, int? Size = null, byte? Precision = null, byte? Scale = null)
{
    public bool IsText => Type is SqlDbType.NVarChar or SqlDbType.VarChar;

    /// <exception cref="FormatException">The type is not supported.</exception>
    public static SqlType Parse(string text)
    {
        var open = text.IndexOf('(', StringComparison.Ordinal);
        var name = (open < 0 ? text : text[..open]).Trim().ToLowerInvariant();
        var numbers = open < 0
            ? []
            : text[(open + 1)..^1].Split(',', StringSplitOptions.TrimEntries).Select(part => part == "max" ? -1 : int.Parse(part, CultureInfo.InvariantCulture)).ToArray();
        return name switch
        {
            "date" => new(SqlDbType.Date),
            "datetime2" or "datetime" => new(SqlDbType.DateTime2),
            "bit" => new(SqlDbType.Bit),
            "tinyint" or "smallint" or "int" => new(SqlDbType.Int),
            "bigint" => new(SqlDbType.BigInt),
            "float" or "real" => new(SqlDbType.Float),
            "decimal" or "numeric" => new(SqlDbType.Decimal, Precision: (byte)numbers.ElementAtOrDefault(0), Scale: (byte)numbers.ElementAtOrDefault(1)),
            "varchar" or "char" => new(SqlDbType.VarChar, numbers.ElementAtOrDefault(0)),
            "nvarchar" or "nchar" => new(SqlDbType.NVarChar, numbers.ElementAtOrDefault(0)),
            _ => throw new FormatException($"The SQL type {name} is not supported."),
        };
    }

    /// <summary>Whether a column of the other type can be used as if it had this one. Lengths do not matter.</summary>
    public bool FitsWith(SqlType other) => FamilyOf(Type) == FamilyOf(other.Type);

    /// <summary>The value of a user in this type, or null when it is not one.</summary>
    public object? Read(string value)
    {
        const NumberStyles Whole = NumberStyles.AllowLeadingSign;
        return Type switch
        {
            SqlDbType.Date or SqlDbType.DateTime2 => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                ? day.ToDateTime(TimeOnly.MinValue)
                : null,
            SqlDbType.Bit => value.ToLowerInvariant() switch { "1" or "true" or "yes" => true, "0" or "false" or "no" => false, _ => null },
            SqlDbType.Int => int.TryParse(value, Whole, CultureInfo.InvariantCulture, out var number) ? number : null,
            SqlDbType.BigInt => long.TryParse(value, Whole, CultureInfo.InvariantCulture, out var number) ? number : null,
            SqlDbType.Float => double.TryParse(value, Whole | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ? number : null,
            SqlDbType.Decimal => decimal.TryParse(value, Whole | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ? number : null,
            _ => value.Length <= Size ? value : null,
        };
    }

    public QueryParameter ToParameter(string name, object value) => new(name, Type, value) { Size = Size, Precision = Precision, Scale = Scale };

    private static int FamilyOf(SqlDbType type) => type switch
    {
        SqlDbType.NVarChar or SqlDbType.VarChar => 1,
        SqlDbType.Date or SqlDbType.DateTime2 => 2,
        SqlDbType.Bit => 3,
        _ => 4,
    };
}
