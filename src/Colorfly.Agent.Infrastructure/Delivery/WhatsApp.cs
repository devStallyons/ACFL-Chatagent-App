using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Colorfly.Agent.Core.Delivery;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Delivery;

/// <summary>A template as Meta lists it.</summary>
internal sealed record MetaTemplate(string Name, string Language, string Status, string Category, string? Id);

/// <summary>An error of the Graph API, or no answer at all.</summary>
internal sealed class WhatsAppException(int? code, int? httpStatus, string message, bool ambiguous = false) : Exception(message)
{
    public int? Code { get; } = code;

    public int? HttpStatus { get; } = httpStatus;

    /// <summary>The request was sent and no answer came.</summary>
    public bool Ambiguous { get; } = ambiguous;
}

/// <summary>The WhatsApp Cloud API, as thin as possible [DR-0033] (IR-007).</summary>
internal interface IWhatsAppClient
{
    /// <exception cref="WhatsAppException">The API refused or did not answer.</exception>
    Task<string> UploadMediaAsync(byte[] content, string fileName, string mime, CancellationToken ct);

    /// <param name="to">E.164 with the plus.</param>
    /// <param name="name">Template.</param>
    /// <param name="language"><c>en</c> or <c>hi</c>.</param>
    /// <param name="components">Header, body and button parameters.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The wamid.</returns>
    Task<string> SendTemplateAsync(string to, string name, string language, JsonArray components, CancellationToken ct);

    /// <summary>Free-form text, only inside the 24-hour window (BR-DLV-E10-14).</summary>
    Task<string> SendTextAsync(string to, string body, CancellationToken ct);

    Task<IReadOnlyList<MetaTemplate>> ListTemplatesAsync(CancellationToken ct);

    /// <returns>The id of the template at Meta.</returns>
    Task<string> CreateTemplateAsync(JsonObject template, CancellationToken ct);
}

/// <summary>The HTTP stack of the Graph API; tests replace it with an in-process fake.</summary>
internal sealed class WhatsAppTransport(HttpMessageHandler handler)
{
    public HttpMessageHandler Handler { get; } = handler;
}

/// <summary><c>Live</c> mode: the Graph API over HTTPS with the System User token.</summary>
internal sealed class GraphWhatsAppClient : IWhatsAppClient, IDisposable
{
    private readonly WhatsAppOptions options;
    private readonly HttpClient http;

    public GraphWhatsAppClient(WhatsAppTransport transport, IOptions<WhatsAppOptions> options)
    {
        ArgumentNullException.ThrowIfNull(transport);
        this.options = options.Value;
        http = new HttpClient(transport.Handler, disposeHandler: false)
        {
            BaseAddress = new($"{this.options.GraphBaseUrl.TrimEnd('/')}/{this.options.GraphApiVersion}/"),
            Timeout = Timeout.InfiniteTimeSpan, // each call has its own
        };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", this.options.AccessToken);
    }

    public async Task<string> UploadMediaAsync(byte[] content, string fileName, string mime, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new(mime);
        form.Add(file, "file", fileName);
        form.Add(new StringContent(mime), "type");
        form.Add(new StringContent("whatsapp"), "messaging_product");
        var answer = await PostAsync($"{options.PhoneNumberId}/media", form, options.UploadTimeoutSeconds, ct);
        return answer["id"]?.GetValue<string>() ?? throw new WhatsAppException(null, 200, "The upload gave no media id.");
    }

    public async Task<string> SendTemplateAsync(string to, string name, string language, JsonArray components, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["messaging_product"] = "whatsapp",
            ["to"] = to.TrimStart('+'),
            ["type"] = "template",
            ["template"] = new JsonObject { ["name"] = name, ["language"] = new JsonObject { ["code"] = language }, ["components"] = components },
        };
        return WamidOf(await PostAsync($"{options.PhoneNumberId}/messages", Json(body), options.SendTimeoutSeconds, ct));
    }

    public async Task<string> SendTextAsync(string to, string body, CancellationToken ct)
    {
        var message = new JsonObject
        {
            ["messaging_product"] = "whatsapp",
            ["to"] = to.TrimStart('+'),
            ["type"] = "text",
            ["text"] = new JsonObject { ["body"] = body },
        };
        return WamidOf(await PostAsync($"{options.PhoneNumberId}/messages", Json(message), options.SendTimeoutSeconds, ct));
    }

    public async Task<IReadOnlyList<MetaTemplate>> ListTemplatesAsync(CancellationToken ct)
    {
        var templates = new List<MetaTemplate>();
        var next = $"{options.WabaId}/message_templates?fields=name,language,status,category,id&limit=100";
        for (var page = 0; next is not null && page < 20; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, next);
            var answer = await SendAsync(request, options.SendTimeoutSeconds, ct);
            foreach (var item in answer["data"]?.AsArray() ?? [])
            {
                templates.Add(new(
                    item?["name"]?.GetValue<string>() ?? "", item?["language"]?.GetValue<string>() ?? "", item?["status"]?.GetValue<string>() ?? "",
                    item?["category"]?.GetValue<string>() ?? "", item?["id"]?.GetValue<string>()));
            }

            next = answer["paging"]?["next"]?.GetValue<string>();
        }

        return templates;
    }

    public async Task<string> CreateTemplateAsync(JsonObject template, CancellationToken ct)
    {
        var answer = await PostAsync($"{options.WabaId}/message_templates", Json(template), options.SendTimeoutSeconds, ct);
        return answer["id"]?.GetValue<string>() ?? "";
    }

    public void Dispose() => http.Dispose();

    private static StringContent Json(JsonObject body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private static string WamidOf(JsonObject answer) =>
        answer["messages"]?[0]?["id"]?.GetValue<string>() ?? throw new WhatsAppException(null, 200, "The answer has no message id.");

    private async Task<JsonObject> PostAsync(string path, HttpContent content, int timeoutSeconds, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        return await SendAsync(request, timeoutSeconds, ct);
    }

    private async Task<JsonObject> SendAsync(HttpRequestMessage request, int timeoutSeconds, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new WhatsAppException(null, null, "The Graph API did not answer in time.", ambiguous: true);
        }
        catch (HttpRequestException ex) when (ex.InnerException is SocketException or IOException || ex.HttpRequestError != HttpRequestError.Unknown)
        {
            throw new WhatsAppException(null, null, $"The Graph API cannot be reached: {ex.HttpRequestError}.");
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            JsonObject? body = null;
            try
            {
                body = JsonNode.Parse(text) as JsonObject;
            }
            catch (JsonException)
            {
                // an HTML page of a proxy, for example
            }

            if (response.IsSuccessStatusCode && body is not null)
            {
                return body;
            }

            var error = body?["error"];
            var code = error?["code"]?.GetValueKind() == JsonValueKind.Number ? error["code"]!.GetValue<int>() : (int?)null;
            throw new WhatsAppException(code, (int)response.StatusCode, error?["message"]?.GetValue<string>() ?? $"HTTP {(int)response.StatusCode}");
        }
    }
}

/// <summary><c>Stub</c> mode (development and CI): every send is written to the log, masked, and nothing leaves.</summary>
internal sealed partial class StubWhatsAppClient(DeliveryData data, ILogger<StubWhatsAppClient> logger) : IWhatsAppClient
{
    public Task<string> UploadMediaAsync(byte[] content, string fileName, string mime, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        LogUpload(fileName, content.Length);
        return Task.FromResult("stub-media-" + Guid.NewGuid().ToString("N"));
    }

    public Task<string> SendTemplateAsync(string to, string name, string language, JsonArray components, CancellationToken ct)
    {
        var masked = Addresses.MaskPhone(to);
        LogTemplate(masked, name, language);
        return Task.FromResult("wamid.stub." + Guid.NewGuid().ToString("N"));
    }

    public Task<string> SendTextAsync(string to, string body, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        var masked = Addresses.MaskPhone(to);
        var length = body.Length;
        LogText(masked, length);
        return Task.FromResult("wamid.stub." + Guid.NewGuid().ToString("N"));
    }

    /// <summary>Every template of the registry file, approved.</summary>
    public Task<IReadOnlyList<MetaTemplate>> ListTemplatesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<MetaTemplate>>(
        [.. data.Templates.Templates.SelectMany(template => template.Body.Keys.Select(language => new MetaTemplate(template.Name, language, "APPROVED", template.Category, null)))]);

    public Task<string> CreateTemplateAsync(JsonObject template, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(template);
        var name = template["name"]?.GetValue<string>() ?? "";
        var language = template["language"]?.GetValue<string>() ?? "";
        LogCreate(name, language);
        return Task.FromResult("stub-template-" + Guid.NewGuid().ToString("N")[..8]);
    }

    [LoggerMessage(EventId = 10101, EventName = "whatsapp.stub_upload", Level = LogLevel.Information, Message = "WhatsApp stub: media {fileName} of {bytes} bytes")]
    private partial void LogUpload(string fileName, int bytes);

    [LoggerMessage(EventId = 10102, EventName = "whatsapp.stub_send", Level = LogLevel.Information, Message = "WhatsApp stub: template {template}/{language} to {recipient}")]
    private partial void LogTemplate(string recipient, string template, string language);

    [LoggerMessage(EventId = 10103, EventName = "whatsapp.stub_text", Level = LogLevel.Information, Message = "WhatsApp stub: text of {length} characters to {recipient}")]
    private partial void LogText(string recipient, int length);

    [LoggerMessage(EventId = 10104, EventName = "whatsapp.stub_template_created", Level = LogLevel.Information, Message = "WhatsApp stub: template {template}/{language} submitted")]
    private partial void LogCreate(string template, string language);
}

/// <summary>The parameters of a template message (§4.3), from the registry file and the content of the delivery.</summary>
internal static class TemplateMessages
{
    public static JsonArray ComponentsOf(
        TemplateDefinition template, DeliveryContent content, string? mediaId, string? fileName, string? linkToken, DateTimeOffset? linkExpires)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(content);
        var components = new JsonArray();
        if (template.Header == "DOCUMENT")
        {
            components.Add(new JsonObject
            {
                ["type"] = "header",
                ["parameters"] = new JsonArray(new JsonObject
                {
                    ["type"] = "document",
                    ["document"] = new JsonObject { ["id"] = mediaId, ["filename"] = fileName },
                }),
            });
        }

        var values = new Dictionary<string, string?>
        {
            ["title"] = content.Title,
            ["company"] = content.Company,
            ["period"] = content.Period,
            ["expires"] = linkExpires is { } expires ? MimeBuilder.Date(expires) : null,
        };
        var body = new JsonArray();
        foreach (var variable in template.Variables)
        {
            body.Add(new JsonObject { ["type"] = "text", ["text"] = Templates.Variable(values.GetValueOrDefault(variable.Name), variable.Max) });
        }

        components.Add(new JsonObject { ["type"] = "body", ["parameters"] = body });
        var index = template.Buttons.FindIndex(button => button.Type == "URL");
        if (index >= 0 && linkToken is not null)
        {
            components.Add(new JsonObject
            {
                ["type"] = "button",
                ["sub_type"] = "url",
                ["index"] = index.ToString(CultureInfo.InvariantCulture),
                ["parameters"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = linkToken }),
            });
        }

        return components;
    }

    /// <summary>The template for submission to Meta (<c>whatsapp templates submit</c>).</summary>
    public static JsonObject SubmissionOf(TemplateDefinition template, string language)
    {
        ArgumentNullException.ThrowIfNull(template);
        var components = new JsonArray();
        if (template.Header == "DOCUMENT")
        {
            components.Add(new JsonObject { ["type"] = "HEADER", ["format"] = "DOCUMENT" });
        }
        else if (template.Header == "TEXT" && template.HeaderText?.GetValueOrDefault(language) is { } header)
        {
            components.Add(new JsonObject { ["type"] = "HEADER", ["format"] = "TEXT", ["text"] = header });
        }

        components.Add(new JsonObject { ["type"] = "BODY", ["text"] = template.Body[language] });
        components.Add(new JsonObject { ["type"] = "FOOTER", ["text"] = template.Footer[language] });
        var buttons = new JsonArray();
        foreach (var button in template.Buttons)
        {
            var item = new JsonObject { ["type"] = button.Type, ["text"] = button.Text.GetValueOrDefault(language) ?? button.Text["en"] };
            if (button.Url is { } url)
            {
                item["url"] = url;
            }

            buttons.Add(item);
        }

        components.Add(new JsonObject { ["type"] = "BUTTONS", ["buttons"] = buttons });
        return new JsonObject { ["name"] = template.Name, ["language"] = language, ["category"] = template.Category, ["components"] = components };
    }
}
