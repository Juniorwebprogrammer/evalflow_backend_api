using evalflow_backend_api.Features.AdminApi.Access;
using evalflow_backend_api.Features.AdminApi.Contract;
using evalflow_backend_api.Infrastructure.Plans;
using Microsoft.EntityFrameworkCore;

namespace evalflow_backend_api.Features.AdminApi.Resources;

public sealed record AdminListResult(IReadOnlyList<object> Items, int Total);

/// <summary>
/// A resource of the Admin API (companies, users…): its descriptor for the manifest, its list (the query already
/// validated against the descriptor), its detail, its actions and its edit. Items are records serialized in camelCase with the
/// keys of the descriptor's fields, plus id. Never secrets: no tokens, API keys, password hashes or encrypted data.
/// </summary>
public interface IAdminResource
{
    /// <summary>With its actions and edit; the manifest drops them for callers that can't write.</summary>
    ResourceDescriptor Descriptor { get; }

    Task<AdminListResult> ListAsync(AdminListQuery query, CancellationToken cancellationToken);

    /// <summary>Null when the id doesn't exist (or isn't visible through the Admin API).</summary>
    Task<object?> GetAsync(string id, CancellationToken cancellationToken);

    /// <summary>Runs an action declared in the descriptor, with its inputs already validated. Returns the updated item.</summary>
    Task<object> RunActionAsync(string action, string id, IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken) =>
        throw AdminApiException.NotFound($"{Descriptor.Key} has no action {action}");

    /// <summary>
    /// Applies the fields of PATCH /{resource}/{id}, already validated against Descriptor.Edit (only the ones given;
    /// null empties an optional one). 404 if the record doesn't exist, 409 if the change breaks a rule. Returns the
    /// updated item.
    /// </summary>
    Task<object> EditAsync(string id, IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken) =>
        throw AdminApiException.NotFound($"{Descriptor.Key} can't be edited");

    /// <summary>Creates a record from values already validated against Descriptor.Create. Returns its id.</summary>
    Task<string> CreateAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken) =>
        throw new AdminApiException(StatusCodes.Status405MethodNotAllowed, AdminProblemCodes.MethodNotAllowed, $"{Descriptor.Key} can't be created");

    /// <summary>What deleting it would take with it, and whether it can be done. Null when it doesn't exist.</summary>
    Task<DeletePreview?> PreviewDeleteAsync(string id, AdminCaller caller, CancellationToken cancellationToken) =>
        throw new AdminApiException(StatusCodes.Status405MethodNotAllowed, AdminProblemCodes.MethodNotAllowed, $"{Descriptor.Key} can't be deleted");

    /// <summary>Deletes it, all or nothing. Only called after an allowed and confirmed preview.</summary>
    Task DeleteAsync(string id, CancellationToken cancellationToken) =>
        throw new AdminApiException(StatusCodes.Status405MethodNotAllowed, AdminProblemCodes.MethodNotAllowed, $"{Descriptor.Key} can't be deleted");
}

/// <summary>Every resource, in manifest order.</summary>
public class AdminResourceCatalog(IEnumerable<IAdminResource> resources)
{
    public IReadOnlyList<IAdminResource> All { get; } = resources.ToList();

    public IAdminResource Require(string key) =>
        All.FirstOrDefault(r => r.Descriptor.Key == key) ?? throw AdminApiException.NotFound($"Unknown resource {key}");
}

internal static class AdminQueryExtensions
{
    /// <summary>Integer ids travel as strings; anything else simply doesn't exist.</summary>
    public static int? ParseId(string id) =>
        int.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : null;

    /// <summary>A ref filter's id. Not an id → 400 invalid_query (an invalid value is never ignored).</summary>
    public static int RefId(RefFilterValue filter) =>
        ParseId(filter.Value) ?? throw AdminApiException.InvalidQuery($"Invalid id for {filter.Key}", [new(filter.Key, "Must be a numeric id")]);

    /// <summary>The id of a ref input. Not an id → 400 on that field.</summary>
    public static int InputId(IReadOnlyDictionary<string, object?> values, string key) =>
        ParseId((string)values[key]!) ?? throw AdminApiException.InvalidInput($"Invalid {key}", [new(key, "Unknown record")]);

    public static int? OptionalId(IReadOnlyDictionary<string, object?> values, string key) =>
        values.GetValueOrDefault(key) is null ? null : InputId(values, key);

    public static string? Text(IReadOnlyDictionary<string, object?> values, string key) => (string?)values.GetValueOrDefault(key);

    /// <summary>A client company (never the internal one of the administrators) named by a ref input.</summary>
    public static async Task<Domain.Entities.Company> RequireCompanyAsync(Infrastructure.Database.AppDbContext db,
        IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
    {
        var id = InputId(values, "company");
        return await db.Companies.FirstOrDefaultAsync(c => c.Id == id
                   && c.IdentificationId != Features.Admin.CreateAdministrator.CreateAdministratorCommand.InternalCompanyId, cancellationToken)
               ?? throw AdminApiException.InvalidInput("Unknown company", [new("company", "Unknown company")]);
    }

    /// <summary>
    /// A change that counts against the company's plan: checked and run under the company's lock, as the app does.
    /// The limit is a 409 with the plan's message.
    /// </summary>
    public static async Task WithPlanLimitAsync(this IPlanLimitService limits, int companyId, PlanLimit? limit, Func<CancellationToken, Task> change,
        CancellationToken cancellationToken, int? year = null, int? excludeCycleId = null)
    {
        var error = await limits.RunExclusiveAsync(companyId, async ct =>
        {
            if (limit is { } value)
            {
                var reached = await limits.CheckAsync(companyId, value, ct, year: year, excludeCycleId: excludeCycleId);
                if (reached is not null) return reached;
            }
            await change(ct);
            return (IResult?)null;
        }, cancellationToken);
        if (error is not null)
        {
            var message = (error as IValueHttpResult)?.Value is PlanLimitError plan ? plan.Message : "The company's plan doesn't allow it";
            throw AdminApiException.Conflict(message);
        }
    }

    /// <summary>A preview with only the lines that have something.</summary>
    public static DeletePreview Preview(string confirmText, string? reason, params DeleteImpact[] impact) =>
        new(reason is null, reason, confirmText, impact.Where(i => i.Count > 0).ToList());

    public static IQueryable<T> Page<T>(this IQueryable<T> source, AdminListQuery query) =>
        query.Skip is { } skip ? source.Skip(skip).Take(query.PageSize) : source.Take(0);
}
