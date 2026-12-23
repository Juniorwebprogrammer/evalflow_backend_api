using System.Text.Json;
using evalflow_backend_api.Domain.Entities;
using evalflow_backend_api.Features.AdminApi.Access;
using evalflow_backend_api.Infrastructure.Database;

namespace evalflow_backend_api.Features.AdminApi.Security;

/// <summary>
/// Writes the audit log with its own DbContext, so a change that failed halfway can't be saved along with its entry.
/// </summary>
public class AdminAuditLog(IServiceScopeFactory scopes, ILogger<AdminAuditLog> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Runs a change leaving it in the log: the entry is written first (if it can't be, the change doesn't happen) and
    /// then marked with how it ended. idOf: the id of what was created, when it isn't known before.
    /// </summary>
    public async Task<T> RunAsync<T>(AdminCaller caller, string requestId, string operation, string resource, string? recordId,
        object? detail, Func<Task<T>> change, Func<T, string>? idOf = null, CancellationToken cancellationToken = default)
    {
        var entry = new AdminAuditEntry
        {
            Sub = Cut(caller.Sub, 64)!, Email = Cut(caller.Email, 254), RequestId = Cut(requestId, 100)!, Operation = operation,
            Resource = Cut(resource, 40)!, RecordId = Cut(recordId, 40), Outcome = "pending",
            Detail = detail is null ? null : JsonSerializer.Serialize(detail, Json),
        };
        await SaveAsync(db => db.AdminAuditEntries.Add(entry), cancellationToken);

        T result;
        try
        {
            result = await change();
        }
        catch
        {
            await CloseAsync(entry, "failed", recordId);
            throw;
        }
        await CloseAsync(entry, "ok", idOf is null ? recordId : idOf(result));
        return result;
    }

    // The change is already done (or failed for its own reasons): not being able to close the entry doesn't change
    // the answer. Not cancellable: the caller going away mustn't leave it as pending.
    private async Task CloseAsync(AdminAuditEntry entry, string outcome, string? recordId)
    {
        try
        {
            entry.Outcome = outcome;
            entry.RecordId = Cut(recordId, 40);
            await SaveAsync(db => db.AdminAuditEntries.Update(entry), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[admin-api] {RequestId} the audit entry couldn't be closed", entry.RequestId);
        }
    }

    private async Task SaveAsync(Action<AppDbContext> change, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        change(db);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string? Cut(string? value, int max) => value is null || value.Length <= max ? value : value[..max];
}
