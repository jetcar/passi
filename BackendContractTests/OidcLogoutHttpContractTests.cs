using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;
using OpenIDC.Controllers;

namespace BackendContractTests;

// Real Razor, antiforgery and default Bearer authentication. Registered mode adds
// explicitly isolated Redis/PostgreSQL through the same HTTP contract fixture.
[TestFixture, NonParallelizable]
public sealed partial class OidcLogoutHttpContractTests
{
    private IHost? host;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> errors = new();
    private Uri address = null!;
    private const string Path = "/openidc/connect/logout";

    [OneTimeSetUp]
    public async Task Start()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PASSI_CONTRACT_OIDC_CONFIG")))
            Assert.Ignore("Explicit synthetic OIDC runner required.");
        SetupLogoutAuthentication();
        await SetupLogoutStores();
        var target = Environment.GetEnvironmentVariable("PASSI_CONTRACT_HTTP_BASE_URL");
        if (!string.IsNullOrEmpty(target)) { address = PublicHttpContractTests.ValidateBaseUrl(target); return; }
        host = new HostBuilder().ConfigureWebHost(web => web.UseKestrel().UseUrls("http://127.0.0.1:0")
            .UseSetting(WebHostDefaults.ApplicationKey, typeof(AuthorizationController).Assembly.FullName)
            .ConfigureServices(services =>
            {
                services.AddAntiforgery();
                services.AddControllersWithViews(options => options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute()))
                    .AddApplicationPart(typeof(AuthorizationController).Assembly)
                    .ConfigureApplicationPartManager(parts => parts.FeatureProviders.Add(new OnlyAuthorization()))
                    .AddControllersAsServices();
                services.AddScoped(_ => new AuthorizationController(logoutClientStore!, null!, null!, null!, null!));
                services.AddAuthentication("Bearer").AddJwtBearer("Bearer", ConfigureLogoutBearer);
                services.AddAuthorization();
            }).Configure(app => app.Map("/openidc", branch =>
            {
                branch.Use(async (context, next) =>
                {
                    try { await next(context); }
                    catch (Exception error) { errors.Enqueue(error.ToString()); throw; }
                });
                branch.UseRouting(); branch.UseAuthentication(); branch.UseAuthorization();
                branch.UseEndpoints(endpoints => endpoints.MapControllers());
            }))).Build();
        await host.StartAsync();
        address = new Uri(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    }

    [OneTimeTearDown]
    public async Task Stop() { if (host != null) { await host.StopAsync(); host.Dispose(); } logoutRedis?.Dispose(); logoutServices?.Dispose(); logoutSigningKey?.Dispose(); }

    private HttpClient Browser() => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };

    private sealed class OnlyAuthorization : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        { foreach (var c in feature.Controllers.Where(c => c != typeof(AuthorizationController).GetTypeInfo()).ToArray()) feature.Controllers.Remove(c); }
    }

    private async Task<(string Action, List<KeyValuePair<string, string>> Fields)> Form(HttpClient browser, string query = "")
    {
        using var response = await browser.GetAsync(Path + query);
        var html = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), html + string.Join("\n", errors));
        Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("text/html"));
        Assert.That(html, Does.Contain("Log out"));
        var action = Regex.Match(html, "<form[^>]*action=\"([^\"]+)\"", RegexOptions.IgnoreCase);
        Assert.That(action.Success, Is.True, html);
        var fields = new List<KeyValuePair<string, string>>();
        foreach (Match input in Regex.Matches(html, "<input[^>]*>", RegexOptions.IgnoreCase))
        {
            var name = Regex.Match(input.Value, "name=\"([^\"]+)\"");
            var value = Regex.Match(input.Value, "value=\"([^\"]*)\"");
            if (name.Success && value.Success) fields.Add(new(WebUtility.HtmlDecode(name.Groups[1].Value), WebUtility.HtmlDecode(value.Groups[1].Value)));
        }
        Assert.That(fields.Count(x => x.Key == "__RequestVerificationToken"), Is.EqualTo(1));
        return (WebUtility.HtmlDecode(action.Groups[1].Value), fields);
    }

    [TestCase(null, "/")]
    [TestCase("/", "/")]
    [TestCase("/goodbye", "/goodbye")]
    [TestCase("/goodbye?x=1&y=2", "/goodbye?x=1&y=2")]
    [TestCase("https://evil.example/", "/")]
    [TestCase("//evil.example/", "/")]
    [TestCase("/\\evil.example/", "/")]
    [TestCase("relative", "/")]
    [TestCase("/\t/evil.example/", "/")]
    [Category("OidcLogoutHttp")]
    public async Task ConfirmationFormPreservesSafeRedirect(string? redirect, string expected)
    {
        using var browser = Browser();
        var form = await Form(browser, redirect == null ? "" : "?post_logout_redirect_uri=" + Uri.EscapeDataString(redirect));
        using var response = await browser.PostAsync(form.Action, new FormUrlEncodedContent(form.Fields));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Redirect), string.Join("\n", errors));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo(expected));
    }

    [Test]
    [Category("OidcLogoutHttp")]
    public async Task QueryCannotDuplicateGeneratedAntiforgeryToken()
    {
        using var browser = Browser();
        var form = await Form(browser, "?__RequestVerificationToken=attacker&unrelated=ignored");
        Assert.That(form.Fields.Any(x => x.Key == "unrelated"), Is.False);
        using var response = await browser.PostAsync(form.Action, new FormUrlEncodedContent(form.Fields));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo("/"));
    }

    [TestCase("missing")][TestCase("tampered")][TestCase("other-browser")]
    [TestCase("forged")][TestCase("mismatched-cookie")]
    [Category("OidcLogoutHttp")]
    public async Task InvalidAntiforgeryIsRejected(string variant)
    {
        using var browser = Browser();
        using var other = Browser();
        var form = await Form(browser);
        var fields = form.Fields.Where(x => x.Key != "__RequestVerificationToken").ToList();
        if (variant == "tampered") fields.Add(new("__RequestVerificationToken", "invalid"));
        if (variant == "forged") fields.Add(new("__RequestVerificationToken", new string('A', 43)));
        if (variant == "mismatched-cookie") await Form(other);
        var foreign = variant is "other-browser" or "mismatched-cookie";
        if (foreign) fields = form.Fields;
        using var response = await (foreign ? other : browser).PostAsync(form.Action, new FormUrlEncodedContent(fields));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Headers.Location, Is.Null);
    }

    [TestCase("PUT")][TestCase("DELETE")][TestCase("PATCH")]
    [Category("OidcLogoutHttp")]
    public async Task UnsupportedMethodsAreRejected(string method)
    {
        using var browser = Browser();
        using var request = new HttpRequestMessage(new HttpMethod(method), Path);
        using var response = await browser.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
    }

    [TestCase("absent", "/query")]
    [TestCase("empty", "/")]
    [TestCase("local", "/form")]
    [TestCase("external", "/")]
    [Category("OidcLogoutHttp")]
    public async Task FormOverridesQueryPerParameter(string variant, string expected)
    {
        using var browser = Browser();
        var form = await Form(browser);
        if (variant != "absent") form.Fields.Add(new("post_logout_redirect_uri",
            variant == "empty" ? "" : variant == "local" ? "/form" : "https://evil.example/"));
        using var response = await browser.PostAsync(form.Action + "?post_logout_redirect_uri=%2Fquery", new FormUrlEncodedContent(form.Fields));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo(expected));
    }

    [Test]
    [Category("OidcLogoutHttp")]
    public async Task EarlierFormRemainsValidAfterAnotherPageAndRepeatedSubmission()
    {
        using var browser = Browser();
        var first = await Form(browser, "?post_logout_redirect_uri=%2Ffirst");
        await Form(browser, "?post_logout_redirect_uri=%2Fsecond");
        for (var index = 0; index < 2; index++)
        {
            using var response = await browser.PostAsync(first.Action, new FormUrlEncodedContent(first.Fields));
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
            Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo("/first"));
        }
    }

    [Test]
    [Category("OidcLogoutHttp")]
    public async Task ConfirmationValuesCannotInjectMarkup()
    {
        using var browser = Browser();
        const string injected = "\"><script>alert(1)</script><input name=\"injected\" value=\"yes";
        var query = "?post_logout_redirect_uri=" + Uri.EscapeDataString(injected);
        using var page = await browser.GetAsync(Path + query);
        var html = await page.Content.ReadAsStringAsync();
        Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(html, Does.Not.Contain("<script>"));
        var form = await Form(browser, query);
        Assert.That(form.Fields.Single(x => x.Key == "post_logout_redirect_uri").Value, Is.EqualTo(injected));
        Assert.That(form.Fields.Any(x => x.Key == "injected"), Is.False);
        using var response = await browser.PostAsync(form.Action, new FormUrlEncodedContent(form.Fields));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo("/"));
    }

    [TestCase("urlencoded", 1024, true, false)]
    [TestCase("urlencoded", 1024, true, true)]
    [TestCase("urlencoded", 1025, false, false)]
    [TestCase("urlencoded", 1025, false, true)]
    [TestCase("multipart", 1024, true, false)]
    [TestCase("multipart", 1024, true, true)]
    [TestCase("multipart", 1025, false, false)]
    [TestCase("multipart", 1025, false, true)]
    [TestCase("files", 1024, true, false)]
    [TestCase("files", 1024, true, true)]
    [TestCase("files", 1025, false, false)]
    [TestCase("files", 1025, false, true)]
    [Category("OidcLogoutHttp")]
    public async Task FormValueCountLimit(string kind, int count, bool accepted, bool headerToken)
    {
        using var browser = Browser();
        var form = await Form(browser);
        var token = form.Fields.Single(x => x.Key == "__RequestVerificationToken");
        var fields = new List<KeyValuePair<string, string>> { token };
        // Repeated keys count as separate values, not just distinct dictionary keys.
        for (var index = 1; index < count; index++) fields.Add(new("padding", "x"));
        using HttpContent body = kind != "urlencoded" ? new MultipartFormDataContent() : new FormUrlEncodedContent(fields);
        if (body is MultipartFormDataContent parts)
            foreach (var field in fields)
                if (kind == "files" && field.Key == "padding") parts.Add(new StringContent(field.Value), field.Key, "padding.txt");
                else parts.Add(new StringContent(field.Value), field.Key);
        if (headerToken) browser.DefaultRequestHeaders.Add("RequestVerificationToken", form.Fields.Single(x => x.Key == "__RequestVerificationToken").Value);
        using var response = await browser.PostAsync(form.Action, body);
        Assert.That(response.StatusCode, Is.EqualTo(accepted ? HttpStatusCode.Redirect : HttpStatusCode.BadRequest), string.Join("\n", errors));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo(accepted ? "/" : null));
    }

    [TestCase(128, true, false)]
    [TestCase(128, true, true)]
    [TestCase(129, false, false)]
    [TestCase(129, false, true)]
    [Category("OidcLogoutHttp")]
    public async Task MultipartBoundaryLengthLimit(int length, bool accepted, bool headerToken)
    {
        using var browser = Browser();
        var form = await Form(browser);
        var token = form.Fields.Single(x => x.Key == "__RequestVerificationToken").Value;
        var boundary = new string('b', length);
        var wire = "--" + boundary + "\r\nContent-Disposition: form-data; name=\"__RequestVerificationToken\"\r\n\r\n" + token + "\r\n--" + boundary + "--\r\n";
        using var body = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(wire));
        body.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=\"" + boundary + "\"");
        if (headerToken) browser.DefaultRequestHeaders.Add("RequestVerificationToken", form.Fields.Single(x => x.Key == "__RequestVerificationToken").Value);
        using var response = await browser.PostAsync(form.Action, body);
        Assert.That(response.StatusCode, Is.EqualTo(accepted ? HttpStatusCode.Redirect : HttpStatusCode.BadRequest), string.Join("\n", errors));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo(accepted ? "/" : null));
    }

    [TestCase("missing-boundary", false)]
    [TestCase("missing-boundary", true)]
    [TestCase("wrong-boundary", false)]
    [TestCase("wrong-boundary", true)]
    [TestCase("truncated", false)]
    [TestCase("truncated", true)]
    [TestCase("missing-disposition", false)]
    [TestCase("missing-disposition", true)]
    [TestCase("invalid-disposition", false)]
    [TestCase("invalid-disposition", true)]
    [TestCase("invalid-header", false)]
    [TestCase("invalid-header", true)]
    [Category("OidcLogoutHttp")]
    public async Task MalformedMultipartIsRejected(string variant, bool headerToken)
    {
        using var browser = Browser();
        var form = await Form(browser);
        var token = form.Fields.Single(x => x.Key == "__RequestVerificationToken").Value;
        const string boundary = "passi-malformed-boundary";
        var disposition = variant switch
        {
            "missing-disposition" => "",
            "invalid-disposition" => "Content-Disposition: attachment; name=\"__RequestVerificationToken\"\r\n",
            "invalid-header" => "not-a-header\r\n",
            _ => "Content-Disposition: form-data; name=\"__RequestVerificationToken\"\r\n"
        };
        var wire = "--" + boundary + "\r\n" + disposition + "\r\n" + token + "\r\n" +
            (variant == "truncated" ? "" : "--" + boundary + "--\r\n");
        using var body = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(wire));
        body.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data" +
            (variant == "missing-boundary" ? "" : "; boundary=" + (variant == "wrong-boundary" ? "other-boundary" : boundary)));
        if (headerToken) browser.DefaultRequestHeaders.Add("RequestVerificationToken", form.Fields.Single(x => x.Key == "__RequestVerificationToken").Value);
        using var response = await browser.PostAsync(form.Action, body);
        var ignoredAttachment = variant == "invalid-disposition" && headerToken;
        Assert.That(response.StatusCode, Is.EqualTo(ignoredAttachment ? HttpStatusCode.Redirect : HttpStatusCode.BadRequest), string.Join("\n", errors));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo(ignoredAttachment ? "/" : null));
        // A malformed request must not poison the browser's subsequent valid form.
        using var valid = await browser.PostAsync(form.Action, new FormUrlEncodedContent(form.Fields));
        Assert.That(valid.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        Assert.That(valid.Headers.Location?.OriginalString, Is.EqualTo("/"));
    }

    [TestCase("NAME", "", false, "/part")]
    [TestCase("NaMe", "", false, "/part")]
    [TestCase("name", "; filename=\"\"", false, "/part")]
    [TestCase("name", "; filename=\"\"", true, "/query")]
    [TestCase("name", "; filename=\"a\\\"b.txt\"", false, "/query")]
    [TestCase("name", "; filename=\"a;b.txt\"", false, "/query")]
    [TestCase("name", "; FILENAME=\"redirect.txt\"", false, "/query")]
    [TestCase("name", "; filename*=UTF-8''redirect.txt", false, "/query")]
    [TestCase("name", "; FILENAME*=UTF-8''redirect.txt", false, "/query")]
    [TestCase("NAME", "", true, "/query")]
    [TestCase("name", "; FILENAME=\"token.txt\"", true, null)]
    [TestCase("name", "; filename*=UTF-8''token.txt", true, null)]
    [Category("OidcLogoutHttp")]
    public async Task MultipartDispositionParameters(string nameKey, string suffix, bool tokenPart, string? expected)
    {
        using var browser = Browser();
        var form = await Form(browser);
        var token = form.Fields.Single(x => x.Key == "__RequestVerificationToken").Value;
        using var body = new MultipartFormDataContent("passi-disposition-boundary");
        if (!tokenPart) body.Add(new StringContent(token), "__RequestVerificationToken");
        var part = new StringContent(tokenPart ? token : "/part");
        part.Headers.TryAddWithoutValidation("Content-Disposition", "form-data; " + nameKey + "=\"" +
            (tokenPart ? "__RequestVerificationToken" : "post_logout_redirect_uri") + "\"" + suffix);
        body.Add(part);
        using var response = await browser.PostAsync(form.Action + "?post_logout_redirect_uri=%2Fquery", body);
        Assert.That(response.StatusCode, Is.EqualTo(expected == null ? HttpStatusCode.BadRequest : HttpStatusCode.Redirect));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo(expected));
    }

    [TestCase("valid", "missing", "local", false, "/form")]
    [TestCase("valid", "missing", "absent", false, "/query")]
    [TestCase("valid", "missing", "empty", false, "/")]
    [TestCase("valid", "missing", "duplicate", false, "/one,/two")]
    [TestCase("valid", "missing", "file", false, "/query")]
    [TestCase("valid", "missing", "local", true, "/form")]
    [TestCase("missing", "valid", "local", false, "/form")]
    [TestCase("invalid", "valid", "local", false, "/form")]
    [TestCase("valid", "invalid", "local", false, null)]
    [TestCase("missing", "missing", "local", false, null)]
    [TestCase("duplicate", "missing", "local", false, null)]
    [TestCase("file", "missing", "local", false, null)]
    [Category("OidcLogoutHttp")]
    public async Task MultipartConfirmation(string tokenKind, string headerKind, string redirectKind, bool unquotedBoundary, string? expected)
    {
        using var browser = Browser();
        var form = await Form(browser);
        var token = form.Fields.Single(x => x.Key == "__RequestVerificationToken").Value;
        using var body = new MultipartFormDataContent("passi-contract-boundary");
        if (unquotedBoundary) body.Headers.ContentType!.Parameters.Single(x => x.Name == "boundary").Value = "passi-contract-boundary";
        if (tokenKind == "file") body.Add(new StringContent(token), "__RequestVerificationToken", "token.txt");
        else if (tokenKind != "missing")
        {
            body.Add(new StringContent(tokenKind == "invalid" ? "invalid" : token), "__RequestVerificationToken");
            if (tokenKind == "duplicate") body.Add(new StringContent(token), "__RequestVerificationToken");
        }
        if (redirectKind == "file") body.Add(new StringContent("/file"), "post_logout_redirect_uri", "redirect.txt");
        else if (redirectKind != "absent")
        {
            body.Add(new StringContent(redirectKind == "empty" ? "" : redirectKind == "duplicate" ? "/one" : "/form"), "post_logout_redirect_uri");
            if (redirectKind == "duplicate") body.Add(new StringContent("/two"), "post_logout_redirect_uri");
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, form.Action + "?post_logout_redirect_uri=%2Fquery") { Content = body };
        if (headerKind != "missing") request.Headers.TryAddWithoutValidation("RequestVerificationToken", headerKind == "valid" ? token : "invalid");
        using var response = await browser.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(expected == null ? HttpStatusCode.BadRequest : HttpStatusCode.Redirect));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo(expected));
    }

    [TestCase("form", "valid", "valid", true)]
    [TestCase("form", "valid", "invalid", true)]
    [TestCase("form", "invalid", "valid", false)]
    // An explicitly empty header overrides a valid form token in real ASP.NET.
    [TestCase("form", "empty", "valid", false)]
    [TestCase("form", "missing", "valid", true)]
    [TestCase("form", "valid", "missing", true)]
    [TestCase("form", "duplicate", "valid", false)]
    [TestCase("form", "foreign", "valid", false)]
    [TestCase("json", "valid", "missing", true)]
    [TestCase("text", "valid", "missing", true)]
    [TestCase("none", "valid", "missing", true)]
    [TestCase("json", "invalid", "missing", false)]
    [TestCase("json", "missing", "missing", false)]
    [Category("OidcLogoutHttp")]
    public async Task AntiforgeryHeaderPrecedence(string bodyKind, string headerKind, string formKind, bool accepted)
    {
        using var browser = Browser();
        using var other = Browser();
        var form = await Form(browser);
        var token = form.Fields.Single(x => x.Key == "__RequestVerificationToken").Value;
        var headerToken = headerKind switch { "invalid" => "invalid", "empty" => "", _ => token };
        if (headerKind == "foreign")
        {
            var otherForm = await Form(other);
            headerToken = otherForm.Fields.Single(x => x.Key == "__RequestVerificationToken").Value;
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, form.Action + "?post_logout_redirect_uri=%2Fquery");
        if (headerKind == "duplicate") request.Headers.TryAddWithoutValidation("requestverificationtoken", new[] { token, token });
        else if (headerKind != "missing") request.Headers.TryAddWithoutValidation("requestverificationtoken", headerToken);
        if (bodyKind == "form")
        {
            var fields = new List<KeyValuePair<string, string>> { new("post_logout_redirect_uri", "/form") };
            if (formKind != "missing") fields.Add(new("__RequestVerificationToken", formKind == "valid" ? token : "invalid"));
            request.Content = new FormUrlEncodedContent(fields);
        }
        else if (bodyKind != "none")
            request.Content = new StringContent("{\"post_logout_redirect_uri\":\"/body-must-be-ignored\"}", System.Text.Encoding.UTF8,
                bodyKind == "json" ? "application/json" : "text/plain");
        using var response = await browser.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(accepted ? HttpStatusCode.Redirect : HttpStatusCode.BadRequest), string.Join("\n", errors));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo(accepted ? bodyKind == "form" ? "/form" : "/query" : null));
    }
}




