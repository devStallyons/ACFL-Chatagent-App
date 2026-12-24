namespace Colorfly.Agent.Core.Exports;

/// <summary>
/// The first rows of a stored result as the texts of their cells, for the body of a report email (E10 BR-DLV-E10-43,
/// -65). Labels, scales, words for missing bases and masks are those of the chat table; personal data is always masked,
/// because the preview is kept with the confirmation and stands in the body of the email.
/// </summary>
/// <param name="Interpretation">The interpretation line of the answer.</param>
/// <param name="Columns">The columns shown, in order.</param>
/// <param name="Rows">One text per column shown.</param>
/// <param name="HiddenColumns">Columns of the result beyond the limit, which only the file has.</param>
public sealed record ReportPreview(string Interpretation, IReadOnlyList<PreviewColumn> Columns, IReadOnlyList<IReadOnlyList<string>> Rows, int HiddenColumns);

/// <param name="Header">With the unit, for example <c>Activation value (₹ lakh)</c>.</param>
/// <param name="IsFigure">Figures stand on the right.</param>
public sealed record PreviewColumn(string Header, bool IsFigure);
