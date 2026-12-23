using evalflow_backend_api.Infrastructure.Plans;
using evalflow_backend_api.Domain.Constants;
using evalflow_backend_api.Domain.Entities;
using evalflow_backend_api.Infrastructure.Database;
using evalflow_backend_api.Infrastructure.Frontend;
using evalflow_backend_api.Infrastructure.Notifications;
using evalflow_backend_api.Infrastructure.Security;
using evalflow_backend_api.Infrastructure.Security.CurrentUserService;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace evalflow_backend_api.Features.Team.InviteEmployee;

public class InviteEmployeeHandler(AppDbContext dbContext, ICurrentUserService currentUser, IEmailService emailService, IOptions<FrontendSettings> frontendSettings, IPlanLimitService planLimits) 
    : IRequestHandler<InviteEmployeeRecord, IResult>
{
    public async Task<IResult> Handle(InviteEmployeeRecord request, CancellationToken cancellationToken)
    {
        var tenantId = currentUser.GetIdentificationId();
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return Results.Unauthorized();
        }
        
        var validationError = await ValidateRequestAsync(request, cancellationToken);
        if (validationError is not null) return validationError;
        
        var company = await dbContext.Companies
            .FirstOrDefaultAsync(c => c.IdentificationId == tenantId, cancellationToken);

        if (company is null) return Results.NotFound("La empresa asociada al token no existe.");

        var newEmployee = CreateEmployee(request, company);
        // Check + insert under the company's plan lock, so concurrent invitations can't overshoot.
        var limitError = await planLimits.RunExclusiveAsync(company.Id, async ct =>
        {
            var error = await planLimits.CheckAsync(company.Id, PlanLimit.Employees, ct);
            if (error is not null) return error;
            await SaveToDatabaseAsync(newEmployee, ct);
            return null;
        }, cancellationToken);
        if (limitError is not null) return limitError;

        // Outside the lock: the email can be slow and doesn't affect the count.
        await InvitationEmail.SendAsync(emailService, frontendSettings.Value, newEmployee, company.Nombre, cancellationToken);
        
        return GenerateSuccessResponse(newEmployee);
    }

    private async Task<IResult?> ValidateRequestAsync(InviteEmployeeRecord request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Email) || !request.Email.Contains("@"))
            return Results.BadRequest("El email no es válido.");
        
        var validRoles = new[] { AppRoles.Owner, AppRoles.Rrhh, AppRoles.Superior, AppRoles.Employee };
        if (!validRoles.Contains(request.Rol))
            return Results.BadRequest($"El rol '{request.Rol}' no es válido para este entorno.");
        
        var email = request.Email.Trim().ToLowerInvariant();
        var emailExists = await dbContext.Users.AnyAsync(u => u.Email.ToLower() == email, cancellationToken);
        if (emailExists)
            return Results.Conflict("Ya existe un usuario con este correo electrónico en el sistema.");

        return null;
    }

    // Sin cuenta de Vexxen todavía: se enlaza la primera vez que entra con Vexxen usando este email (ver
    // VexxenSessionService). Hasta entonces la invitación queda pendiente.
    private static User CreateEmployee(InviteEmployeeRecord request, Company company)
    {
        return new User
        {
            Nombre = request.Nombre,
            Apellidos = request.Apellidos,
            Email = request.Email.Trim().ToLowerInvariant(),
            Rol = request.Rol,
            Empresa = company,
            FechaCreacion = DateTime.UtcNow,
            TokenInvitacion = Guid.NewGuid().ToString(),
            TokenInvitacionExpiracion = DateTime.UtcNow.AddDays(7)
        };
    }

    private async Task SaveToDatabaseAsync(User user, CancellationToken cancellationToken)
    {
        dbContext.Users.Add(user);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private static IResult GenerateSuccessResponse(User user)
    {
        var responsePayload = new InviteEmployeeResponse(
            Message: "Empleado invitado y creado con éxito.",
            UserId: user.Id.ToString(),
            Email: user.Email,
            RolAsignado: user.Rol
        );

        return Results.Created($"/User/get/{user.Id}", responsePayload);
    }
}