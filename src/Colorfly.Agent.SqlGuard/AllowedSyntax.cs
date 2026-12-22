using System.Collections.Frozen;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Colorfly.Agent.SqlGuard;

/// <summary>The node types of rules A-01 to A-14 (E07 §5.1.1). Every other type is rejected, also one that a later parser brings.</summary>
internal static class AllowedSyntax
{
    public static FrozenSet<Type> Nodes { get; } = new[]
    {
        // Statement and queries
        typeof(TSqlScript), typeof(TSqlBatch), typeof(SelectStatement), typeof(WithCtesAndXmlNamespaces), typeof(CommonTableExpression),
        typeof(QuerySpecification), typeof(QueryParenthesisExpression), typeof(BinaryQueryExpression),
        typeof(SelectScalarExpression), typeof(SelectStarExpression), typeof(IdentifierOrValueExpression),

        // Tables
        typeof(FromClause), typeof(NamedTableReference), typeof(QueryDerivedTable), typeof(QualifiedJoin), typeof(UnqualifiedJoin),
        typeof(JoinParenthesisTableReference), typeof(SchemaObjectName), typeof(MultiPartIdentifier), typeof(Identifier),

        // Clauses
        typeof(WhereClause), typeof(GroupByClause), typeof(ExpressionGroupingSpecification), typeof(CompositeGroupingSpecification),
        typeof(RollupGroupingSpecification), typeof(CubeGroupingSpecification), typeof(GroupingSetsGroupingSpecification),
        typeof(GrandTotalGroupingSpecification), typeof(HavingClause), typeof(OrderByClause), typeof(ExpressionWithSortOrder),
        typeof(TopRowFilter), typeof(OffsetClause),

        // Conditions
        typeof(BooleanComparisonExpression), typeof(BooleanBinaryExpression), typeof(BooleanNotExpression), typeof(BooleanParenthesisExpression),
        typeof(BooleanIsNullExpression), typeof(BooleanTernaryExpression), typeof(LikePredicate), typeof(InPredicate), typeof(ExistsPredicate),
        typeof(SubqueryComparisonPredicate),

        // Values
        typeof(IntegerLiteral), typeof(NumericLiteral), typeof(RealLiteral), typeof(MoneyLiteral), typeof(StringLiteral), typeof(BinaryLiteral),
        typeof(NullLiteral), typeof(ColumnReferenceExpression), typeof(BinaryExpression), typeof(UnaryExpression), typeof(ParenthesisExpression),
        typeof(ScalarSubquery), typeof(SearchedCaseExpression), typeof(SearchedWhenClause), typeof(SimpleCaseExpression), typeof(SimpleWhenClause),
        typeof(CoalesceExpression), typeof(NullIfExpression), typeof(IIfCall), typeof(CastCall), typeof(ConvertCall), typeof(TryCastCall),
        typeof(TryConvertCall), typeof(AtTimeZoneCall), typeof(SqlDataTypeReference), typeof(MaxLiteral),

        // Functions
        typeof(FunctionCall), typeof(LeftFunctionCall), typeof(RightFunctionCall), typeof(OverClause), typeof(WindowFrameClause),
        typeof(WindowDelimiter), typeof(WithinGroupClause),
    }.ToFrozenSet();

    /// <summary>The named reason for a node that is never allowed, or null when there is none but "unsupported".</summary>
    public static string? ReasonFor(TSqlFragment node) => node switch
    {
        ExecuteStatement or ExecutableEntity or ExecuteSpecification => SqlRules.Exec,
        OpenRowsetTableReference or BulkOpenRowset or InternalOpenRowset or OpenQueryTableReference or AdHocTableReference
            or OpenXmlTableReference or OpenJsonTableReference or AdHocDataSource => SqlRules.RemoteOrRowset,
        VariableTableReference or VariableMethodCallTableReference => SqlRules.TempOrTableVariable,
        DeclareVariableStatement or DeclareTableVariableStatement or SetVariableStatement or SetOnOffStatement or SetCommandStatement
            or SetRowCountStatement or SetTextSizeStatement or SetTransactionIsolationLevelStatement or SetErrorLevelStatement => SqlRules.DeclareOrSet,
        DeclareCursorStatement or CursorStatement or CursorDefinition or CursorId => SqlRules.Cursor,
        VariableReference or GlobalVariableExpression or SelectSetVariable => SqlRules.VariableOrGlobal,
        WaitForStatement => SqlRules.WaitFor,
        TableHint => SqlRules.TableHint,
        OptimizerHint => SqlRules.QueryHint,
        ForClause => SqlRules.ForClause,
        ParameterlessCall or ParseCall or TryParseCall => SqlRules.EnvironmentFunction,
        FullTextPredicate or FullTextTableReference or SemanticTableReference => SqlRules.UnsupportedFunctionFamily,
        TableSampleClause => SqlRules.TableSample,
        _ => null,
    };
}
