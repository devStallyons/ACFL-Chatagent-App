namespace Colorfly.Agent.Core.Llm;

/// <summary>
/// The model of the runs that start from now on. It starts as <see cref="LlmOptions.ModelInUse"/>. In Development the test
/// client switches it between the product model and a model for development without a restart, which would throw away
/// what the service has read, such as the checked days of the data. Elsewhere it has no choices and never changes, so the
/// rule of one model (DR-0065) holds. A run takes the model once, when it starts: all its calls and records name that model.
/// </summary>
public sealed class ModelSwitch
{
    private string current;

    /// <param name="settings">The model settings.</param>
    /// <param name="choices">The models it may switch to; empty outside Development.</param>
    public ModelSwitch(LlmOptions settings, IReadOnlyList<string> choices)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(choices);
        current = settings.ModelInUse;
        Choices = choices;
    }

    /// <summary>The models it may switch to.</summary>
    public IReadOnlyList<string> Choices { get; }

    /// <summary>The model a run takes when it starts now.</summary>
    public string Current => Volatile.Read(ref current);

    /// <returns>False, and no change, for a model that is not one of <see cref="Choices"/>.</returns>
    public bool TrySwitch(string? model)
    {
        if (model is null || !Choices.Contains(model, StringComparer.Ordinal))
        {
            return false;
        }

        Volatile.Write(ref current, model);
        return true;
    }
}
