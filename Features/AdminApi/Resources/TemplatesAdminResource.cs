using System.Linq.Expressions;
using evalflow_backend_api.Domain.Entities;
using evalflow_backend_api.Features.Admin.CreateAdministrator;
using evalflow_backend_api.Features.AdminApi.Access;
using evalflow_backend_api.Features.AdminApi.Contract;
using evalflow_backend_api.Infrastructure.Database;
using evalflow_backend_api.Infrastructure.Plans;
using Microsoft.EntityFrameworkCore;

namespace evalflow_backend_api.Features.AdminApi.Resources;

public sealed record TemplateAdminItem(
    string Id, AdminRef Company, string Title, string? Description, string StartDate, string EndDate, int Questions, bool IsDefault);

/// <summary>
/// The evaluation templates of the client companies. Who they're assigned to is managed in the app. One with forms or
/// results can't be deleted: the database would take them with it.
/// </summary>
public class TemplatesAdminResource(AppDbContext dbContext, IPlanLimitService planLimits) : IAdminResource
{
    public const string Key = "templates";

    private static ActionInputDescriptor[] Details =>
    [
        new("title", "Título", FieldTypes.String, true) { MaxLength = 200 },
        new("description", "Descripción", FieldTypes.Text, false) { MaxLength = 1000 },
        new("startDate", "Inicio", FieldTypes.Date, true),
        new("endDate", "Fin", FieldTypes.Date, true),
    ];

    public static readonly ResourceDescriptor Definition = new(
        Key, "Plantillas", "Plantilla", "Evaluaciones", null,
        [
            new("title", "Título", FieldTypes.String),
            new("company", "Empresa", FieldTypes.Ref) { Ref = new RefTarget(CompaniesAdminResource.Key) },
            new("description", "Descripción", FieldTypes.Text) { Nullable = true },
            new("startDate", "Inicio", FieldTypes.DateTime),
            new("endDate", "Fin", FieldTypes.DateTime),
            new("questions", "Preguntas", FieldTypes.Number),
            new("isDefault", "De serie", FieldTypes.Boolean),
        ],
        new ListDescriptor(["title", "company", "questions", "startDate", "endDate", "isDefault"], "title", ["title", "startDate"],
            new SearchDescriptor("Título"),
            [new("company", "Empresa", FilterTypes.Ref) { Ref = new RefTarget(CompaniesAdminResource.Key) }]),
        true, [new RelationDescriptor("Preguntas", QuestionsAdminResource.Key, "template")], [])
    {
        TitleField = "title",
        Edit = new EditDescriptor(null, Details),
        Create = new CreateDescriptor("Se crea sin preguntas: añádelas desde su ficha.",
            [new ActionInputDescriptor("company", "Empresa", FieldTypes.Ref, true) { Ref = new InputRef(CompaniesAdminResource.Key) }, .. Details]),
        Delete = new DeleteDescriptor("Se borra con sus preguntas."),
    };

    public ResourceDescriptor Descriptor => Definition;

    private IQueryable<Template> Visible() =>
        dbContext.Templates.AsNoTracking().Where(t => t.Empresa!.IdentificationId != CreateAdministratorCommand.InternalCompanyId);

    private static readonly Expression<Func<Template, TemplateAdminItem>> ToItem = t => new TemplateAdminItem(
        t.Id.ToString(), new AdminRef(t.EmpresaID.ToString(), t.Empresa!.Nombre), t.Titulo, t.Descripcion,
        AdminFormat.DateTime(t.FechaInicio), AdminFormat.DateTime(t.FechaFin), t.Preguntas.Count, t.IsDefault);

    public async Task<AdminListResult> ListAsync(AdminListQuery query, CancellationToken cancellationToken)
    {
        var records = Visible();
        if (query.Q is { } q)
        {
            var term = q.ToLowerInvariant();
            records = records.Where(t => t.Titulo.ToLower().Contains(term));
        }
        if (query.Filter<RefFilterValue>("company") is { } company)
        {
            var companyId = AdminQueryExtensions.RefId(company);
            records = records.Where(t => t.EmpresaID == companyId);
        }
        var total = await records.CountAsync(cancellationToken);
        var sorted = (query.Sort.Key, query.Sort.Descending) switch
        {
            ("startDate", false) => records.OrderBy(t => t.FechaInicio).ThenBy(t => t.Id),
            ("startDate", true) => records.OrderByDescending(t => t.FechaInicio).ThenByDescending(t => t.Id),
            (_, false) => records.OrderBy(t => t.Titulo).ThenBy(t => t.Id),
            (_, true) => records.OrderByDescending(t => t.Titulo).ThenByDescending(t => t.Id),
        };
        return new AdminListResult(await sorted.Page(query).Select(ToItem).ToListAsync(cancellationToken), total);
    }

    public async Task<object?> GetAsync(string id, CancellationToken cancellationToken)
    {
        if (AdminQueryExtensions.ParseId(id) is not { } recordId) return null;
        return await Visible().Where(t => t.Id == recordId).Select(ToItem).FirstOrDefaultAsync(cancellationToken);
    }

    private static void RequireOrder(DateTime start, DateTime end)
    {
        if (start >= end) throw AdminApiException.InvalidInput("The end must be after the start", [new("endDate", "Must be after the start")]);
    }

    public async Task<string> CreateAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
    {
        var company = await AdminQueryExtensions.RequireCompanyAsync(dbContext, values, cancellationToken);
        var template = new Template
        {
            EmpresaID = company.Id,
            Titulo = AdminQueryExtensions.Text(values, "title")!,
            Descripcion = AdminQueryExtensions.Text(values, "description"),
            FechaInicio = (DateTime)values["startDate"]!,
            FechaFin = (DateTime)values["endDate"]!,
        };
        RequireOrder(template.FechaInicio, template.FechaFin);
        await planLimits.WithPlanLimitAsync(company.Id, PlanLimit.CustomTemplates, async ct =>
        {
            dbContext.Templates.Add(template);
            await dbContext.SaveChangesAsync(ct);
        }, cancellationToken);
        return template.Id.ToString();
    }

    private async Task<Template> RequireAsync(string id, CancellationToken cancellationToken)
    {
        var recordId = AdminQueryExtensions.ParseId(id);
        return await dbContext.Templates.FirstOrDefaultAsync(
                   t => t.Id == recordId && t.Empresa!.IdentificationId != CreateAdministratorCommand.InternalCompanyId, cancellationToken)
               ?? throw AdminApiException.NotFound($"{Key}/{id} doesn't exist");
    }

    public async Task<object> EditAsync(string id, IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken)
    {
        var record = await RequireAsync(id, cancellationToken);
        if (changes.ContainsKey("title")) record.Titulo = AdminQueryExtensions.Text(changes, "title")!;
        if (changes.ContainsKey("description")) record.Descripcion = AdminQueryExtensions.Text(changes, "description");
        if (changes.GetValueOrDefault("startDate") is DateTime start) record.FechaInicio = start;
        if (changes.GetValueOrDefault("endDate") is DateTime end) record.FechaFin = end;
        RequireOrder(record.FechaInicio, record.FechaFin);
        await dbContext.SaveChangesAsync(cancellationToken);
        return (await GetAsync(id, cancellationToken))!;
    }

    public async Task<DeletePreview?> PreviewDeleteAsync(string id, AdminCaller caller, CancellationToken cancellationToken)
    {
        if (AdminQueryExtensions.ParseId(id) is not { } recordId) return null;
        var record = await Visible().FirstOrDefaultAsync(t => t.Id == recordId, cancellationToken);
        if (record is null) return null;
        var used = await dbContext.EvaluationSubmissions.AnyAsync(s => s.TemplateId == recordId, cancellationToken)
                   || await dbContext.EvaluationResults.AnyAsync(r => r.TemplateId == recordId, cancellationToken)
                   || await dbContext.AiEvaluationAnalyses.AnyAsync(a => a.TemplateId == recordId, cancellationToken);
        return AdminQueryExtensions.Preview(record.Titulo, used ? "It already has evaluations: it can't be deleted." : null,
            new DeleteImpact("Preguntas", await dbContext.Questions.CountAsync(q => q.TemplateId == recordId, cancellationToken), "delete"));
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        var record = await RequireAsync(id, cancellationToken);
        dbContext.Templates.Remove(record);
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
