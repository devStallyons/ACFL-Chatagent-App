using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Colorfly.Agent.SqlGuard;

/// <content>Rules on names of tables, columns and functions.</content>
internal sealed partial class PolicyVisitor
{
    private static readonly HashSet<string> SystemNames =
        new(["sys", "information_schema", "master", "msdb", "tempdb", "model"], StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> DatePartFunctions =
        new(["DATEADD", "DATEDIFF", "DATEDIFF_BIG", "DATEPART", "DATENAME", "DATETRUNC"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Only in lower case: the server knows no other spelling.</summary>
    private static readonly HashSet<string> XmlMethods = new(["value", "query", "nodes", "exist", "modify"], StringComparer.Ordinal);

    internal static bool IsTemporary(Identifier name) => name.Value.StartsWith('#') || name.Value.StartsWith('@');

    private void CheckTable(NamedTableReference table)
    {
        var name = table.SchemaObject;
        UnsupportedIf(table.TemporalClause is not null, "TemporalClause", table);
        UnsupportedIf(table.ForPath, "ForPath", table);
        if (cteReferences.Contains(table))
        {
            return;
        }

        var parts = name.Identifiers;
        if (IsTemporary(name.BaseIdentifier))
        {
            Reject(SqlRules.TempOrTableVariable, name);
            return;
        }

        Check(parts.Count <= 2, SqlRules.MultipartName, name);
        Check(!IsProcedureName(name.BaseIdentifier), SqlRules.XpSpCall, name);
        if (IsSystemName(parts))
        {
            Reject(SqlRules.SystemObject, name);
        }
        else if (!"ai".Equals(name.SchemaIdentifier?.Value, StringComparison.OrdinalIgnoreCase))
        {
            Reject(SqlRules.SchemaNotAllowed, name);
        }
        else if (parts.Count == 2)
        {
            CheckView(name);
        }
    }

    /// <summary>
    /// Reading a view without a known scope could show rows of others, so it is never allowed. Our own code may read every
    /// view of the file but the user scope, which only the scope resolver reads.
    /// </summary>
    private void CheckView(SchemaObjectName name)
    {
        var view = views.Find(TableNames.ViewName(name)!);
        var readable = view is not null && !view.Name.Equals("ai.user_scope", StringComparison.OrdinalIgnoreCase)
            && (profile == GuardProfile.Compiled || view.ScopeNeutral || view.Scope.Count > 0);
        Check(readable, SqlRules.ScopeRewriteFailed, name);
        if (readable)
        {
            viewNames.Add(view!.Name);
        }
    }

    /// <summary>A column may be written as <c>column</c>, <c>table.column</c> or <c>ai.view.column</c>.</summary>
    private void CheckColumnName(MultiPartIdentifier name)
    {
        if (name.Identifiers.Count > 3)
        {
            Reject(SqlRules.MultipartName, name);
        }
        else if (name.Identifiers.Count == 3 && !"ai".Equals(name.Identifiers[0].Value, StringComparison.OrdinalIgnoreCase))
        {
            Reject(SystemNames.Contains(name.Identifiers[0].Value) ? SqlRules.SystemObject : SqlRules.SchemaNotAllowed, name);
        }
    }

    private void CheckFunction(FunctionCall call)
    {
        var name = call.FunctionName.Value;
        datePart = DatePartFunctions.Contains(name) && call.Parameters is [IdentifierLiteral part, ..] ? part : null;
        if (call.CallTarget is { } target)
        {
            CheckCallTarget(target, name);
            Reject(IsProcedureName(call.FunctionName) ? SqlRules.XpSpCall : SqlRules.FunctionNotAllowed(Shorten(name)), call);
            rejectedUntil = Math.Max(rejectedUntil, call.LastTokenIndex);
        }
        else if (policy.EnvironmentFunctions.Contains(name))
        {
            Reject(SqlRules.EnvironmentFunction, call);
        }
        else if (policy.UnsupportedFunctions.Contains(name))
        {
            Reject(SqlRules.UnsupportedFunctionFamily, call);
        }
        else
        {
            Check(policy.Functions.Contains(name), SqlRules.FunctionNotAllowed(Shorten(name)), call);
        }

        UnsupportedIf(
            call.JsonParameters.Count > 0 || call.JsonOrderByClause is not null || call.AbsentOrNullOnNull.Count > 0 || call.ReturnType.Count > 0
                || call.WithArrayWrapper,
            "JsonFunction", call);
    }

    /// <summary>Whose function it is: <c>dbo.name()</c>, <c>database.schema.name()</c>, or a method of an XML column.</summary>
    private void CheckCallTarget(CallTarget target, string name)
    {
        if (XmlMethods.Contains(name))
        {
            Reject(SqlRules.UnsupportedFunctionFamily, target);
        }
        else if (target is MultiPartIdentifierCallTarget { MultiPartIdentifier: { } owner })
        {
            Check(owner.Identifiers.Count == 1, SqlRules.MultipartName, owner);
            Check("ai".Equals(owner.Identifiers[^1].Value, StringComparison.OrdinalIgnoreCase), SqlRules.SchemaNotAllowed, owner);
        }
    }

    /// <summary>No table-valued function of the <c>ai</c> schema has been reviewed yet, so none is allowed (rule A-08).</summary>
    private void RejectTableFunction(TSqlFragment function)
    {
        if (function is not SchemaObjectFunctionTableReference { SchemaObject: var name })
        {
            var called = (function as GlobalFunctionTableReference)?.Name.Value ?? "";
            Reject(SqlRules.FunctionNotAllowed(Shorten(called)), function);
            return;
        }

        Check(name.Identifiers.Count <= 2, SqlRules.MultipartName, name);
        Check(!IsProcedureName(name.BaseIdentifier), SqlRules.XpSpCall, name);
        var isSystem = IsSystemName(name.Identifiers) || StartsWith(name.BaseIdentifier, "fn_") || StartsWith(name.BaseIdentifier, "dm_");
        var isAi = "ai".Equals(name.SchemaIdentifier?.Value, StringComparison.OrdinalIgnoreCase);
        Reject(
            isSystem ? SqlRules.SystemObject
                : isAi ? SqlRules.FunctionNotAllowed(Shorten(name.BaseIdentifier.Value))
                : SqlRules.SchemaNotAllowed,
            name);
    }

    private static bool IsSystemName(IList<Identifier> parts) =>
        parts.Any(part => SystemNames.Contains(part.Value) || StartsWith(part, "sys"));

    internal static bool IsProcedureName(Identifier name) => StartsWith(name, "xp_") || StartsWith(name, "sp_");

    private static bool StartsWith(Identifier name, string prefix) => name.Value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    private static string Shorten(string name) => name.Length <= 40 ? name : name[..40];
}
