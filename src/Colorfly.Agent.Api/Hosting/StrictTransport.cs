namespace Colorfly.Agent.Api.Hosting;

/// <summary>Tells every client to use HTTPS only (NFR-SEC-001, BR-SEC-E15-11).</summary>
internal static class StrictTransport
{
    private const string OneYear = "max-age=31536000; includeSubDomains";

    /// <summary>
    /// Outside Development, on every response. Not <c>UseHsts</c>: that one looks at the scheme of the request, and here
    /// it is always HTTP, because the proxy in front ends the TLS connection.
    /// </summary>
    public static void UseStrictTransport(this WebApplication app)
    {
        if (app.Environment.IsDevelopment())
        {
            return;
        }

        app.Use((http, next) =>
        {
            http.Response.Headers.StrictTransportSecurity = OneYear;
            return next(http);
        });
    }
}
