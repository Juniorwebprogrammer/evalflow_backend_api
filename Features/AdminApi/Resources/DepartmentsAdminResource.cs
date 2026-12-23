using System.Linq.Expressions;
using evalflow_backend_api.Domain.Entities;
using evalflow_backend_api.Features.Admin.CreateAdministrator;
using evalflow_backend_api.Features.AdminApi.Access;
using evalflow_backend_api.Features.AdminApi.Contract;
using evalflow_backend_api.Infrastructure.Database;
using evalflow_backend_api.Infrastructure.Plans;
using Microsoft.EntityFrameworkCore;

namespace evalflow_backend_api.Features.AdminApi.Resources;

public sealed record DepartmentAdminItem(string Id, AdminRef Company, string Name, string? Description, int Users, string CreatedAt);

/// <summary>The departments of the client companies. Creating one counts against the plan; deleting it leaves its people without department.</summary>
public class DepartmentsAdminResource(AppDbContext dbContext, IPlanLimitService planLimits) : IAdminResource
{
    public const string Key = "departments";

    private static ActionInputDescriptor[] Details =>
    [
        new("name", "Nombre", FieldTypes.String, true) { MaxLength = 60 },
        new("description", "Descripción", FieldTypes.Text, false) { MaxLength = 200 },
    ];

    public static readonly ResourceDescriptor Definition = new(
        Key, "Departamentos", "Departamento", "Clientes", null,
        [
            new("name", "Nombre", FieldTypes.String),
            new("company", "Empresa", FieldTypes.Ref) { Ref = new RefTarget(CompaniesAdminResource.Key) },
            new("description", "Descripción", FieldTypes.Text) { Nullable = true },
            new("users", "Personas", FieldTypes.Number),
            new("createdAt", "Alta", FieldTypes.DateTime),
        ],
        new ListDescriptor(["name", "company", "users", "createdAt"], "name", ["name", "createdAt"], new SearchDescriptor("Nombre"),
            [new("company", "Empresa", FilterTypes.Ref) { Ref = new RefTarget(CompaniesAdminResource.Key) }]),
        true, [], [])
    {
        TitleField = "name",
        Edit = new EditDescriptor(null, Details),
        Create = new CreateDescriptor(null,
            [new ActionInputDescriptor("company", "Empresa", FieldTypes.Ref, true) { Ref = new InputRef(CompaniesAdminResource.Key) }, .. Details]),
        Delete = new DeleteDescriptor("Sus personas se quedan sin departamento."),
    };

    public ResourceDescriptor Descriptor => Definition;

    private IQueryable<Department> Visible() =>
        dbContext.Departments.AsNoTracking().Where(d => d.Empresa!.IdentificationId != CreateAdministratorCommand.InternalCompanyId);

    private static readonly Expression<Func<Department, DepartmentAdminItem>> ToItem = d => new DepartmentAdminItem(
        d.Id.ToString(), new AdminRef(d.EmpresaID.ToString(), d.Empresa!.Nombre), d.Nombre, d.Descripcion, d.Usuarios.Count,
        AdminFormat.DateTime(d.FechaCreacion));

    public async Task<AdminListResult> ListAsync(AdminListQuery query, CancellationToken cancellationToken)
    {
        var records = Visible();
        if (query.Q is { } q)
        {
            var term = q.ToLowerInvariant();
            records = records.Where(d => d.Nombre.ToLower().Contains(term));
        }
        if (query.Filter<RefFilterValue>("company") is { } company)
        {
            var companyId = AdminQueryExtensions.RefId(company);
            records = records.Where(d => d.EmpresaID == companyId);
        }
        var total = await records.CountAsync(cancellationToken);
        var sorted = (query.Sort.Key, query.Sort.Descending) switch
        {
            ("createdAt", false) => records.OrderBy(d => d.FechaCreacion).ThenBy(d => d.Id),
            ("createdAt", true) => records.OrderByDescending(d => d.FechaCreacion).ThenByDescending(d => d.Id),
            (_, false) => records.OrderBy(d => d.Nombre).ThenBy(d => d.Id),
            (_, true) => records.OrderByDescending(d => d.Nombre).ThenByDescending(d => d.Id),
        };
        return new AdminListResult(await sorted.Page(query).Select(ToItem).ToListAsync(cancellationToken), total);
    }

    public async Task<object?> GetAsync(string id, CancellationToken cancellationToken)
    {
        if (AdminQueryExtensions.ParseId(id) is not { } recordId) return null;
        return await Visible().Where(d => d.Id == recordId).Select(ToItem).FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<string> CreateAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
    {
        var company = await AdminQueryExtensions.RequireCompanyAsync(dbContext, values, cancellationToken);
        var department = new Department
        {
            EmpresaID = company.Id,
            Nombre = AdminQueryExtensions.Text(values, "name")!,
            Descripcion = AdminQueryExtensions.Text(values, "description"),
        };
        await planLimits.WithPlanLimitAsync(company.Id, PlanLimit.Departments, async ct =>
        {
            dbContext.Departments.Add(department);
            await dbContext.SaveChangesAsync(ct);
        }, cancellationToken);
        return department.Id.ToString();
    }

    private async Task<Department> RequireAsync(string id, CancellationToken cancellationToken)
    {
        var recordId = AdminQueryExtensions.ParseId(id);
        return await dbContext.Departments.FirstOrDefaultAsync(
                   d => d.Id == recordId && d.Empresa!.IdentificationId != CreateAdministratorCommand.InternalCompanyId, cancellationToken)
               ?? throw AdminApiException.NotFound($"{Key}/{id} doesn't exist");
    }

    public async Task<object> EditAsync(string id, IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken)
    {
        var record = await RequireAsync(id, cancellationToken);
        if (changes.ContainsKey("name")) record.Nombre = AdminQueryExtensions.Text(changes, "name")!;
        if (changes.ContainsKey("description")) record.Descripcion = AdminQueryExtensions.Text(changes, "description");
        await dbContext.SaveChangesAsync(cancellationToken);
        return (await GetAsync(id, cancellationToken))!;
    }

    public async Task<DeletePreview?> PreviewDeleteAsync(string id, AdminCaller caller, CancellationToken cancellationToken)
    {
        if (AdminQueryExtensions.ParseId(id) is not { } recordId) return null;
        var record = await Visible().FirstOrDefaultAsync(d => d.Id == recordId, cancellationToken);
        return record is null ? null : AdminQueryExtensions.Preview(record.Nombre, null,
            new DeleteImpact("Personas que se quedan sin departamento", await dbContext.Users.CountAsync(u => u.DepartamentoId == recordId, cancellationToken), "unlink"));
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        var record = await RequireAsync(id, cancellationToken);
        foreach (var user in await dbContext.Users.Where(u => u.DepartamentoId == record.Id).ToListAsync(cancellationToken))
            user.DepartamentoId = null;
        dbContext.Departments.Remove(record);
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
