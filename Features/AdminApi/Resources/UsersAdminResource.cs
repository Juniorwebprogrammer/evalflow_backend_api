using System.Linq.Expressions;
using evalflow_backend_api.Domain.Constants;
using evalflow_backend_api.Domain.Entities;
using evalflow_backend_api.Features.Admin.CreateAdministrator;
using evalflow_backend_api.Features.AdminApi.Access;
using evalflow_backend_api.Features.AdminApi.Contract;
using evalflow_backend_api.Infrastructure.Database;
using evalflow_backend_api.Infrastructure.Frontend;
using evalflow_backend_api.Infrastructure.Notifications;
using evalflow_backend_api.Infrastructure.Plans;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace evalflow_backend_api.Features.AdminApi.Resources;

public sealed record UserAdminItem(
    string Id,
    string Email,
    string Name,
    AdminRef Company,
    string Role,
    string Status,
    string CreatedAt,
    string? UpdatedAt,
    AdminRef? Department,
    AdminRef? JobPosition,
    AdminRef? Superior,
    string? VexxenUserId,
    string? InvitationExpiresAt);

/// <summary>
/// The people of the client companies (the administrators, in the internal company, are left out). Status: active
/// (signed in with Vexxen), invited (the invitation hasn't been accepted yet) or inactive (disabled by the company).
/// The invitation token is never returned, only when it expires. Create: invites someone. Edit: the role within the
/// company (see <see cref="EditAsync"/> for its rules), department, job position and superior. Delete: only someone
/// with no evaluation history; otherwise they're deactivated.
/// </summary>
public class UsersAdminResource(
    AppDbContext dbContext,
    IPlanLimitService companyLock,
    IEmailService emailService,
    IOptions<FrontendSettings> frontendSettings) : IAdminResource
{
    public const string Key = "users";

    /// <summary>Contract value (snake_case) → the role as EvalFlow stores it.</summary>
    private static readonly Dictionary<string, string> RoleValues = new()
    {
        ["owner"] = AppRoles.Owner,
        ["rrhh"] = AppRoles.Rrhh,
        ["superior"] = AppRoles.Superior,
        ["employee"] = AppRoles.Employee,
    };

    public static readonly IReadOnlyList<EnumOption> RoleOptions =
    [
        new("owner", "Propietario", "info"),
        new("rrhh", "RRHH", "info"),
        new("superior", "Responsable", "neutral"),
        new("employee", "Empleado", "neutral"),
    ];

    public static readonly IReadOnlyList<EnumOption> StatusOptions =
    [
        new("active", "Activo", "success"),
        new("invited", "Invitación pendiente", "warning"),
        new("inactive", "Desactivado", "neutral"),
    ];

    // Static fields initialise in order: these go before Definition, which uses them.
    private static readonly IReadOnlyList<EnumOption> PlainRoles = RoleOptions.Select(o => o with { Tone = null }).ToList();

    private static ActionInputDescriptor CompanyInput =>
        new("company", "Empresa", FieldTypes.Ref, true) { Ref = new InputRef(CompaniesAdminResource.Key) };

    // Only what belongs to the person's company is offered.
    private static ActionInputDescriptor RefInput(string key, string label, string resource) =>
        new(key, label, FieldTypes.Ref, false) { Ref = new InputRef(resource) { Scope = new Dictionary<string, string> { ["company"] = "company" } } };

    public static readonly ResourceDescriptor Definition = new(
        Key,
        "Usuarios",
        "Usuario",
        "Clientes",
        "Las personas de las empresas cliente. Entran con su cuenta de Vexxen.",
        [
            new("email", "Email", FieldTypes.Email),
            new("name", "Nombre", FieldTypes.String),
            new("company", "Empresa", FieldTypes.Ref) { Ref = new RefTarget(CompaniesAdminResource.Key) },
            new("role", "Rol", FieldTypes.Enum) { Enum = RoleOptions },
            new("status", "Estado", FieldTypes.Enum) { Enum = StatusOptions },
            new("createdAt", "Alta", FieldTypes.DateTime),
            new("updatedAt", "Actualizado", FieldTypes.DateTime) { Nullable = true },
            new("department", "Departamento", FieldTypes.Ref) { Ref = new RefTarget(DepartmentsAdminResource.Key), Nullable = true },
            new("jobPosition", "Puesto", FieldTypes.Ref) { Ref = new RefTarget(JobPositionsAdminResource.Key), Nullable = true },
            new("superior", "Responsable", FieldTypes.Ref) { Ref = new RefTarget(Key), Nullable = true },
            new("vexxenUserId", "Cuenta de Vexxen", FieldTypes.String) { Nullable = true },
            new("invitationExpiresAt", "Caduca la invitación", FieldTypes.DateTime) { Nullable = true },
        ],
        new ListDescriptor(
            ["email", "name", "company", "role", "status", "createdAt"],
            "-createdAt",
            ["createdAt", "email", "name"],
            new SearchDescriptor("Email o nombre"),
            [
                new("role", "Rol", FilterTypes.Enum) { Multiple = true },
                new("status", "Estado", FilterTypes.Enum) { Multiple = true },
                new("company", "Empresa", FilterTypes.Ref) { Ref = new RefTarget(CompaniesAdminResource.Key) },
                new("createdAt", "Alta", FilterTypes.DateRange),
            ]),
        true,
        [],
        [
            new ActionDescriptor("resend-invitation", "Reenviar invitación", "Le llega un enlace nuevo, válido 7 días.",
                "Se envía un email a esta persona.", "default", []) { AppliesTo = new ActionAppliesTo("status", ["invited"]) },
            new ActionDescriptor("deactivate", "Desactivar", "No podrá entrar en EvalFlow. Sus evaluaciones se conservan.",
                "Dejará de poder entrar en EvalFlow.", "danger", []) { AppliesTo = new ActionAppliesTo("status", ["active", "invited"]) },
            new ActionDescriptor("activate", "Activar", "Vuelve a poder entrar. Ocupa una plaza del plan.", null, "default", [])
                { AppliesTo = new ActionAppliesTo("status", ["inactive"]) },
        ])
    {
        TitleField = "email",
        Create = new CreateDescriptor("Le llega un email con la invitación.",
        [
            CompanyInput,
            new ActionInputDescriptor("email", "Email", FieldTypes.String, true) { MaxLength = 60 },
            new ActionInputDescriptor("firstName", "Nombre", FieldTypes.String, true) { MaxLength = 40 },
            new ActionInputDescriptor("lastName", "Apellidos", FieldTypes.String, true) { MaxLength = 40 },
            new ActionInputDescriptor("role", "Rol", FieldTypes.Enum, true) { Enum = PlainRoles, Default = new InputDefault { Value = "employee" } },
        ]),
        Delete = new DeleteDescriptor("Solo se puede con quien no tiene evaluaciones. No se puede deshacer."),
        // Not the name or the email: Vexxen owns them and EvalFlow copies them again on every sign-in and session
        // refresh, so an edit here would be undone within the hour. Not the company either (it would take the person's
        // evaluations to another tenant). Never Administrator: it isn't an option, and administrators aren't listed.
        Edit = new EditDescriptor(
            "El nuevo rol se aplica cuando la persona renueve su sesión de EvalFlow (como mucho, en una hora).",
            [
                new ActionInputDescriptor("role", "Rol", FieldTypes.Enum, true) { Enum = PlainRoles },
                RefInput("department", "Departamento", DepartmentsAdminResource.Key),
                RefInput("jobPosition", "Puesto", JobPositionsAdminResource.Key),
                RefInput("superior", "Responsable", Key),
            ]),
    };

    public ResourceDescriptor Descriptor => Definition;

    public static IQueryable<User> Visible(AppDbContext db) =>
        db.Users.AsNoTracking().Where(u => u.Empresa!.IdentificationId != CreateAdministratorCommand.InternalCompanyId);

    public static string RoleValue(string role) =>
        RoleValues.FirstOrDefault(r => r.Value == role).Key ?? role.ToLowerInvariant();

    public static string StatusValue(bool active, string? vexxenUserId) =>
        !active ? "inactive" : vexxenUserId is null ? "invited" : "active";

    private static readonly Expression<Func<User, UserAdminItem>> ToItem = u => new UserAdminItem(
        u.Id.ToString(),
        u.Email,
        u.Nombre + " " + u.Apellidos,
        new AdminRef(u.EmpresaID.ToString(), u.Empresa!.Nombre),
        RoleValue(u.Rol),
        StatusValue(u.Activo, u.VexxenUserId),
        AdminFormat.DateTime(u.FechaCreacion),
        AdminFormat.DateTime(u.FechaActualizacion),
        u.Departamento != null ? new AdminRef(u.Departamento.Id.ToString(), u.Departamento.Nombre) : null,
        u.Cargo != null ? new AdminRef(u.Cargo.Id.ToString(), u.Cargo.Nombre) : null,
        u.Superior != null ? new AdminRef(u.Superior.Id.ToString(), u.Superior.Nombre + " " + u.Superior.Apellidos) : null,
        u.VexxenUserId,
        u.VexxenUserId == null ? AdminFormat.DateTime(u.TokenInvitacionExpiracion) : null);

    public async Task<AdminListResult> ListAsync(AdminListQuery query, CancellationToken cancellationToken)
    {
        var users = Visible(dbContext);

        if (query.Q is { } q)
        {
            var term = q.ToLowerInvariant();
            users = users.Where(u => u.Email.ToLower().Contains(term) || (u.Nombre + " " + u.Apellidos).ToLower().Contains(term));
        }
        if (query.Filter<EnumFilterValue>("role") is { } role)
        {
            var roles = role.Values.Select(v => RoleValues[v]).ToList();
            users = users.Where(u => roles.Contains(u.Rol));
        }
        if (query.Filter<EnumFilterValue>("status") is { } status)
        {
            var active = status.Values.Contains("active");
            var invited = status.Values.Contains("invited");
            var inactive = status.Values.Contains("inactive");
            users = users.Where(u => (active && u.Activo && u.VexxenUserId != null)
                                     || (invited && u.Activo && u.VexxenUserId == null)
                                     || (inactive && !u.Activo));
        }
        if (query.Filter<RefFilterValue>("company") is { } company)
        {
            var companyId = AdminQueryExtensions.RefId(company);
            users = users.Where(u => u.EmpresaID == companyId);
        }
        if (query.Filter<DateRangeFilterValue>("createdAt") is { } createdAt)
        {
            if (createdAt.From is { } from) users = users.Where(u => u.FechaCreacion >= from);
            if (createdAt.To is { } to) users = users.Where(u => u.FechaCreacion <= to);
        }

        var total = await users.CountAsync(cancellationToken);
        var sorted = (query.Sort.Key, query.Sort.Descending) switch
        {
            ("email", false) => users.OrderBy(u => u.Email).ThenBy(u => u.Id),
            ("email", true) => users.OrderByDescending(u => u.Email).ThenByDescending(u => u.Id),
            ("name", false) => users.OrderBy(u => u.Nombre).ThenBy(u => u.Apellidos).ThenBy(u => u.Id),
            ("name", true) => users.OrderByDescending(u => u.Nombre).ThenByDescending(u => u.Apellidos).ThenByDescending(u => u.Id),
            (_, false) => users.OrderBy(u => u.FechaCreacion).ThenBy(u => u.Id),
            (_, true) => users.OrderByDescending(u => u.FechaCreacion).ThenByDescending(u => u.Id),
        };
        var items = await sorted.Page(query).Select(ToItem).ToListAsync(cancellationToken);
        return new AdminListResult(items, total);
    }

    public async Task<object?> GetAsync(string id, CancellationToken cancellationToken)
    {
        if (AdminQueryExtensions.ParseId(id) is not { } userId) return null;
        return await Visible(dbContext).Where(u => u.Id == userId).Select(ToItem).FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Changes the role within the company. A company never runs out of Owners (409): its billing user (who pays the
    /// subscription in Vexxen) stays Owner, since transferring the subscription is what hands the company over, and an
    /// Owner can't be demoted if no other active Owner is left. Administrator is never set nor taken away here. Runs
    /// under the company's lock, so two demotions at once can't leave it without Owners.
    /// </summary>
    public async Task<object> EditAsync(string id, IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken)
    {
        var userId = AdminQueryExtensions.ParseId(id) ?? throw AdminApiException.NotFound($"{Key}/{id} doesn't exist");
        var target = await Visible(dbContext)
            .Where(u => u.Id == userId)
            .Select(u => new { u.EmpresaID })
            .FirstOrDefaultAsync(cancellationToken) ?? throw AdminApiException.NotFound($"{Key}/{id} doesn't exist");

        await companyLock.RunExclusiveAsync(target.EmpresaID, async ct =>
        {
            var user = await dbContext.Users.Include(u => u.Empresa).FirstAsync(u => u.Id == userId, ct);
            foreach (var (field, value) in changes)
            {
                switch (field)
                {
                    case "role": await ChangeRoleAsync(user, (string)value!, ct); break;
                    case "department":
                        user.DepartamentoId = await SameCompanyAsync(dbContext.Departments.Select(d => new { d.Id, d.EmpresaID }), field, value, user, ct);
                        break;
                    case "jobPosition":
                        user.CargoId = await SameCompanyAsync(dbContext.JobPositions.Select(j => new { j.Id, j.EmpresaID }), field, value, user, ct);
                        break;
                    case "superior":
                        user.SuperiorId = await SameCompanyAsync(dbContext.Users.Where(u => u.Id != user.Id).Select(u => new { u.Id, u.EmpresaID }),
                            field, value, user, ct);
                        break;
                    default: throw AdminApiException.InvalidInput($"{field} isn't editable", [new(field, "Not editable")]);
                }
            }
            user.FechaActualizacion = DateTime.UtcNow;
            await dbContext.SaveChangesAsync(ct);
            return null;
        }, cancellationToken);

        return await GetAsync(id, cancellationToken) ?? throw AdminApiException.NotFound($"{Key}/{id} doesn't exist");
    }

    private async Task ChangeRoleAsync(User user, string value, CancellationToken cancellationToken)
    {
        var role = RoleValues.GetValueOrDefault(value)
                   ?? throw AdminApiException.InvalidInput($"Invalid role {value}", [new("role", $"Invalid option: {value}")]);
        if (user.Rol == AppRoles.Administrator)
            throw AdminApiException.Conflict("An EvalFlow administrator's role can't be changed from here.");
        if (user.Rol == role) return;

        if (user.Rol == AppRoles.Owner)
        {
            var billing = user.Empresa!.BillingVexxenUserId;
            if (billing is not null && user.VexxenUserId == billing)
            {
                throw AdminApiException.Conflict(
                    "This person pays the company's EvalFlow subscription: they stay Owner. Transfer the subscription in Vexxen to hand the company over.");
            }

            // Active: enabled and signed in with Vexxen (an invitation nobody has accepted doesn't run anything). A
            // disabled or invited Owner can always be demoted: that doesn't take an active Owner away.
            var isActiveOwner = user.Activo && user.VexxenUserId is not null;
            if (isActiveOwner && !await dbContext.Users.AnyAsync(u => u.EmpresaID == user.EmpresaID && u.Id != user.Id
                                                                  && u.Rol == AppRoles.Owner && u.Activo && u.VexxenUserId != null, cancellationToken))
            {
                throw AdminApiException.Conflict("The company would be left without an active Owner: make someone else Owner first.");
            }
        }

        user.Rol = role;
        user.FechaActualizacion = DateTime.UtcNow;
    }

    // A department, position or superior has to exist in the person's own company. Null empties it.
    private static async Task<int?> SameCompanyAsync<T>(IQueryable<T> records, string field, object? value, User user,
        CancellationToken cancellationToken) where T : class
    {
        if (value is null) return null;
        var id = AdminQueryExtensions.ParseId((string)value);
        var found = id is { } wanted && await records.AnyAsync(
            r => EF.Property<int>(r, "Id") == wanted && EF.Property<int>(r, "EmpresaID") == user.EmpresaID, cancellationToken);
        return found ? id : throw AdminApiException.InvalidInput($"Unknown {field}", [new(field, "Not a record of this company")]);
    }

    public async Task<string> CreateAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
    {
        var company = await AdminQueryExtensions.RequireCompanyAsync(dbContext, values, cancellationToken);
        var email = AdminQueryExtensions.Text(values, "email")!.ToLowerInvariant();
        if (!System.Net.Mail.MailAddress.TryCreate(email, out _))
            throw AdminApiException.InvalidInput("Invalid email", [new("email", "Not a valid email")]);
        if (await dbContext.Users.AnyAsync(u => u.Email.ToLower() == email, cancellationToken))
            throw AdminApiException.Conflict("There's already a user with that email.");

        var user = new User
        {
            Nombre = AdminQueryExtensions.Text(values, "firstName")!,
            Apellidos = AdminQueryExtensions.Text(values, "lastName")!,
            Email = email,
            Rol = RoleValues[AdminQueryExtensions.Text(values, "role")!],
            EmpresaID = company.Id,
        };
        NewInvitation(user);
        await companyLock.WithPlanLimitAsync(company.Id, PlanLimit.Employees, async ct =>
        {
            dbContext.Users.Add(user);
            await dbContext.SaveChangesAsync(ct);
        }, cancellationToken);
        await InvitationEmail.SendAsync(emailService, frontendSettings.Value, user, company.Nombre, cancellationToken);
        return user.Id.ToString();
    }

    private static void NewInvitation(User user)
    {
        user.TokenInvitacion = Guid.NewGuid().ToString();
        user.TokenInvitacionExpiracion = DateTime.UtcNow.AddDays(7);
    }

    private async Task<User> RequireAsync(string id, CancellationToken cancellationToken)
    {
        var userId = AdminQueryExtensions.ParseId(id);
        return await dbContext.Users.Include(u => u.Empresa)
                   .FirstOrDefaultAsync(u => u.Id == userId && u.Empresa!.IdentificationId != CreateAdministratorCommand.InternalCompanyId,
                       cancellationToken)
               ?? throw AdminApiException.NotFound($"{Key}/{id} doesn't exist");
    }

    /// <summary>Why this person has to stay active, or null: who pays the subscription and the last active Owner.</summary>
    private async Task<string?> MustStayAsync(User user, CancellationToken cancellationToken)
    {
        if (user.Empresa!.BillingVexxenUserId is { } billing && user.VexxenUserId == billing)
            return "This person pays the company's EvalFlow subscription. Transfer it in Vexxen first.";
        if (user.Rol == AppRoles.Owner && user.Activo && user.VexxenUserId is not null
            && !await dbContext.Users.AnyAsync(u => u.EmpresaID == user.EmpresaID && u.Id != user.Id && u.Rol == AppRoles.Owner
                                                    && u.Activo && u.VexxenUserId != null, cancellationToken))
            return "The company would be left without an active Owner: make someone else Owner first.";
        return null;
    }

    public async Task<object> RunActionAsync(string action, string id, IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken)
    {
        var user = await RequireAsync(id, cancellationToken);
        switch (action)
        {
            case "resend-invitation":
                if (user.VexxenUserId is not null || !user.Activo)
                    throw AdminApiException.Conflict("Only a pending invitation can be sent again.");
                NewInvitation(user);
                await dbContext.SaveChangesAsync(cancellationToken);
                await InvitationEmail.SendAsync(emailService, frontendSettings.Value, user, user.Empresa!.Nombre, cancellationToken);
                break;
            case "deactivate":
            case "activate":
                var active = action == "activate";
                // Reactivating takes a seat again; deactivating only needs that nobody essential goes.
                await companyLock.WithPlanLimitAsync(user.EmpresaID, active ? PlanLimit.Employees : null, async ct =>
                {
                    if (!active && await MustStayAsync(user, ct) is { } reason) throw AdminApiException.Conflict(reason);
                    user.Activo = active;
                    user.FechaActualizacion = DateTime.UtcNow;
                    await dbContext.SaveChangesAsync(ct);
                }, cancellationToken);
                break;
            default:
                throw AdminApiException.NotFound($"{Key} has no action {action}");
        }
        return await GetAsync(id, cancellationToken) ?? throw AdminApiException.NotFound($"{Key}/{id} doesn't exist");
    }

    public async Task<DeletePreview?> PreviewDeleteAsync(string id, AdminCaller caller, CancellationToken cancellationToken)
    {
        if (AdminQueryExtensions.ParseId(id) is not { } userId) return null;
        var user = await dbContext.Users.Include(u => u.Empresa)
            .FirstOrDefaultAsync(u => u.Id == userId && u.Empresa!.IdentificationId != CreateAdministratorCommand.InternalCompanyId,
                cancellationToken);
        if (user is null) return null;

        var history = await dbContext.EvaluationSubmissions.AnyAsync(s => s.EvaluatedUserId == userId || s.RespondentUserId == userId, cancellationToken)
                      || await dbContext.EvaluationResults.AnyAsync(r => r.EvaluatedUserId == userId || r.CompletedByUserId == userId, cancellationToken)
                      || await dbContext.ClarificationRequests.AnyAsync(c => c.EvaluatedUserId == userId || c.ManagerUserId == userId
                                                                             || c.RequestedByUserId == userId, cancellationToken)
                      || await dbContext.DiscrepancyAcceptances.AnyAsync(a => a.EvaluatedUserId == userId || a.AcceptedByUserId == userId, cancellationToken)
                      || await dbContext.AiEvaluationAnalyses.AnyAsync(a => a.EvaluatedUserId == userId || a.RequestedByUserId == userId, cancellationToken);
        var reason = await MustStayAsync(user, cancellationToken)
                     ?? (history ? "They have evaluations: deactivate them instead, so nothing is lost." : null);

        return AdminQueryExtensions.Preview(user.Email, reason,
            new DeleteImpact("Personas que se quedan sin responsable", await dbContext.Users.CountAsync(u => u.SuperiorId == userId, cancellationToken), "unlink"));
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        var user = await RequireAsync(id, cancellationToken);
        foreach (var report in await dbContext.Users.Where(u => u.SuperiorId == user.Id).ToListAsync(cancellationToken))
            report.SuperiorId = null;
        dbContext.Users.Remove(user);
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
