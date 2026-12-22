using Colorfly.Agent.Core.Queries;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace Colorfly.Agent.SqlGuard;

internal static class PersonalData
{
    /// <summary>
    /// True when the statement names a column with personal data of a view it reads, or has a <c>*</c> over such a view. It does
    /// not follow the column to the result, so it errs on the safe side.
    /// </summary>
    public static bool IsRead(SelectStatement statement, IReadOnlyCollection<string> viewNames, IAiViews views)
    {
        var names = viewNames.SelectMany(name => views.Find(name)!.Columns).Where(column => column.Pii != "none")
            .Select(column => column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0)
        {
            return false;
        }

        var stars = new Collector<SelectStarExpression>();
        var columns = new Collector<ColumnReferenceExpression>();
        statement.Accept(stars);
        statement.Accept(columns);
        return stars.Found.Count > 0 || columns.Found.Exists(column => column.MultiPartIdentifier is { Identifiers: [.., var last] } && names.Contains(last.Value));
    }
}
