using evalflow_backend_api.Domain.Entities;
using evalflow_backend_api.Features.AdminApi.Contract;
using evalflow_backend_api.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;

namespace evalflow_backend_api.Features.AdminApi.Resources;

public sealed record AuditLogAdminItem(
    string Id, string At, string? Email, string Operation, string Outcome, string Target, string? RecordId, string Summary,
    string RequestId, string? Detail);

/// <summary>What has been changed from Vexxen Administrator (read only).</summary>
public class AuditLogAdminResource(AppDbContext dbContext) : IAdminResource
{
    public const string Key = "audit-log";

    private static readonly IReadOnlyList<EnumOption> Operations =
        [new("create", "Alta", "success"), new("update", "Edición", "info"), new("action", "Acción", "neutral"), new("delete", "Borrado", "danger")];

    private static readonly IReadOnlyList<EnumOption> Outcomes =
        [new("ok", "Hecho", "success"), new("failed", "Falló", "danger"), new("pending", "Sin terminar", "warning")];

    public static readonly ResourceDescriptor Definition = new(
        Key, "Registro de cambios", "Cambio", "Seguridad", "Lo que se ha cambiado desde Vexxen Administrator.",
        [
            new("at", "Cuándo", FieldTypes.DateTime),
            new("email", "Quién", FieldTypes.Email) { Nullable = true },
            new("operation", "Operación", FieldTypes.Enum) { Enum = Operations },
            new("outcome", "Resultado", FieldTypes.Enum) { Enum = Outcomes },
            new("target", "Recurso", FieldTypes.String),
            new("recordId", "Registro", FieldTypes.String) { Nullable = true },
            new("summary", "Resumen", FieldTypes.String),
            new("requestId", "Petición", FieldTypes.String),
            new("detail", "Detalle", FieldTypes.Text) { Nullable = true },
        ],
        new ListDescriptor(["at", "email", "operation", "target", "outcome"], "-at", ["at"], new SearchDescriptor("Email o recurso"),
            [
                new("operation", "Operación", FilterTypes.Enum) { Multiple = true },
                new("outcome", "Resultado", FilterTypes.Enum),
                new("at", "Fecha", FilterTypes.DateRange),
            ]),
        true, [], [])
    {
        TitleField = "summary",
    };

    public ResourceDescriptor Descriptor => Definition;

    private static AuditLogAdminItem ToItem(AdminAuditEntry a) => new(
        a.Id.ToString(), AdminFormat.DateTime(a.At), a.Email, a.Operation, a.Outcome, a.Resource, a.RecordId,
        $"{Operations.FirstOrDefault(o => o.Value == a.Operation)?.Label} · {a.Resource}{(a.RecordId is null ? "" : " " + a.RecordId)}",
        a.RequestId, a.Detail);

    public async Task<AdminListResult> ListAsync(AdminListQuery query, CancellationToken cancellationToken)
    {
        var entries = dbContext.AdminAuditEntries.AsNoTracking();
        if (query.Q is { } q)
        {
            var term = q.ToLowerInvariant();
            entries = entries.Where(a => a.Email!.ToLower().Contains(term) || a.Resource.ToLower().Contains(term));
        }
        if (query.Filter<EnumFilterValue>("operation") is { } operation)
        {
            var wanted = operation.Values.ToList();
            entries = entries.Where(a => wanted.Contains(a.Operation));
        }
        if (query.Filter<EnumFilterValue>("outcome") is { } outcome)
        {
            var wanted = outcome.Values.ToList();
            entries = entries.Where(a => wanted.Contains(a.Outcome));
        }
        if (query.Filter<DateRangeFilterValue>("at") is { } at)
        {
            if (at.From is { } from) entries = entries.Where(a => a.At >= from);
            if (at.To is { } to) entries = entries.Where(a => a.At <= to);
        }
        var total = await entries.CountAsync(cancellationToken);
        var sorted = query.Sort.Descending
            ? entries.OrderByDescending(a => a.At).ThenByDescending(a => a.Id)
            : entries.OrderBy(a => a.At).ThenBy(a => a.Id);
        var page = await sorted.Page(query).ToListAsync(cancellationToken);
        return new AdminListResult(page.Select(ToItem).ToList<object>(), total);
    }

    public async Task<object?> GetAsync(string id, CancellationToken cancellationToken)
    {
        if (AdminQueryExtensions.ParseId(id) is not { } entryId) return null;
        var entry = await dbContext.AdminAuditEntries.AsNoTracking().FirstOrDefaultAsync(a => a.Id == entryId, cancellationToken);
        return entry is null ? null : ToItem(entry);
    }
}
