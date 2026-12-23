using System.Linq.Expressions;
using evalflow_backend_api.Domain.Entities;
using evalflow_backend_api.Domain.Enums;
using evalflow_backend_api.Features.Admin.CreateAdministrator;
using evalflow_backend_api.Features.AdminApi.Access;
using evalflow_backend_api.Features.AdminApi.Contract;
using evalflow_backend_api.Infrastructure.Database;
using evalflow_backend_api.Infrastructure.Plans;
using Microsoft.EntityFrameworkCore;

namespace evalflow_backend_api.Features.AdminApi.Resources;

public sealed record EvaluationCycleAdminItem(
    string Id,
    AdminRef Company,
    string Name,
    string Status,
    string Type,
    string StartDate,
    string EndDate,
    string? CompletedAt,
    string? Description,
    bool Active);

/// <summary>
/// The evaluation cycles of the client companies. Status: active (running), inactive (created or paused, not
/// finished) or completed. Active is what counts against the plan's active-cycles limit (PlanLimitService).
/// </summary>
public class EvaluationCyclesAdminResource(AppDbContext dbContext, IPlanLimitService planLimits) : IAdminResource
{
    public const string Key = "evaluation-cycles";

    public static readonly IReadOnlyList<EnumOption> StatusOptions =
    [
        new("active", "Activo", "success"),
        new("inactive", "Inactivo", "neutral"),
        new("completed", "Completado", "info"),
    ];

    public static readonly IReadOnlyList<EnumOption> TypeOptions =
    [
        new("self", "Autoevaluación"),
        new("evaluation_180", "180°"),
        new("evaluation_360", "360°"),
    ];

    // Static fields initialise in order: these go before Definition, which uses them.
    private static ActionInputDescriptor[] Details =>
    [
        new("name", "Nombre", FieldTypes.String, true) { MaxLength = 100 },
        new("description", "Descripción", FieldTypes.Text, false) { MaxLength = 250 },
        new("startDate", "Inicio", FieldTypes.Date, true),
        new("endDate", "Fin", FieldTypes.Date, true),
        new("active", "Activo", FieldTypes.Boolean, false),
    ];

    public static readonly ResourceDescriptor Definition = new(
        Key,
        "Ciclos de evaluación",
        "Ciclo de evaluación",
        "Evaluaciones",
        null,
        [
            new("company", "Empresa", FieldTypes.Ref) { Ref = new RefTarget(CompaniesAdminResource.Key) },
            new("name", "Nombre", FieldTypes.String),
            new("status", "Estado", FieldTypes.Enum) { Enum = StatusOptions },
            new("type", "Tipo", FieldTypes.Enum) { Enum = TypeOptions },
            new("startDate", "Inicio", FieldTypes.DateTime),
            new("endDate", "Fin", FieldTypes.DateTime),
            new("completedAt", "Completado", FieldTypes.DateTime) { Nullable = true },
            new("active", "Activado", FieldTypes.Boolean),
            new("description", "Descripción", FieldTypes.Text) { Nullable = true },
        ],
        new ListDescriptor(
            ["company", "name", "status", "startDate", "endDate"],
            "-startDate",
            ["startDate", "endDate", "name"],
            new SearchDescriptor("Nombre del ciclo"),
            [
                new("company", "Empresa", FilterTypes.Ref) { Ref = new RefTarget(CompaniesAdminResource.Key) },
                new("status", "Estado", FilterTypes.Enum) { Multiple = true },
            ]),
        true,
        [],
        [])
    {
        TitleField = "name",
        Edit = new EditDescriptor(null, Details),
        Create = new CreateDescriptor("Las plantillas se asignan desde la app.",
        [
            new ActionInputDescriptor("company", "Empresa", FieldTypes.Ref, true) { Ref = new InputRef(CompaniesAdminResource.Key) },
            new ActionInputDescriptor("type", "Tipo", FieldTypes.Enum, true) { Enum = TypeOptions },
            .. Details,
        ]),
        Delete = new DeleteDescriptor("No se puede eliminar un ciclo activo ni uno completado."),
    };

    public ResourceDescriptor Descriptor => Definition;

    public static IQueryable<EvaluationCycle> Visible(AppDbContext db) =>
        db.EvaluationCycles.AsNoTracking().Where(c => c.Empresa!.IdentificationId != CreateAdministratorCommand.InternalCompanyId);

    public static string StatusValue(bool active, DateTime? completedAt) =>
        completedAt is not null ? "completed" : active ? "active" : "inactive";

    public static string TypeValue(EvaluationType type) => type switch
    {
        EvaluationType.Auto => "self",
        EvaluationType.Evaluacion180 => "evaluation_180",
        EvaluationType.Evaluacion360 => "evaluation_360",
        _ => type.ToString().ToLowerInvariant(),
    };

    private static readonly Expression<Func<EvaluationCycle, EvaluationCycleAdminItem>> ToItem = c => new EvaluationCycleAdminItem(
        c.Id.ToString(),
        new AdminRef(c.EmpresaID.ToString(), c.Empresa!.Nombre),
        c.Nombre,
        StatusValue(c.Activo, c.FechaCompletado),
        TypeValue(c.TipoEvaluación),
        AdminFormat.DateTime(c.FechaInicio),
        AdminFormat.DateTime(c.FechaFin),
        AdminFormat.DateTime(c.FechaCompletado),
        c.Descripcion,
        c.Activo);

    public async Task<AdminListResult> ListAsync(AdminListQuery query, CancellationToken cancellationToken)
    {
        var cycles = Visible(dbContext);

        if (query.Q is { } q)
        {
            var term = q.ToLowerInvariant();
            cycles = cycles.Where(c => c.Nombre.ToLower().Contains(term));
        }
        if (query.Filter<RefFilterValue>("company") is { } company)
        {
            var companyId = AdminQueryExtensions.RefId(company);
            cycles = cycles.Where(c => c.EmpresaID == companyId);
        }
        if (query.Filter<EnumFilterValue>("status") is { } status)
        {
            var active = status.Values.Contains("active");
            var inactive = status.Values.Contains("inactive");
            var completed = status.Values.Contains("completed");
            cycles = cycles.Where(c => (completed && c.FechaCompletado != null)
                                       || (active && c.Activo && c.FechaCompletado == null)
                                       || (inactive && !c.Activo && c.FechaCompletado == null));
        }

        var total = await cycles.CountAsync(cancellationToken);
        var sorted = (query.Sort.Key, query.Sort.Descending) switch
        {
            ("endDate", false) => cycles.OrderBy(c => c.FechaFin).ThenBy(c => c.Id),
            ("endDate", true) => cycles.OrderByDescending(c => c.FechaFin).ThenByDescending(c => c.Id),
            ("name", false) => cycles.OrderBy(c => c.Nombre).ThenBy(c => c.Id),
            ("name", true) => cycles.OrderByDescending(c => c.Nombre).ThenByDescending(c => c.Id),
            (_, false) => cycles.OrderBy(c => c.FechaInicio).ThenBy(c => c.Id),
            (_, true) => cycles.OrderByDescending(c => c.FechaInicio).ThenByDescending(c => c.Id),
        };
        var items = await sorted.Page(query).Select(ToItem).ToListAsync(cancellationToken);
        return new AdminListResult(items, total);
    }

    public async Task<object?> GetAsync(string id, CancellationToken cancellationToken)
    {
        if (AdminQueryExtensions.ParseId(id) is not { } cycleId) return null;
        return await Visible(dbContext).Where(c => c.Id == cycleId).Select(ToItem).FirstOrDefaultAsync(cancellationToken);
    }

    private static void RequireOrder(DateTime start, DateTime end)
    {
        if (start >= end) throw AdminApiException.InvalidInput("The end must be after the start", [new("endDate", "Must be after the start")]);
    }

    public async Task<string> CreateAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
    {
        var company = await AdminQueryExtensions.RequireCompanyAsync(dbContext, values, cancellationToken);
        var cycle = new EvaluationCycle
        {
            EmpresaID = company.Id,
            Nombre = AdminQueryExtensions.Text(values, "name")!,
            Descripcion = AdminQueryExtensions.Text(values, "description"),
            FechaInicio = (DateTime)values["startDate"]!,
            FechaFin = (DateTime)values["endDate"]!,
            Activo = values.GetValueOrDefault("active") is true,
            TipoEvaluación = AdminQueryExtensions.Text(values, "type") switch
            {
                "evaluation_180" => EvaluationType.Evaluacion180,
                "evaluation_360" => EvaluationType.Evaluacion360,
                _ => EvaluationType.Auto,
            },
        };
        RequireOrder(cycle.FechaInicio, cycle.FechaFin);
        // Both limits of the plan, under the same lock as the insert.
        await planLimits.WithPlanLimitAsync(company.Id, PlanLimit.CyclesPerYear, async ct =>
        {
            if (cycle.Activo) await planLimits.WithPlanLimitAsync(company.Id, PlanLimit.ActiveCycles, _ => Task.CompletedTask, ct);
            dbContext.EvaluationCycles.Add(cycle);
            await dbContext.SaveChangesAsync(ct);
        }, cancellationToken, year: cycle.FechaInicio.Year);
        return cycle.Id.ToString();
    }

    private async Task<EvaluationCycle> RequireAsync(string id, CancellationToken cancellationToken)
    {
        var cycleId = AdminQueryExtensions.ParseId(id);
        return await dbContext.EvaluationCycles.FirstOrDefaultAsync(
                   c => c.Id == cycleId && c.Empresa!.IdentificationId != CreateAdministratorCommand.InternalCompanyId, cancellationToken)
               ?? throw AdminApiException.NotFound($"{Key}/{id} doesn't exist");
    }

    public async Task<object> EditAsync(string id, IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken)
    {
        var cycle = await RequireAsync(id, cancellationToken);
        if (cycle.FechaCompletado is not null) throw AdminApiException.Conflict("A completed cycle can't change.");

        var active = changes.ContainsKey("active") ? changes["active"] is true : cycle.Activo;
        var start = changes.GetValueOrDefault("startDate") as DateTime? ?? cycle.FechaInicio;
        var end = changes.GetValueOrDefault("endDate") as DateTime? ?? cycle.FechaFin;
        RequireOrder(start, end);

        await planLimits.WithPlanLimitAsync(cycle.EmpresaID, active && !cycle.Activo ? PlanLimit.ActiveCycles : null, async ct =>
        {
            if (start.Year != cycle.FechaInicio.Year)
                await planLimits.WithPlanLimitAsync(cycle.EmpresaID, PlanLimit.CyclesPerYear, _ => Task.CompletedTask, ct,
                    year: start.Year, excludeCycleId: cycle.Id);
            if (changes.ContainsKey("name")) cycle.Nombre = AdminQueryExtensions.Text(changes, "name")!;
            if (changes.ContainsKey("description")) cycle.Descripcion = AdminQueryExtensions.Text(changes, "description");
            (cycle.Activo, cycle.FechaInicio, cycle.FechaFin) = (active, start, end);
            await dbContext.SaveChangesAsync(ct);
        }, cancellationToken, excludeCycleId: cycle.Id);
        return (await GetAsync(id, cancellationToken))!;
    }

    public async Task<DeletePreview?> PreviewDeleteAsync(string id, AdminCaller caller, CancellationToken cancellationToken)
    {
        if (AdminQueryExtensions.ParseId(id) is not { } cycleId) return null;
        var cycle = await Visible(dbContext).FirstOrDefaultAsync(c => c.Id == cycleId, cancellationToken);
        if (cycle is null) return null;
        // The app's own rules.
        var reason = cycle.FechaCompletado is not null ? "A completed cycle holds the results: it can't be deleted."
            : cycle.Activo ? "Deactivate it first." : null;
        return AdminQueryExtensions.Preview(cycle.Nombre, reason,
            new DeleteImpact("Formularios de evaluación", await dbContext.EvaluationSubmissions.CountAsync(s => s.EvaluationCycleId == cycleId, cancellationToken), "delete"));
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        dbContext.EvaluationCycles.Remove(await RequireAsync(id, cancellationToken));
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}

