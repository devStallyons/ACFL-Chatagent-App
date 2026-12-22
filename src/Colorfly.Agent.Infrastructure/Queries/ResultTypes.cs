using Colorfly.Agent.Core.Runs.Events;

namespace Colorfly.Agent.Infrastructure.Queries;

/// <summary>The column type of a stored result for a SQL type.</summary>
internal static class ResultTypes
{
    /// <param name="sqlType">For example <c>decimal(18,2)</c>.</param>
    /// <returns>Null for types without a useful text, such as binary data.</returns>
    public static ColumnType? Of(string sqlType)
    {
        var end = sqlType.IndexOf('(', StringComparison.Ordinal);
        return (end < 0 ? sqlType : sqlType[..end]).ToLowerInvariant() switch
        {
            "nvarchar" or "varchar" or "nchar" or "char" or "ntext" or "text" or "uniqueidentifier" or "time" => ColumnType.Text,
            "bigint" or "int" or "smallint" or "tinyint" => ColumnType.WholeNumber,
            "decimal" or "numeric" or "money" or "smallmoney" or "float" or "real" => ColumnType.DecimalNumber,
            "bit" => ColumnType.Boolean,
            "date" => ColumnType.Date,
            "datetime" or "smalldatetime" or "datetime2" or "datetimeoffset" => ColumnType.DateTime,
            _ => null,
        };
    }
}
