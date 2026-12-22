using System.Data;
using System.Globalization;
using Colorfly.Agent.Core.Queries;
using Colorfly.Agent.Core.Scope;

namespace Colorfly.Agent.Catalogue.Compile;

/// <summary>Numbers the parameters in the order in which the text needs them. The same value gets the same name again.</summary>
internal sealed class SqlParameters
{
    private readonly List<QueryParameter> all = [];

    /// <summary>The parameters named <c>@p1</c>, <c>@p2</c> and so on; the scope has names of its own.</summary>
    private int numbered;

    public IReadOnlyList<QueryParameter> All => all;

    /// <summary>The name to write into the text.</summary>
    /// <param name="type">The type of the column.</param>
    /// <param name="value">The value.</param>
    /// <param name="sensitive">Personal data: the execution log gets a placeholder (E07).</param>
    public string Add(SqlType type, object value, bool sensitive = false)
    {
        var parameter = type.ToParameter(NextName(), value) with { Sensitive = sensitive };
        if (all.Find(other => other with { Name = parameter.Name } == parameter) is { } same)
        {
            return same.Name;
        }

        all.Add(parameter);
        numbered++;
        return parameter.Name;
    }

    public string Add(DateOnly day) => Add(new(SqlDbType.Date), day.ToDateTime(TimeOnly.MinValue));

    /// <summary>The codes of the row scope as a JSON array (BR-SEC-E15-20). The execution log must not get them.</summary>
    public string AddScope(HierarchyScope scope, ScopeKey key)
    {
        var name = ScopeParameters.NameOf(key);
        if (!all.Exists(other => other.Name == name))
        {
            all.Add(new(name, SqlDbType.NVarChar, ScopeParameters.ValueOf(scope, key)) { Size = -1, Sensitive = true });
        }

        return name;
    }

    private string NextName() => string.Create(CultureInfo.InvariantCulture, $"@p{numbered + 1}");
}
