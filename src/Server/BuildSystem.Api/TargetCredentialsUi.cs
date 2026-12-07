using System.Reflection;
using System.Text.Encodings.Web;

internal static class TargetCredentialsUi
{
    private sealed class ImportTarget
    {
        public string Name { get; set; } = "";
        public Guid CanonicalClusterId { get; set; }
        public Guid CanonicalSqlServerId { get; set; }
        public Guid EndpointMappingId { get; set; }
    }

    public static void MapTargetCredentialsUi(this WebApplication app)
    {
        var targets = app.Configuration.GetSection("TargetCredentials:ImportTargets").Get<ImportTarget[]>() ?? [];
        if (targets.Length > 128 || targets.Any(t => t is null || string.IsNullOrWhiteSpace(t.Name) ||
            t.Name.Length > 160 || t.Name.Any(char.IsControl) || t.CanonicalClusterId == Guid.Empty ||
            t.CanonicalSqlServerId == Guid.Empty || t.EndpointMappingId == Guid.Empty) ||
            targets.Select(t => t.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != targets.Length ||
            targets.Select(t => t.EndpointMappingId).Distinct().Count() != targets.Length)
            throw new InvalidOperationException("Invalid target credential import catalog.");
        var choices = string.Concat(targets.Select(t =>
            $"<option value=\"{t.EndpointMappingId:D}\" data-cluster=\"{t.CanonicalClusterId:D}\" data-sql=\"{t.CanonicalSqlServerId:D}\">{HtmlEncoder.Default.Encode(t.Name.Trim())}</option>"));
        Map("/admin/target-credentials", "index.html", "text/html; charset=utf-8");
        Map("/admin/target-credentials/app.js", "app.js", "text/javascript; charset=utf-8");
        Map("/admin/target-credentials/styles.css", "styles.css", "text/css; charset=utf-8");

        void Map(string route, string file, string contentType)
        {
            app.MapGet(route, (HttpContext context) =>
            {
                context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'; object-src 'none'";
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
                context.Response.Headers["X-Frame-Options"] = "DENY";
                context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=(), browsing-topics=()";
                context.Response.Headers.CacheControl = "no-store";
                var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("BuildSystem.Api.wwwroot.target-credentials." + file)
                    ?? throw new InvalidOperationException("Embedded target credentials UI is missing.");
                if (file != "index.html") return Results.Stream(stream, contentType);
                using var reader = new StreamReader(stream);
                return Results.Content(reader.ReadToEnd().Replace("<!-- IMPORT_TARGETS -->", choices, StringComparison.Ordinal), contentType);
            }).RequireAuthorization(policy => policy.RequireRole("Administrator"));
        }
    }
}
