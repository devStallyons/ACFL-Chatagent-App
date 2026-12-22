using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Scope;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Colorfly.Agent.SqlGuard;

/// <summary>
/// Accepts one SELECT on the <c>ai</c> views and nothing else (FR-SQL-002..004). Reads no database. The order is fixed:
/// <see cref="Check"/> first, then <see cref="Prepare"/>, because the row scope uses syntax that the model may not use.
/// </summary>
/// <remarks>The read-only login is the real protection of the data; the guard is a layer before it.</remarks>
public sealed class TSqlGuard(IGuardPolicySource policySource, IAiViews views) : ICompiledSqlCheck
{
    /// <summary>The policy in force, for the execution log.</summary>
    public GuardPolicy Policy => policySource.Policy;

    /// <param name="sql">The statement as the model, a stored query or the compiler wrote it.</param>
    /// <param name="profile">Whose SQL it is.</param>
    /// <param name="parameters">For <see cref="GuardProfile.Compiled"/>: parameters it may use, with <c>@</c>.</param>
    public GuardResult Check(string sql, GuardProfile profile, IReadOnlyCollection<string>? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(sql);
        return CheckLength(sql) ?? SqlTree.WithDeepStack(() => CheckTree(sql, profile, parameters ?? []));
    }

    /// <summary>
    /// Adds the row cap and the row scope to accepted SQL of the model (steps 4 and 4a of E07 §3.2). Only the result may run.
    /// </summary>
    /// <param name="sql">What <see cref="Check"/> accepted.</param>
    /// <param name="cap">The query asks for one row more, so the reader knows whether rows are missing.</param>
    /// <param name="scope">The rows the user may see.</param>
    /// <returns>The SQL, or the rule that stopped it.</returns>
    public (ScopedSql? Sql, GuardViolation? Violation) Prepare(GuardedSql sql, int cap, HierarchyScope scope)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(scope);
        return SqlTree.WithDeepStack(() =>
        {
            var statement = SqlTree.ParseOwn(sql.Text);
            return RowCap.Apply(statement, cap)
                ? (new ScopeRewriter(views, scope).Rewrite(statement), null)
                : ((ScopedSql?)null, new GuardViolation(SqlRules.CapRewriteFailed, 1, 1, SqlTree.TextOf(statement.QueryExpression, 60)));
        });
    }

    IReadOnlyList<string> ICompiledSqlCheck.Check(string sql, IReadOnlyCollection<string> parameters)
    {
        var result = Check(sql, GuardProfile.Compiled, parameters);
        return result.SyntaxError is { } problem
            ? [$"PARSE_ERROR:{problem.Line}:{problem.Column}"]
            : [.. result.Violations.Select(violation => violation.Rule).Distinct()];
    }

    private GuardResult? CheckLength(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return GuardResult.Reject(new SyntaxProblem(1, 1, "The statement is empty."));
        }

        if (sql.Length > Policy.Limits.Characters)
        {
            return GuardResult.Reject([new GuardViolation(SqlRules.TooLong, 1, 1, "")]);
        }

        return sql.Any(c => c < ' ' && c is not ('\t' or '\r' or '\n')) ? GuardResult.Reject([new GuardViolation(SqlRules.ControlCharacters, 1, 1, "")]) : null;
    }

    private GuardResult CheckTree(string sql, GuardProfile profile, IReadOnlyCollection<string> parameters)
    {
        if (SqlTree.IsTooDeep(sql))
        {
            return GuardResult.Reject([new GuardViolation(SqlRules.TooComplex("depth"), 1, 1, "")]);
        }

        var tree = SqlTree.Parse(sql, out var errors);
        if (errors.Count > 0 || tree is not TSqlScript script)
        {
            return GuardResult.Reject(errors.Count > 0
                ? new SyntaxProblem(errors[0].Line, errors[0].Column, errors[0].Message)
                : new SyntaxProblem(1, 1, "This is not T-SQL."));
        }

        var statements = script.Batches.SelectMany(batch => batch.Statements).ToList();
        if (script.Batches.Count != 1 || statements is not [SelectStatement select] || select.GetType() != typeof(SelectStatement))
        {
            return GuardResult.Reject(NotOneSelect(statements, script.Batches.Count));
        }

        var first = Visit(script, select, profile, parameters);
        if (first.Violations.Count > 0)
        {
            return GuardResult.Reject(first.Violations, first.Metrics);
        }

        // What runs is the text written anew, so that text has to pass as well.
        var text = SqlTree.Write(select);
        var own = SqlTree.ParseOwn(text);
        var second = Visit(own, own, profile, parameters);
        return second.Violations.Count == 0 && first.ViewNames.Order().SequenceEqual(second.ViewNames.Order())
            ? GuardResult.Accept(new GuardedSql(text, [.. first.ViewNames.Order()], PersonalData.IsRead(select, first.ViewNames, views)), first.Metrics)
            : throw new InvalidOperationException("The accepted statement changed when it was written anew.");
    }

    private PolicyVisitor Visit(TSqlFragment root, SelectStatement select, GuardProfile profile, IReadOnlyCollection<string> parameters)
    {
        var visitor = new PolicyVisitor(Policy, profile, parameters, TableNames.CteReferences(select), views);
        root.Accept(visitor);
        visitor.Finish(select);
        return visitor;
    }

    /// <summary>Names what is wrong with each statement, and the known dangers inside.</summary>
    private static List<GuardViolation> NotOneSelect(List<TSqlStatement> statements, int batches)
    {
        if (statements.Count == 0)
        {
            return [new GuardViolation(SqlRules.NotASelect, 1, 1, "")];
        }

        var found = new List<GuardViolation>();
        if (statements.Count > 1 || batches > 1)
        {
            Add(SqlRules.MultipleStatements, statements[^1]);
        }

        foreach (var statement in statements.Take(5))
        {
            if (statement.GetType() != typeof(SelectStatement))
            {
                Add(SqlRules.NotASelect, statement);
            }

            var parts = new Collector<TSqlFragment>();
            statement.Accept(parts);
            foreach (var part in parts.Found)
            {
                AddDanger(part);
            }
        }

        return found;

        void AddDanger(TSqlFragment part)
        {
            if (AllowedSyntax.ReasonFor(part) is { } reason)
            {
                Add(reason, part);
            }

            if (part is SelectStatement { Into: { } into })
            {
                Add(SqlRules.SelectInto, into);
            }

            if (part is SchemaObjectName { BaseIdentifier: { } name } && PolicyVisitor.IsProcedureName(name))
            {
                Add(SqlRules.XpSpCall, part);
            }
        }

        // One violation of each kind is enough: the whole text has to go.
        void Add(string rule, TSqlFragment part)
        {
            if (!found.Exists(violation => violation.Rule == rule))
            {
                found.Add(new(rule, Math.Max(1, part.StartLine), Math.Max(1, part.StartColumn), SqlTree.TextOf(part, 60)));
            }
        }
    }
}
