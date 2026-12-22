using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Colorfly.Agent.SqlGuard;

/// <content>Rules on expressions and types.</content>
internal sealed partial class PolicyVisitor
{
    private static readonly HashSet<SqlDataTypeOption> Types =
    [
        SqlDataTypeOption.BigInt, SqlDataTypeOption.Int, SqlDataTypeOption.SmallInt, SqlDataTypeOption.TinyInt, SqlDataTypeOption.Bit,
        SqlDataTypeOption.Decimal, SqlDataTypeOption.Numeric, SqlDataTypeOption.Money, SqlDataTypeOption.SmallMoney, SqlDataTypeOption.Float,
        SqlDataTypeOption.Real, SqlDataTypeOption.DateTime, SqlDataTypeOption.SmallDateTime, SqlDataTypeOption.Date, SqlDataTypeOption.Time,
        SqlDataTypeOption.DateTime2, SqlDataTypeOption.DateTimeOffset, SqlDataTypeOption.Char, SqlDataTypeOption.VarChar, SqlDataTypeOption.NChar,
        SqlDataTypeOption.NVarChar,
    ];

    private void CheckExpression(TSqlFragment fragment)
    {
        switch (fragment)
        {
            case ColumnReferenceExpression column:
                UnsupportedIf(column.ColumnType is not (ColumnType.Regular or ColumnType.Wildcard), column.ColumnType.ToString(), column);
                if (column.MultiPartIdentifier is { } name)
                {
                    CheckColumnName(name);
                }

                break;
            case SelectStarExpression { Qualifier: { } qualifier }:
                UnsupportedIf(qualifier.Identifiers.Count > 2, "QualifiedStar", qualifier);
                break;
            case BinaryExpression binary:
                UnsupportedIf(
                    binary.BinaryExpressionType is not (BinaryExpressionType.Add or BinaryExpressionType.Subtract or BinaryExpressionType.Multiply
                        or BinaryExpressionType.Divide or BinaryExpressionType.Modulo),
                    binary.BinaryExpressionType.ToString(), binary);
                break;
            case UnaryExpression unary:
                UnsupportedIf(unary.UnaryExpressionType is not (UnaryExpressionType.Positive or UnaryExpressionType.Negative), unary.UnaryExpressionType.ToString(), unary);
                break;
            case BooleanComparisonExpression comparison:
                CheckComparison(comparison.ComparisonType, comparison);
                break;
            case SubqueryComparisonPredicate comparison:
                CheckComparison(comparison.ComparisonType, comparison);
                break;
            case LikePredicate like:
                UnsupportedIf(like.OdbcEscape, "OdbcEscape", like);
                break;
            case WhereClause where:
                UnsupportedIf(where.SearchCondition is null, "CurrentOf", where);
                break;
            case BinaryLiteral binary:
                UnsupportedIf(binary.Value.Length > 2 + (2 * MaxBinaryBytes), "LongBinaryLiteral", binary);
                break;
            case SqlDataTypeReference type:
                UnsupportedIf(!Types.Contains(type.SqlDataTypeOption) || type.Name is { Identifiers.Count: > 1 }, "DataType", type);
                break;
            case WithinGroupClause within:
                UnsupportedIf(within.HasGraphPath, "GraphPath", within);
                break;
            case FunctionCall call:
                CheckFunction(call);
                break;
        }
    }

    private void CheckComparison(BooleanComparisonType type, TSqlFragment node) => UnsupportedIf(
        type is not (BooleanComparisonType.Equals or BooleanComparisonType.GreaterThan or BooleanComparisonType.LessThan
            or BooleanComparisonType.GreaterThanOrEqualTo or BooleanComparisonType.LessThanOrEqualTo or BooleanComparisonType.NotEqualToBrackets
            or BooleanComparisonType.NotEqualToExclamation or BooleanComparisonType.NotLessThan or BooleanComparisonType.NotGreaterThan),
        type.ToString(), node);
}
