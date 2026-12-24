using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Colorfly.Agent.Core.Delivery;
using Colorfly.Agent.Core.Language;
using Colorfly.Agent.Infrastructure.Hosting;

namespace Colorfly.Agent.Infrastructure.Delivery;

/// <summary>
/// The data files of E10, read at first use: <c>config/whatsapp-*.yaml</c>, <c>config/delivery-texts.yaml</c> and the
/// templates of emails and of the unsubscribe page.
/// </summary>
internal sealed class DeliveryData(string dataRoot)
{
    private readonly DataFolder files = new(dataRoot);
    private readonly Lazy<WhatsAppErrorCodes> errors = new(() => LoadErrors(new(dataRoot)));
    private readonly Lazy<StopKeywords> stops = new(() => LoadStops(new(dataRoot)));
    private readonly Lazy<TemplatesFile> templates = new(() => new DataFolder(dataRoot).ReadYaml<TemplatesFile>("config/whatsapp-templates.yaml"));
    private readonly Lazy<TextsFile> texts = new(() => new DataFolder(dataRoot).ReadYaml<TextsFile>("config/delivery-texts.yaml"));

    public WhatsAppErrorCodes Errors => errors.Value;

    public StopKeywords Stops => stops.Value;

    public TemplatesFile Templates => templates.Value;

    /// <summary>A text in the language; Hinglish and anything missing in Hindi use English.</summary>
    public string Text(ReplyLanguage language, string key, params ReadOnlySpan<(string Name, string Value)> values)
    {
        var set = language == ReplyLanguage.Hindi ? texts.Value.Hi : texts.Value.En;
        var text = set.TryGetValue(key, out var found) ? found : texts.Value.En.TryGetValue(key, out var english) ? english : key;
        foreach (var (name, value) in values)
        {
            text = text.Replace("{" + name + "}", value, StringComparison.Ordinal);
        }

        return text;
    }

    public string EmailTemplate(ReplyLanguage language, string extension) =>
        files.Read($"templates/email/report.{(language == ReplyLanguage.Hindi ? "hi" : "en")}.{extension}");

    public string UnsubscribePage() => files.Read("templates/web/unsubscribe.html");

    private static WhatsAppErrorCodes LoadErrors(DataFolder folder)
    {
        var file = folder.ReadYaml<ErrorsFile>("config/whatsapp-errors.yaml");
        return new(file.Transient.ToHashSet(), file.Permanent.ToHashSet(), file.Template.ToHashSet());
    }

    private static StopKeywords LoadStops(DataFolder folder)
    {
        var file = folder.ReadYaml<StopsFile>("config/whatsapp-stop-keywords.yaml");
        return new(file.Keywords, file.Payloads);
    }

    internal sealed class ErrorsFile
    {
        public int Version { get; set; }

        public List<int> Transient { get; set; } = [];

        public List<int> Permanent { get; set; } = [];

        public List<int> Template { get; set; } = [];
    }

    internal sealed class StopsFile
    {
        public int Version { get; set; }

        public List<string> Keywords { get; set; } = [];

        public List<string> Payloads { get; set; } = [];
    }

    internal sealed class TextsFile
    {
        public int Version { get; set; }

        public Dictionary<string, string> En { get; set; } = [];

        public Dictionary<string, string> Hi { get; set; } = [];
    }
}

/// <summary>The templates of <c>config/whatsapp-templates.yaml</c> (BR-DLV-E10-26).</summary>
internal sealed class TemplatesFile
{
    public int Version { get; set; }

    public string Brand { get; set; } = "";

    public List<TemplateDefinition> Templates { get; set; } = [];

    public TemplateDefinition Get(string name) => Templates.Find(template => template.Name == name)
        ?? throw new InvalidOperationException($"config/whatsapp-templates.yaml has no template {name}.");
}

internal sealed class TemplateDefinition
{
    public string Name { get; set; } = "";

    public string Category { get; set; } = "UTILITY";

    /// <summary><c>DOCUMENT</c>, <c>TEXT</c> or <c>NONE</c>.</summary>
    public string Header { get; set; } = "NONE";

    public Dictionary<string, string>? HeaderText { get; set; }

    public List<TemplateVariable> Variables { get; set; } = [];

    public List<TemplateButton> Buttons { get; set; } = [];

    public Dictionary<string, string> Body { get; set; } = [];

    public Dictionary<string, string> Footer { get; set; } = [];
}

internal sealed class TemplateVariable
{
    public string Name { get; set; } = "";

    public int Max { get; set; }
}

internal sealed class TemplateButton
{
    public string Type { get; set; } = "";

    public Dictionary<string, string> Text { get; set; } = [];

    public string? Payload { get; set; }

    public string? Url { get; set; }
}

/// <summary>
/// The smallest template engine that the emails need [DR-0013 is open]: <c>{{name}}</c> for a value and
/// <c>{{#name}}…{{/name}}</c> for a part shown only when the value is not empty. Values are HTML-escaped for HTML, except
/// those in <c>{{{name}}}</c>, which hold HTML that code has built from escaped parts.
/// </summary>
internal static partial class MiniTemplate
{
    public static string Render(string template, IReadOnlyDictionary<string, string?> values, bool html)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(values);
        var text = Section().Replace(template, match => values.GetValueOrDefault(match.Groups[1].Value) is { Length: > 0 } ? match.Groups[2].Value : "");
        text = Raw().Replace(text, match => values.GetValueOrDefault(match.Groups[1].Value) ?? ""); // HTML that code built and escaped
        text = Value().Replace(text, match =>
        {
            var value = values.GetValueOrDefault(match.Groups[1].Value) ?? "";
            return html ? WebUtility.HtmlEncode(value) : value;
        });
        return html ? text : Blank().Replace(text, "\n\n").Trim() + "\n";
    }

    [GeneratedRegex(@"\{\{#(\w+)\}\}(.*?)\{\{/\1\}\}", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Section();

    [GeneratedRegex(@"\{\{\{(\w+)\}\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Raw();

    [GeneratedRegex(@"\{\{(\w+)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Value();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex Blank();
}

/// <summary>Text of an exception or a provider answer, made safe to store: addresses masked, cut to 500 characters.</summary>
internal static partial class SafeError
{
    public static string Of(string? message)
    {
        var text = Email().Replace(message ?? "", match => Addresses.MaskEmail(match.Value));
        text = Phone().Replace(text, match => Addresses.MaskPhone(match.Value) is var masked && masked != "***" ? masked : "***");
        var clean = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            clean.Append(char.IsControl(c) ? ' ' : c);
        }

        return clean.Length <= 500 ? clean.ToString() : clean.ToString(0, 500);
    }

    [GeneratedRegex(@"[^\s@<>""',;]+@[^\s@<>""',;]+\.[A-Za-z]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex Email();

    [GeneratedRegex(@"\+?\d[\d \-]{7,}\d", RegexOptions.CultureInvariant)]
    private static partial Regex Phone();
}
