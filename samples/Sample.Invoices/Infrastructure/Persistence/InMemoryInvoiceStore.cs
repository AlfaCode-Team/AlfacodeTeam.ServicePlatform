namespace Sample.Invoices.Infrastructure.Persistence;

/// <summary>
/// Process-lifetime storage for invoice rows. Lives on the module provider,
/// not in the per-action container.
/// </summary>
/// <remarks>
/// The kernel builds a fresh ModuleContainer for every action. Anything stored
/// there would be empty again by the next action. The module provider is
/// constructed once per process, so the store lives there. A real adapter would
/// sit behind a database port and survive restarts.
/// </remarks>
public sealed class InMemoryInvoiceStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, InvoiceRow> _rows = new(StringComparer.Ordinal);

    public InvoiceRow? Get(string id)
    {
        lock (_gate)
        {
            return _rows.TryGetValue(id, out var row) ? row : null;
        }
    }

    public void Put(InvoiceRow row)
    {
        lock (_gate)
        {
            _rows[row.Id] = row;
        }
    }
}
