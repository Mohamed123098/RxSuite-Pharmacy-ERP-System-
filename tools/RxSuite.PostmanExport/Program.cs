// Writes docs/postman/RxSuite.postman_collection.json and RxSuite.postman_environment.json from the API:
//   - reflection over the controllers: routes, verbs, route/query/body/form parameters, return types;
//   - the controllers' source: which command or query each action sends (its permission), and the status
//     it answers with (201, 204, a file);
//   - the XML comments: each action's summary and each request field's meaning;
//   - src/RxSuite.Api/RxSuite.Api.http: the hand-written example bodies, used where they match.
// Usage: dotnet run --project tools/RxSuite.PostmanExport [-- <repo root>]

using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using RxSuite.Application.Abstractions;

var root = args.Length > 0 ? Path.GetFullPath(args[0]) : FindRepoRoot();
var apiAssembly = typeof(RxSuite.Api.Common.ApiControllerBase).Assembly;
var appAssembly = typeof(IDispatcher).Assembly;
var docs = new XmlDocs(AppContext.BaseDirectory);
var sources = Directory.GetFiles(Path.Combine(root, "src", "RxSuite.Api", "Controllers"), "*.cs")
    .ToDictionary(f => Path.GetFileNameWithoutExtension(f)!, File.ReadAllText);
var httpExamples = HttpFile.Read(Path.Combine(root, "src", "RxSuite.Api", "RxSuite.Api.http"));
var requestTypes = appAssembly.GetTypes().Where(t => t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequest<>)))
    .GroupBy(t => t.Name).ToDictionary(g => g.Key, g => g.First());

#region Modules (one folder per controller file, in BRD order)

var modules = new (string File, string Folder, string About)[]
{
    ("PlatformControllers", "01 · Platform, sign-up and login (8.1)", "Plans, sign-up of a new pharmacy (tenant), login, the subscription and branches, and the payment and WhatsApp webhooks."),
    ("IdentityControllers", "02 · Users and audit log (8.2)", "Staff users with a role, branches and an optional manager PIN; the read-only audit log."),
    ("InventoryControllers", "03 · Items and stock (8.4)", "The item master (box / strip / unit), POS search, the stock card, alerts, adjustments and recalls."),
    ("PurchasingControllers", "04 · Purchasing (8.5)", "Suppliers, purchase orders with approval, and goods receipts that create batches."),
    ("SalesControllers", "05 · POS, shifts and ETA (8.3, 8.9)", "Shifts and cash movements, sales with split payment, returns, and the ETA e-receipt queue."),
    ("ClinicalControllers", "06 · Prescriptions and clinical checks (8.6)", "Drug database, patients and allergies, prescribers, prescriptions with images, clinical alerts and labels. Mostly for the licensed pharmacist."),
    ("ControlledControllers", "07 · Controlled drugs register (8.7)", "The append-only register, its export, monthly summary, balance checks and corrections."),
    ("TransferControllers", "08 · Branches, transfers and HQ (8.8)", "Transfers between branches and the warehouse, branch prices, and the HQ views."),
    ("InsuranceControllers", "09 · Insurance (8.10)", "Insurers and plans, patient cards, pre-approvals, and monthly claim batches."),
    ("CustomerControllers", "10 · Customers, loyalty and messages (8.11)", "Customer profiles and consents, points, credit accounts, refill reminders, campaigns and privacy."),
    ("OnlineControllers", "11 · Online orders and delivery (8.12)", "The public shop (no login), the pharmacy's order inbox, delivery zones and the driver's runs."),
    ("HospitalControllers", "12 · Hospital pharmacy (8.13)", "Wards and beds, admissions, medication orders and verification, carts, the MAR, returns and patient charges."),
    ("ReportControllers", "13 · Reports and dashboard (8.14)", "The owner's dashboard, the report library with Excel/CSV export, and scheduled reports."),
    ("ForecastingControllers", "14 · AI forecasting and reorder (8.15)", "Demand forecasts, ABC/XYZ analysis and reorder suggestions that become purchase orders."),
    ("IntegrationControllers", "15 · Notifications and integrations (8.16)", "Alerts and preferences, providers and health, API clients and webhooks, the import wizard, Meta's WhatsApp webhook, and the public API (OAuth2).")
};

#endregion

#region Endpoints

// The OAuth2 form: client credentials from the environment (saved by "Create API client").
var oauthFields = new Dictionary<string, string>
{
    ["grant_type"] = "client_credentials", ["client_id"] = "{{clientId}}", ["client_secret"] = "{{clientSecret}}", ["scope"] = "items.read stock.read"
};

// Clearer names where the code's own summary does not make a good title (key: verb and Postman path).
var names = new Dictionary<string, string>
{
    ["POST /api/webhooks/whatsapp/:tenantId"] = "WhatsApp message from another provider (normalised)",
    ["GET /api/items/search"] = "POS search: barcode, code or name",
    ["POST /api/clinical-checks"] = "Run clinical checks (alerts panel)",
    ["GET /api/prescribers"] = "Search prescribers",
    ["GET /api/prescriptions/open"] = "Open prescriptions (refills due)",
    ["GET /api/hq/stock-matrix"] = "Stock matrix across branches",
    ["GET /api/hq/rebalancing"] = "Rebalancing suggestions",
    ["GET /api/insurance/insurers"] = "List insurers",
    ["POST /api/insurance/plans"] = "Create insurance plan",
    ["GET /api/insurance/patients/:patientId/cards"] = "List a patient's insurance cards",
    ["GET /api/insurance/cards/:cardId/eligibility"] = "Check card eligibility",
    ["POST /api/insurance/pre-approvals"] = "Request a pre-approval",
    ["GET /api/insurance/claims/batches/:batchId"] = "Get one claim batch",
    ["GET /api/insurance/claims/report"] = "Claims report per insurer",
    ["GET /api/customers/:patientId/consents"] = "List a customer's consents",
    ["GET /api/customers/:patientId/credit/statement"] = "Credit account statement",
    ["GET /api/customers/credit-balances"] = "Credit balances of all customers",
    ["GET /api/loyalty/program"] = "Get the loyalty programme",
    ["PUT /api/loyalty/program"] = "Set the loyalty programme",
    ["GET /api/public/shops/:tenantId/catalogue"] = "Shop catalogue (OTC items)",
    ["POST /api/online-orders/:orderId/advance"] = "Advance order (preparing / ready)",
    ["POST /api/online-orders/:orderId/cancel"] = "Cancel online order",
    ["GET /api/driver/deliveries"] = "My deliveries (driver)",
    ["POST /api/driver/deliveries/:orderId/delivered"] = "Mark delivered (cash and proof photo)",
    ["POST /api/driver/deliveries/:orderId/return"] = "Mark not delivered (back to the branch)",
    ["POST /api/hospital/admissions"] = "Admit a patient",
    ["GET /api/hospital/admissions/by-visit"] = "Find admission by HIS visit number",
    ["GET /api/hospital/admissions/:admissionId/bill"] = "Patient bill",
    ["GET /api/hospital/wards/:wardId/mar"] = "Medication administration record (MAR)",
    ["POST /api/hospital/doses/returns"] = "Return unused doses",
    ["GET /api/reports/:code"] = "Run a report",
    ["GET /api/notifications"] = "My notifications (the bell)",
    ["GET /api/notifications/preferences"] = "Get my notification preferences",
    ["PUT /api/notifications/preferences"] = "Set my notification preferences",
    ["GET /api/integrations/api-clients"] = "List API clients",
    ["GET /api/integrations/webhooks"] = "List webhooks",
    ["GET /api/integrations/webhooks/deliveries"] = "List webhook deliveries",
    ["POST /api/integrations/webhooks/deliveries/:id/retry"] = "Retry a webhook delivery",
    ["GET /api/imports/templates/:kind"] = "Download an import template",
    ["GET /api/imports"] = "List import jobs",
    ["POST /api/public/oauth/token"] = "OAuth2: get a token",
    ["GET /api/webhooks/meta/whatsapp"] = "Meta verifies the webhook address",
    ["POST /api/webhooks/meta/whatsapp"] = "Meta webhook: statuses and customers' messages"
};

var controllers = apiAssembly.GetTypes()
    .Where(t => t is { IsAbstract: false, IsClass: true } && typeof(ControllerBase).IsAssignableFrom(t))
    .ToList();
var folders = new JsonArray();
var count = 0;

foreach (var (file, folderName, about) in modules)
{
    if (!sources.TryGetValue(file, out var source)) continue;
    var inFile = controllers.Where(c => Regex.IsMatch(source, $@"\bclass\s+{c.Name}\b"))
        .OrderBy(c => source.IndexOf("class " + c.Name, StringComparison.Ordinal)).ToList();
    var subFolders = new JsonArray();
    foreach (var controller in inFile)
    {
        var classRoute = controller.GetCustomAttribute<RouteAttribute>()?.Template ?? string.Empty;
        var classAnonymous = controller.GetCustomAttribute<AllowAnonymousAttribute>() is not null;
        var classStart = source.IndexOf("class " + controller.Name, StringComparison.Ordinal);
        var requests = new JsonArray();

        var actions = controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Select(m => (Method: m, Verb: m.GetCustomAttributes().OfType<HttpMethodAttribute>().FirstOrDefault()))
            .Where(x => x.Verb is not null)
            .Select(x => (x.Method, x.Verb, Pos: Regex.Match(source[classStart..], $@"\b{x.Method.Name}\s*\(").Index))
            .OrderBy(x => x.Pos);

        foreach (var (method, verb, _) in actions)
        {
            var template = Combine(classRoute, verb!.Template);
            var segment = ActionSource(source[classStart..], method.Name);
            requests.Add(BuildRequest(controller, method, verb.HttpMethods.First(), template,
                classAnonymous || method.GetCustomAttribute<AllowAnonymousAttribute>() is not null, segment));
            count++;
        }
        if (requests.Count == 0) continue;
        var controllerSummary = docs.Summary("T:" + controller.FullName);
        subFolders.Add(new JsonObject
        {
            ["name"] = Humanize(controller.Name.Replace("Controller", string.Empty)),
            ["description"] = controllerSummary,
            ["item"] = requests
        });
    }
    if (subFolders.Count == 0) continue;
    folders.Add(new JsonObject
    {
        ["name"] = folderName,
        ["description"] = about,
        ["item"] = subFolders.Count == 1 ? subFolders[0]!["item"]!.DeepClone() : subFolders
    });
}

JsonObject BuildRequest(Type controller, MethodInfo method, string httpMethod, string template, bool anonymous, string segment)
{
    var publicApi = template.StartsWith("api/public/v1", StringComparison.OrdinalIgnoreCase);
    var sent = SentRequests(method, segment);
    var permissions = sent.SelectMany(t => t.GetCustomAttributes().Where(a => a.GetType().Name == "RequiresPermissionAttribute"))
        .Select(a => (string)a.GetType().GetProperty("Permission")!.GetValue(a)!).Distinct().ToList();

    // Path
    var path = new List<string>();
    var pathVariables = new JsonArray();
    var example = httpExamples.FirstOrDefault(e => e.Method == httpMethod && e.Matches(template) && (e.Body.Length > 0 || httpMethod == "GET"))
                  ?? httpExamples.FirstOrDefault(e => e.Method == httpMethod && e.Matches(template));
    var segments = template.Split('/', StringSplitOptions.RemoveEmptyEntries);
    for (var i = 0; i < segments.Length; i++)
    {
        var s = segments[i];
        var m = Regex.Match(s, @"^\{(\w+)(?::\w+)?\??\}$");
        if (!m.Success) { path.Add(s); continue; }
        var name = m.Groups[1].Value;
        path.Add(":" + name);
        var p = method.GetParameters().FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        var value = example?.Segments.ElementAtOrDefault(i) is { } v && !v.StartsWith('{') ? v : SampleText(p?.ParameterType ?? typeof(int), name);
        pathVariables.Add(new JsonObject { ["key"] = name, ["value"] = value, ["description"] = Describe(p?.ParameterType ?? typeof(int)) + Doc(method, name) });
    }

    // Query, body, form
    var query = new JsonArray();
    JsonObject? body = null;
    var bodyFields = string.Empty;
    var formData = new JsonArray();
    foreach (var p in method.GetParameters())
    {
        var t = p.ParameterType;
        if (t == typeof(CancellationToken) || segments.Any(s => Regex.IsMatch(s, $@"^\{{{p.Name}(:\w+)?\??\}}$", RegexOptions.IgnoreCase))) continue;
        var fromQuery = p.GetCustomAttribute<FromQueryAttribute>();
        var fromForm = p.GetCustomAttribute<FromFormAttribute>();
        var fromBody = p.GetCustomAttribute<FromBodyAttribute>();

        if (t == typeof(IFormFile))
        {
            formData.Add(new JsonObject { ["key"] = p.Name, ["type"] = "file", ["src"] = new JsonArray(), ["description"] = "The file to upload." + Doc(method, p.Name!) });
        }
        else if (fromForm is not null)
        {
            var key = fromForm.Name ?? p.Name!;
            var value = oauthFields.GetValueOrDefault(key) ?? SampleText(t, p.Name!);
            formData.Add(new JsonObject { ["key"] = key, ["value"] = value, ["type"] = "text", ["description"] = Describe(t) + Doc(method, p.Name!) });
        }
        else if (fromBody is not null || (fromQuery is null && IsComplex(t)))
        {
            var raw = example is { Body.Length: > 0 } && example.Body.TrimStart().StartsWith('{') ? example.Body : Json(Sample(t, p.Name!, 0, new HashSet<Type>(), forRequest: true));
            body = new JsonObject { ["mode"] = "raw", ["raw"] = raw, ["options"] = new JsonObject { ["raw"] = new JsonObject { ["language"] = "json" } } };
            bodyFields = FieldTable(t);
        }
        else
        {
            var key = fromQuery?.Name ?? p.Name!;
            var optional = p.HasDefaultValue || Nullable.GetUnderlyingType(t) is not null || !t.IsValueType;
            var given = example?.Query.GetValueOrDefault(key.ToLowerInvariant());
            var value = given ?? (p.HasDefaultValue && p.DefaultValue is not null ? Text(p.DefaultValue) : SampleText(t, key));
            query.Add(new JsonObject
            {
                ["key"] = key, ["value"] = value, ["disabled"] = optional && given is null,
                ["description"] = (optional ? "Optional. " : "Required. ") + Describe(t) + Doc(method, p.Name!)
            });
        }
    }
    if (formData.Count > 0)
        body = new JsonObject { ["mode"] = template.EndsWith("oauth/token") ? "urlencoded" : "formdata", [template.EndsWith("oauth/token") ? "urlencoded" : "formdata"] = formData };

    // What it answers
    var returns = ReturnType(method);
    var status = segment.Contains("SendCreated") ? 201 : segment.Contains("SendNoContent") ? 204 : 200;
    var isFile = segment.Contains("File(") || segment.Contains("SendFile(");
    var responseBody = isFile || status == 204 || returns is null ? null : Json(Sample(returns, "result", 0, new HashSet<Type>(), forRequest: false));
    // Two answers that are not a C# return type: the login's bearer token and the OAuth2 token.
    if (template == "api/auth/login")
        responseBody = Json(new JsonObject { ["tokenType"] = "Bearer", ["accessToken"] = "CfDJ8…", ["expiresIn"] = 28800, ["refreshToken"] = "CfDJ8…" });
    if (template.EndsWith("oauth/token"))
        responseBody = Json(new JsonObject { ["access_token"] = "CfDJ8…", ["token_type"] = "Bearer", ["expires_in"] = 3600, ["scope"] = "items.read stock.read" });

    // Description
    var summary = docs.Summary(Member(method));
    var sentSummary = sent.Select(t => docs.Summary("T:" + t.FullName)).FirstOrDefault(s => s.Length > 0) ?? string.Empty;
    var description = new StringBuilder();
    if (summary.Length > 0) description.AppendLine(summary).AppendLine();
    if (sentSummary.Length > 0 && sentSummary != summary) description.AppendLine(sentSummary).AppendLine();
    description.AppendLine(publicApi
        ? "**Auth:** public API token (`{{apiToken}}`), from *OAuth2: get a token*. Scope: `" + string.Join("`, `", permissions.Select(p => p.Replace("api.", string.Empty))) + "`."
        : anonymous
            ? "**Auth:** none (public)." + (controller.Name == "WebhooksController" ? " Send the shared secret in the `X-Webhook-Secret` header." : string.Empty)
            : permissions.Count > 0 ? "**Permission:** `" + string.Join("`, `", permissions) + "`" : "**Permission:** any logged-in user");
    description.AppendLine().Append("**Answers:** ").AppendLine(isFile
        ? "200 with a file (Excel, CSV or an image); read the `Content-Disposition` header for its name."
        : status switch
        {
            201 => "201 Created with " + (returns is null ? "the new record." : $"`{Describe(returns)}`" + (returns.IsPrimitive || returns == typeof(long) ? " (the new Id)." : ".")),
            204 => "204 No Content.",
            _ => returns is null ? "200." : $"200 with `{Describe(returns)}`."
        });
    if (sent.Count > 0) description.AppendLine().AppendLine($"*Use case:* `{string.Join("`, `", sent.Select(t => t.Name))}`");
    if (bodyFields.Length > 0) description.AppendLine().AppendLine("**Body fields**").AppendLine().Append(bodyFields);

    // Request
    var url = new JsonObject
    {
        ["raw"] = "{{host}}/" + string.Join('/', path) + (query.Count > 0 ? "?" + string.Join('&', query.Where(q => !(bool)q!["disabled"]!).Select(q => $"{q!["key"]}={q["value"]}")) : string.Empty),
        ["host"] = new JsonArray("{{host}}"),
        ["path"] = new JsonArray(path.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray())
    };
    if (query.Count > 0) url["query"] = query;
    if (pathVariables.Count > 0) url["variable"] = pathVariables;

    var headers = new JsonArray();
    if (body?["mode"]?.GetValue<string>() == "raw") headers.Add(new JsonObject { ["key"] = "Content-Type", ["value"] = "application/json" });
    if (controller.Name == "WebhooksController") headers.Add(new JsonObject { ["key"] = "X-Webhook-Secret", ["value"] = "{{webhookSecret}}" });
    if (controller.Name == "MetaWhatsAppWebhookController" && httpMethod == "POST")
        headers.Add(new JsonObject { ["key"] = "X-Hub-Signature-256", ["value"] = "sha256=<HMAC of the body with the Meta app secret>" });

    var request = new JsonObject { ["method"] = httpMethod, ["header"] = headers, ["url"] = url, ["description"] = description.ToString().Trim() };
    if (body is not null) request["body"] = body;
    if (publicApi) request["auth"] = Bearer("{{apiToken}}");
    else if (anonymous) request["auth"] = new JsonObject { ["type"] = "noauth" };

    var item = new JsonObject
    {
        ["name"] = names.GetValueOrDefault($"{httpMethod} /{string.Join('/', path)}") ?? Title(summary, method.Name, controller.Name.Replace("Controller", string.Empty), httpMethod),
        ["request"] = request,
        ["response"] = new JsonArray(Response(request, status, isFile, responseBody))
    };

    // Scripts that keep the tokens for the next calls
    if (template == "api/auth/login")
        item["event"] = Script("const body = pm.response.json();", "if (body.accessToken) {", "    pm.environment.set(\"token\", body.accessToken);",
            "    pm.collectionVariables.set(\"token\", body.accessToken);", "}");
    if (template == "api/integrations/api-clients" && httpMethod == "POST")
        item["event"] = Script("const body = pm.response.json();", "if (body.clientId) {", "    pm.environment.set(\"clientId\", body.clientId);",
            "    pm.environment.set(\"clientSecret\", body.clientSecret);", "}");
    if (template.EndsWith("oauth/token"))
        item["event"] = Script("const body = pm.response.json();", "if (body.access_token) {", "    pm.environment.set(\"apiToken\", body.access_token);",
            "    pm.collectionVariables.set(\"apiToken\", body.access_token);", "}");
    return item;
}

static JsonObject Response(JsonObject request, int status, bool isFile, string? body) => new()
{
    ["name"] = status switch { 201 => "201 Created", 204 => "204 No Content", _ => isFile ? "200 File" : "200 OK" },
    ["originalRequest"] = request.DeepClone(),
    ["status"] = status switch { 201 => "Created", 204 => "No Content", _ => "OK" },
    ["code"] = status,
    ["_postman_previewlanguage"] = body is null ? "text" : "json",
    ["header"] = new JsonArray(new JsonObject { ["key"] = "Content-Type", ["value"] = isFile ? "application/octet-stream" : "application/json" }),
    ["body"] = body ?? string.Empty
};

static JsonObject Bearer(string token) => new()
{
    ["type"] = "bearer",
    ["bearer"] = new JsonArray(new JsonObject { ["key"] = "token", ["value"] = token, ["type"] = "string" })
};

static JsonArray Script(params string[] lines) => new(new JsonObject
{
    ["listen"] = "test",
    ["script"] = new JsonObject { ["type"] = "text/javascript", ["exec"] = new JsonArray(lines.Select(l => (JsonNode)JsonValue.Create(l)!).ToArray()) }
});

#endregion

#region Which use case an action sends

List<Type> SentRequests(MethodInfo method, string segment)
{
    var found = new List<Type>();
    foreach (var p in method.GetParameters())
        if (requestTypes.TryGetValue(p.ParameterType.Name, out var t)) found.Add(t);
    foreach (Match m in Regex.Matches(segment, @"new\s+(?:[\w.]+\.)?(\w+)\s*\("))
        if (requestTypes.TryGetValue(m.Groups[1].Value, out var t) && !found.Contains(t)) found.Add(t);
    return found;
}

static string ActionSource(string classSource, string methodName)
{
    var start = Regex.Match(classSource, $@"\b{methodName}\s*\(");
    if (!start.Success) return string.Empty;
    var rest = classSource[start.Index..];
    var end = Regex.Match(rest[1..], @"\n\s*(\[Http|\[Route|#region|#endregion|public\s+(sealed\s+)?(class|record))");
    return end.Success ? rest[..(end.Index + 1)] : rest;
}

#endregion

#region Samples and descriptions of types

static Type? ReturnType(MethodInfo m)
{
    var t = m.ReturnType;
    if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Task<>)) t = t.GetGenericArguments()[0];
    if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(ActionResult<>)) return t.GetGenericArguments()[0];
    return null;
}

static bool IsComplex(Type t)
{
    t = Nullable.GetUnderlyingType(t) ?? t;
    return !(t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || t == typeof(DateTime) || t == typeof(DateOnly)
             || t == typeof(TimeOnly) || t == typeof(Guid) || t == typeof(DateTimeOffset));
}

static Type? ElementType(Type t)
{
    if (t == typeof(string)) return null;
    if (t.IsArray) return t.GetElementType();
    var e = t.GetInterfaces().Append(t).FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
    return e?.GetGenericArguments()[0];
}

static JsonNode? Sample(Type t, string name, int depth, HashSet<Type> seen, bool forRequest)
{
    t = Nullable.GetUnderlyingType(t) ?? t;
    if (t == typeof(string)) return SampleString(name);
    if (t == typeof(bool)) return name.StartsWith("is", StringComparison.OrdinalIgnoreCase) || name.StartsWith("has", StringComparison.OrdinalIgnoreCase);
    if (t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte)) return SampleInt(name);
    if (t == typeof(decimal) || t == typeof(double) || t == typeof(float)) return SampleDecimal(name);
    if (t == typeof(DateOnly)) return "2026-12-07";
    if (t == typeof(DateTime) || t == typeof(DateTimeOffset)) return "2026-12-07T09:30:00Z";
    if (t == typeof(TimeOnly)) return "08:00:00";
    if (t == typeof(Guid)) return "3fa85f64-5717-4562-b3fc-2c963f66afa6";
    if (t == typeof(byte[])) return "base64…";
    if (t.IsEnum) return EnumSample(t);
    if (depth > 4 || seen.Contains(t)) return null;

    if (t.IsGenericType && t.GetGenericTypeDefinition() is var g && (g == typeof(IReadOnlyDictionary<,>) || g == typeof(Dictionary<,>) || g == typeof(IDictionary<,>)))
        return new JsonObject { ["key"] = Sample(t.GetGenericArguments()[1], "value", depth + 1, seen, forRequest) };
    if (ElementType(t) is { } element) return new JsonArray(Sample(element, Singular(name), depth + 1, seen, forRequest));

    seen.Add(t);
    var obj = new JsonObject();
    var ctor = t.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
    if (forRequest && ctor is { } c && c.GetParameters().Length > 0)
        foreach (var p in c.GetParameters())
            obj[Camel(p.Name!)] = p.HasDefaultValue && p.DefaultValue is not null && !IsComplex(p.ParameterType) ? JsonValue.Create(p.DefaultValue is Enum en ? en.ToString() : p.DefaultValue) : Sample(p.ParameterType, p.Name!, depth + 1, seen, forRequest);
    else
        foreach (var prop in t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(pr => pr.GetIndexParameters().Length == 0))
            obj[Camel(prop.Name)] = Sample(prop.PropertyType, prop.Name, depth + 1, seen, forRequest);
    seen.Remove(t);
    return obj;
}

static JsonNode EnumSample(Type t)
{
    var names = Enum.GetNames(t);
    if (t.GetCustomAttribute<FlagsAttribute>() is not null)
    {
        var nonZero = Enum.GetValues(t).Cast<object>().Where(v => Convert.ToInt64(v) != 0).Select(v => v.ToString()!).Take(2).ToList();
        return string.Join(", ", nonZero);
    }
    return names[0];
}

static JsonNode SampleString(string name)
{
    var n = name.ToLowerInvariant();
    return n switch
    {
        _ when n.Contains("mobile") || n.Contains("phone") => "01001234567",
        _ when n.Contains("email") => "user@example.com",
        _ when n.Contains("password") => "pass1234",
        _ when n == "pin" || n.EndsWith("pin") => "2222",
        _ when n.Contains("barcode") => "6221234567890",
        _ when n.Contains("nationalid") => "29001011234567",
        _ when n.Contains("url") || n.Contains("link") => "https://example.com/hook",
        _ when n.Contains("namear") => "باراسيتامول",
        _ when n.Contains("name") => "Sample name",
        _ when n.Contains("reason") || n.Contains("note") || n.Contains("comment") => "Sample reason",
        _ when n.Contains("term") => "para",
        _ when n.Contains("token") => "token",
        _ when n.Contains("code") => "CODE1",
        _ when n.Contains("number") || n.Contains("reference") => "REF-1001",
        _ when n.Contains("language") || n == "lang" => "ar",
        _ => "string"
    };
}

static JsonNode SampleInt(string name)
{
    var n = name.ToLowerInvariant();
    return n switch
    {
        _ when n == "pagesize" || n == "max" || n == "batchsize" => 50,
        _ when n.Contains("days") => 30,
        _ when n.Contains("weeks") => 8,
        _ when n.Contains("minutes") => 30,
        _ when n.Contains("percent") => 10,
        _ when n.Contains("year") => 2026,
        _ when n.Contains("month") => 12,
        _ when n.Contains("hour") => 9,
        _ => 1
    };
}

static JsonNode SampleDecimal(string name)
{
    var n = name.ToLowerInvariant();
    return n switch
    {
        _ when n.Contains("percent") || n.Contains("rate") => 14m,
        _ when n.Contains("price") || n.Contains("amount") || n.Contains("total") || n.Contains("cost") || n.Contains("value") || n.Contains("float") || n.Contains("cash") => 150.00m,
        _ => 1m
    };
}

static string SampleText(Type t, string name) => Sample(t, name, 0, new HashSet<Type>(), true) switch
{
    JsonValue v when v.TryGetValue<string>(out var s) => s,
    JsonNode node => node.ToJsonString(),
    null => string.Empty
};

static string Describe(Type t)
{
    var under = Nullable.GetUnderlyingType(t);
    if (under is not null) return Describe(under) + " (optional)";
    if (t == typeof(string)) return "string";
    if (t == typeof(int) || t == typeof(long) || t == typeof(short)) return "integer";
    if (t == typeof(decimal) || t == typeof(double)) return "number";
    if (t == typeof(bool)) return "boolean";
    if (t == typeof(DateOnly)) return "date (yyyy-MM-dd)";
    if (t == typeof(DateTime) || t == typeof(DateTimeOffset)) return "date-time (UTC, ISO 8601)";
    if (t == typeof(TimeOnly)) return "time (HH:mm:ss)";
    if (t == typeof(IFormFile)) return "file";
    if (t.IsEnum)
        return (t.GetCustomAttribute<FlagsAttribute>() is not null ? "flags, comma-separated: " : "one of: ") + string.Join(" | ", Enum.GetNames(t));
    if (ElementType(t) is { } e && !(t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>))) return "array of " + Describe(e);
    if (t.IsGenericType && t.GetGenericTypeDefinition() is var g && (g == typeof(IReadOnlyDictionary<,>) || g == typeof(Dictionary<,>))) return "object (name → value)";
    return t.IsGenericType ? t.Name[..t.Name.IndexOf('`')] + "<" + string.Join(", ", t.GetGenericArguments().Select(a => a.Name)) + ">" : t.Name;
}

// The body's fields, then one table per object type used inside it (a sale's lines, its payments...).
string FieldTable(Type t)
{
    var output = new StringBuilder();
    var queue = new Queue<Type>([t]);
    var done = new HashSet<Type>();
    while (queue.Count > 0 && done.Count < 8)
    {
        var type = queue.Dequeue();
        if (!done.Add(type)) continue;
        var ctor = type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
        if (ctor is null || ctor.GetParameters().Length == 0) continue;
        if (type != t) output.Append("\n**").Append(type.Name).Append("**\n\n");
        output.Append("| Field | Type | Meaning |\n|---|---|---|\n");
        foreach (var p in ctor.GetParameters())
        {
            var meaning = docs.Param("T:" + type.FullName!.Replace('+', '.'), p.Name!);
            var described = Describe(p.ParameterType);
            var optional = p.HasDefaultValue && !described.EndsWith("(optional)") ? " (optional)" : string.Empty;
            output.Append($"| `{Camel(p.Name!)}` | {described.Replace("|", "\\|")}{optional} | {meaning.Replace("|", "\\|")} |\n");
            var inner = Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType;
            inner = ElementType(inner) ?? inner;
            if (IsComplex(inner) && inner.Namespace?.StartsWith("RxSuite") == true && !done.Contains(inner)) queue.Enqueue(inner);
        }
    }
    return output.ToString();
}

string Doc(MethodInfo m, string parameter)
{
    var text = docs.Param(Member(m), parameter);
    return text.Length > 0 ? ". " + text : string.Empty;
}

static string Member(MethodInfo m) => "M:" + m.DeclaringType!.FullName!.Replace('+', '.') + "." + m.Name;

#endregion

#region Text helpers

static string Combine(string a, string? b) => string.Join('/', new[] { a, b }.Where(s => !string.IsNullOrEmpty(s)).Select(s => s!.Trim('/')));

static string Camel(string s) => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s[1..];

static string Singular(string s) => s.EndsWith("ies") ? s[..^3] + "y" : s.EndsWith('s') ? s[..^1] : s;

static string Humanize(string s) => Regex.Replace(s, "(?<=[a-z])([A-Z])", " $1").Replace("Whats App", "WhatsApp").Replace("Api", "API").Replace("Eta ", "ETA ").Replace("Hq", "HQ");

static string Text(object v) => v switch { bool b => b ? "true" : "false", Enum e => e.ToString(), _ => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty };

static string Title(string summary, string methodName, string resource, string httpMethod)
{
    // "USR-04: log in with..." / "POS-01/02: search..." / "AC-REP-1 a report..." -> the words after the BRD codes.
    var words = Regex.Replace(summary, @"^((US-|AC-|BR-)?[A-Z]{2,4}(-[A-Z]{2,4})?-\d+[\w/]*(\s*(,|/|and)\s*(US-|AC-|BR-)?[A-Z]{2,4}(-[A-Z]{2,4})?-?\d*[\w/]*)*\s*[:,]?\s*)+", string.Empty);
    var first = words.Split(new[] { ". ", ": ", "; ", "\n" }, StringSplitOptions.None)[0].Trim().TrimEnd('.');
    var useSummary = first.Length is >= 8 and <= 70 && !first.StartsWith('(') && !first.StartsWith("Returns ", StringComparison.Ordinal);
    var name = useSummary ? first : FromMethod(methodName, resource, httpMethod);
    return char.ToUpperInvariant(name[0]) + name[1..];
}

// GetAll on Branches -> "List branches"; Approve on PurchaseOrders -> "Approve purchase order".
static string FromMethod(string method, string resource, string httpMethod)
{
    // A one-word GET action names what it returns: Items -> "Get items", Template -> "Get template".
    if (httpMethod == "GET" && !Regex.IsMatch(method, "^(Get|List|Find|Search|Inbox|Details)") && Regex.Matches(method, "[A-Z]").Count == 1)
        return "Get " + method.ToLowerInvariant();
    var plural = Humanize(resource).ToLowerInvariant();
    var one = Singular(plural);
    return method switch
    {
        "GetAll" or "Get" or "List" or "Find" or "Search" or "Inbox" => (method == "Search" ? "Search " : "List ") + plural,
        "GetById" or "GetOne" or "Details" => "Get one " + one,
        "Create" or "Add" => "Create " + one,
        "Update" => "Update " + one,
        "Delete" or "Remove" => "Delete " + one,
        _ => Humanize(method).ToLowerInvariant() is var verb && verb.Contains(' ') ? verb : $"{verb} {one}"
    };
}

static string Json(JsonNode? node) => node?.ToJsonString(new JsonSerializerOptions
{
    WriteIndented = true,
    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
}) ?? "null";

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RxSuite.sln"))) dir = dir.Parent;
    return dir?.FullName ?? throw new InvalidOperationException("Run from inside the repository, or pass its path.");
}

#endregion

#region Write

var collection = new JsonObject
{
    ["info"] = new JsonObject
    {
        ["name"] = "RxSuite API",
        ["description"] = File.ReadAllText(Path.Combine(root, "tools", "RxSuite.PostmanExport", "CollectionGuide.md")),
        ["schema"] = "https://schema.getpostman.com/json/collection/v2.1.0/collection.json"
    },
    ["auth"] = Bearer("{{token}}"),
    // Every request: the API must never answer with a server error. A 4xx is an expected answer
    // (missing permission, an Id that does not exist here); a 5xx is a bug to report to the back end.
    ["event"] = Script("pm.test(\"No server error (5xx)\", () => pm.expect(pm.response.code).to.be.below(500));"),
    ["variable"] = new JsonArray(
        new JsonObject { ["key"] = "host", ["value"] = "https://localhost:7080" },
        new JsonObject { ["key"] = "token", ["value"] = string.Empty },
        new JsonObject { ["key"] = "apiToken", ["value"] = string.Empty },
        new JsonObject { ["key"] = "webhookSecret", ["value"] = string.Empty },
        new JsonObject { ["key"] = "clientId", ["value"] = string.Empty },
        new JsonObject { ["key"] = "clientSecret", ["value"] = string.Empty }),
    ["item"] = folders
};

var environment = new JsonObject
{
    ["name"] = "RxSuite · Local",
    ["values"] = new JsonArray(
        new JsonObject { ["key"] = "host", ["value"] = "https://localhost:7080", ["type"] = "default", ["enabled"] = true },
        new JsonObject { ["key"] = "token", ["value"] = string.Empty, ["type"] = "secret", ["enabled"] = true },
        new JsonObject { ["key"] = "apiToken", ["value"] = string.Empty, ["type"] = "secret", ["enabled"] = true },
        new JsonObject { ["key"] = "webhookSecret", ["value"] = string.Empty, ["type"] = "secret", ["enabled"] = true },
        new JsonObject { ["key"] = "clientId", ["value"] = string.Empty, ["type"] = "default", ["enabled"] = true },
        new JsonObject { ["key"] = "clientSecret", ["value"] = string.Empty, ["type"] = "secret", ["enabled"] = true }),
    ["_postman_variable_scope"] = "environment"
};

var output = Path.Combine(root, "docs", "postman");
Directory.CreateDirectory(output);
File.WriteAllText(Path.Combine(output, "RxSuite.postman_collection.json"), Json(collection) + "\n");
File.WriteAllText(Path.Combine(output, "RxSuite.postman_environment.json"), Json(environment) + "\n");
Console.WriteLine($"{count} requests in {folders.Count} folders -> {output}");

#endregion

#region XML comments

sealed class XmlDocs
{
    private readonly Dictionary<string, XElement> members = new();

    public XmlDocs(string folder)
    {
        foreach (var file in new[] { "RxSuite.Api.xml", "RxSuite.Application.xml", "RxSuite.Domain.xml" }.Select(f => Path.Combine(folder, f)).Where(File.Exists))
        foreach (var m in XDocument.Load(file).Descendants("member"))
        {
            var name = m.Attribute("name")!.Value;
            var key = name.Contains('(') ? name[..name.IndexOf('(')] : name;
            members.TryAdd(key, m);
        }
    }

    public string Summary(string key) => members.TryGetValue(key, out var m) ? Clean(m.Element("summary")) : string.Empty;

    public string Param(string key, string name) =>
        members.TryGetValue(key, out var m) ? Clean(m.Elements("param").FirstOrDefault(p => string.Equals(p.Attribute("name")?.Value, name, StringComparison.OrdinalIgnoreCase))) : string.Empty;

    private static string Clean(XElement? e)
    {
        if (e is null) return string.Empty;
        var text = string.Concat(e.Nodes().Select(n => n switch
        {
            XText t => t.Value,
            XElement { Name.LocalName: "see" or "seealso" } s => "`" + (s.Attribute("cref")?.Value.Split('.').Last() ?? s.Attribute("langword")?.Value ?? s.Value) + "`",
            XElement { Name.LocalName: "paramref" or "typeparamref" } p => "`" + p.Attribute("name")?.Value + "`",
            XElement { Name.LocalName: "c" } c => "`" + c.Value + "`",
            XElement x => x.Value,
            _ => string.Empty
        }));
        return Regex.Replace(text, @"\s+", " ").Trim();
    }
}

#endregion

#region The hand-written examples (RxSuite.Api.http)

sealed record HttpExample(string Method, string[] Segments, Dictionary<string, string> Query, string Body)
{
    public bool Matches(string template)
    {
        var t = template.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (t.Length != Segments.Length) return false;
        for (var i = 0; i < t.Length; i++)
            if (!t[i].StartsWith('{') && !string.Equals(t[i], Segments[i], StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }
}

static class HttpFile
{
    public static List<HttpExample> Read(string path)
    {
        var list = new List<HttpExample>();
        if (!File.Exists(path)) return list;
        foreach (var block in Regex.Split(File.ReadAllText(path), @"^###.*$", RegexOptions.Multiline))
        {
            var lines = block.Replace("\r", string.Empty).Split('\n');
            var start = Array.FindIndex(lines, l => Regex.IsMatch(l, @"^(GET|POST|PUT|DELETE|PATCH) "));
            if (start < 0) continue;
            var parts = lines[start].Split(' ', 2);
            var url = parts[1].Trim().Replace("{{host}}/", string.Empty);
            var pathPart = url.Split('?')[0];
            var query = url.Contains('?')
                ? url[(url.IndexOf('?') + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries).Select(q => q.Split('=', 2))
                    .GroupBy(q => q[0].ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First().Length > 1 ? Uri.UnescapeDataString(g.First()[1]) : string.Empty)
                : new Dictionary<string, string>();
            var blank = Array.FindIndex(lines, start + 1, string.IsNullOrWhiteSpace);
            var body = blank < 0 ? string.Empty : string.Join('\n', lines[(blank + 1)..]).Trim();
            if (body.StartsWith("--") || body.StartsWith('#')) body = string.Empty;
            list.Add(new HttpExample(parts[0], pathPart.Split('/', StringSplitOptions.RemoveEmptyEntries), query, body));
        }
        return list;
    }
}

#endregion
