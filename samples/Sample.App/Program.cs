using AlfacodeTeam.ServicePlatform;
using AlfacodeTeam.ServicePlatform.Manifest;
using AlfacodeTeam.ServicePlatform.Pipelines.Actions;
using AlfacodeTeam.ServicePlatform.Ports;
using AlfacodeTeam.ServicePlatform.Security;
using Sample.App;
using Sample.Invoices;
using Sample.Invoices.Application.Dto;

// Configure, validate and build. Build() compiles manifests and checks config,
// ports and security before any window would exist.
var kernel = Kernel.Configure()
    .WithApplicationName("SampleInvoices")
    .WithPorts(ports => ports.Bind<IDatabasePort>(_ => new TransactionLogDatabasePort()))
    .WithModules(typeof(InvoiceModule))
    .WithActions(new ApplicationAction
    {
        Name = "app.probe-repository",
        Controller = typeof(ScopeProbeController),
        Method = nameof(ScopeProbeController.Probe),
        Requires = ["invoice.generation"],
        Description = "Tries to reach the invoice module's internal repository from outside it.",
    })
    .Build();

// Materialization happens on first use of Events or Actions, so subscribe here.
kernel.Events.Subscribe<PrintInvoiceCreatedListener>("invoice.created");

Console.WriteLine("Boot succeeded.");
Console.WriteLine($"Actions: {string.Join(", ", kernel.Manifests.ActionNames())}");
Console.WriteLine($"INVOICE_DEFAULT_CURRENCY = {kernel.Config.Get("INVOICE_DEFAULT_CURRENCY")} (from the module default)");
Console.WriteLine();

var alice = Identity.AsUser("alice", "tenant-1");

// 1. Guest: no identity, so the service refuses before doing any work.
await Show(kernel, "guest creates an invoice", "invoice.create",
    new CreateInvoiceRequest("Acme Ltd", 150_000, "USD"), identity: null);

// 2. Deliberate validation failure: 422 with a field map, and no transaction.
await Show(kernel, "alice submits a zero amount", "invoice.create",
    new CreateInvoiceRequest("Acme Ltd", 0, null), alice);

// 3. Success: transaction, commit, then the integration event after commit.
var created = await Show(kernel, "alice creates a valid invoice", "invoice.create",
    new CreateInvoiceRequest("Acme Ltd", 150_000, null), alice);

// Read defensively. If the create above failed, Value<T>() is null, and a `!`
// here would turn an informative failure (already printed) into a
// NullReferenceException from the demo itself — hiding the thing the demo
// exists to show.
if (created.TryGetValue<InvoiceResponse>(out var invoice) && invoice is not null)
{
    var invoiceId = invoice.Id;

    await Show(kernel, "alice fetches it", "invoice.get", new InvoiceReference(invoiceId), alice);

    await Show(kernel, "alice fetches an unknown id", "invoice.get", new InvoiceReference("missing"), alice);

    await Show(kernel, "alice marks it paid", "invoice.pay", new InvoiceReference(invoiceId), alice);

    // 4. Deliberate domain-rule failure: paid twice. The service rolls back and
    // reports it as Invalid with the rule's own message.
    await Show(kernel, "alice pays it again", "invoice.pay", new InvoiceReference(invoiceId), alice);
}
else
{
    Console.WriteLine("!! The create above did not succeed, so the follow-up steps are skipped.");
    Console.WriteLine();
}

// 5. Scope isolation: a module's internal repository, asked for from outside.
await Show(kernel, "application reaches into the module's internals", "app.probe-repository", null, alice);

// 6. A misspelled action name: NotFound, with suggestions in Fields.
await Show(kernel, "alice misspells an action", "invoice.craete", null, alice);

await kernel.ShutdownAsync();

static async Task<ActionResult> Show(
    Kernel kernel,
    string title,
    string action,
    object? payload,
    Identity? identity)
{
    var result = await kernel.Actions.DispatchAsync(action, payload, identity);

    Console.WriteLine($"-- {title}");
    Console.WriteLine($"   action : {action}");
    Console.WriteLine($"   status : {result.Status} (HTTP {result.Status.ToHttpStatus()})");
    Console.WriteLine($"   corr   : {(result.Meta.TryGetValue("correlation_id", out var corr) ? corr : "-")}");

    if (result.IsSuccess)
    {
        Console.WriteLine($"   body   : {result.Payload}");
    }
    else if (result.Error is { } error)
    {
        Console.WriteLine($"   error  : {error.Code} - {error.Message}");
        if (error.Layer.Length > 0)
        {
            Console.WriteLine($"   layer  : {error.Layer}");
        }

        foreach (var field in error.Fields)
        {
            Console.WriteLine($"   field  : {field.Key} = {field.Value}");
        }
    }

    Console.WriteLine();
    return result;
}
