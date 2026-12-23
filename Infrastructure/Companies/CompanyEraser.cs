using evalflow_backend_api.Domain.Entities;
using evalflow_backend_api.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;

namespace evalflow_backend_api.Infrastructure.Companies;

/// <summary>
/// Removes a company and everything it owns, in one save (all or nothing). Used by the Owner from the app and from
/// Vexxen Administrator. The Vexxen subscription isn't touched: the billing user cancels it from their dashboard.
/// </summary>
public static class CompanyEraser
{
    public static async Task EraseAsync(AppDbContext db, Company company, CancellationToken cancellationToken)
    {
        var userIds = await db.Users.Where(u => u.EmpresaID == company.Id).Select(u => u.Id).ToListAsync(cancellationToken);
        var cycleIds = await db.EvaluationCycles.Where(c => c.EmpresaID == company.Id).Select(c => c.Id).ToListAsync(cancellationToken);

        // What points at its users or cycles without a cascade in the database goes first.
        db.AiEvaluationAnalyses.RemoveRange(await db.AiEvaluationAnalyses
            .Where(a => a.EmpresaID == company.Id)
            .ToListAsync(cancellationToken));
        db.EvaluationResults.RemoveRange(await db.EvaluationResults
            .Where(r => cycleIds.Contains(r.EvaluationCycleId)
                || userIds.Contains(r.EvaluatedUserId)
                || userIds.Contains(r.CompletedByUserId))
            .ToListAsync(cancellationToken));
        db.DiscrepancyAcceptances.RemoveRange(await db.DiscrepancyAcceptances
            .Where(a => cycleIds.Contains(a.EvaluationCycleId)
                || userIds.Contains(a.EvaluatedUserId)
                || userIds.Contains(a.AcceptedByUserId))
            .ToListAsync(cancellationToken));
        db.ClarificationRequests.RemoveRange(await db.ClarificationRequests
            .Where(c => cycleIds.Contains(c.EvaluationCycleId)
                || userIds.Contains(c.EvaluatedUserId)
                || userIds.Contains(c.ManagerUserId)
                || userIds.Contains(c.RequestedByUserId))
            .ToListAsync(cancellationToken));
        db.EvaluationSubmissions.RemoveRange(await db.EvaluationSubmissions
            .Where(s => cycleIds.Contains(s.EvaluationCycleId)
                || userIds.Contains(s.EvaluatedUserId)
                || userIds.Contains(s.RespondentUserId))
            .ToListAsync(cancellationToken));
        db.Users.RemoveRange(await db.Users.Where(u => u.EmpresaID == company.Id).ToListAsync(cancellationToken));

        db.Companies.Remove(company);
        await db.SaveChangesAsync(cancellationToken);
    }
}
