using evalflow_backend_api.Domain.Entities;
using evalflow_backend_api.Infrastructure.Companies;
using evalflow_backend_api.Infrastructure.Database;
using evalflow_backend_api.Infrastructure.Security.CurrentUserService;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace evalflow_backend_api.Features.Companies.DeleteCompanies;

public class DeleteCompaniesHandler(AppDbContext dbContext, ICurrentUserService currentUserService) : IRequestHandler<DeleteCompaniesRecord, IResult>
{
    public async Task<IResult> Handle(DeleteCompaniesRecord request, CancellationToken cancellationToken)
    {
        var identificationId = currentUserService.GetIdentificationId();
        var userIdString = currentUserService.GetUserId();
        if (string.IsNullOrWhiteSpace(identificationId) || string.IsNullOrWhiteSpace(userIdString))
        {
            return Results.Unauthorized();
        }

        var user = await FetchUserAsync(userIdString, cancellationToken);
        if (user is null) return Results.Unauthorized();

        var company = await FetchCompanyAsync(identificationId, cancellationToken);
        if (company is null) return Results.NotFound("Company not found.");

        // Confirmed by typing the company name (there's no EvalFlow password any more).
        if (!string.Equals(request.CompanyName?.Trim(), company.Nombre, StringComparison.OrdinalIgnoreCase))
        {
            return Results.BadRequest(new { Code = "INVALID_CONFIRMATION", Message = "The company name doesn't match, canceled operation" });
        }
        
        await CompanyEraser.EraseAsync(dbContext, company, cancellationToken);

        // The Vexxen subscription isn't touched: the billing user cancels it from their Vexxen dashboard.
        return Results.Ok(new { Message = "Company deleted of the system" });
    }

    private async Task<User?> FetchUserAsync(string userIdString, CancellationToken cancellationToken)
    {
        if (int.TryParse(userIdString, out int userId))
        {
            return await dbContext.Users.FindAsync(new object[] { userId }, cancellationToken);
        }

        return null;
    }
    
    private async Task<Domain.Entities.Company?> FetchCompanyAsync(string tenantId, CancellationToken cancellationToken)
    {
        return await dbContext.Companies
            .FirstOrDefaultAsync(c => c.IdentificationId == tenantId, cancellationToken);
    }
}
