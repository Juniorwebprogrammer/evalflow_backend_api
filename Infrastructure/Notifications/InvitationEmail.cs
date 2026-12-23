using evalflow_backend_api.Domain.Entities;
using evalflow_backend_api.Infrastructure.Frontend;

namespace evalflow_backend_api.Infrastructure.Notifications;

/// <summary>The email that invites someone to a company, with the link to accept (user.TokenInvitacion).</summary>
public static class InvitationEmail
{
    public static async Task SendAsync(IEmailService emailService, FrontendSettings frontend, User user, string companyName,
        CancellationToken cancellationToken)
    {
        var templatePath = Path.Combine(Directory.GetCurrentDirectory(), "Infrastructure", "Notifications", "Templates", "InviteEmail.html");
        var inviteLink = frontend.BuildLink($"accept-invite?token={user.TokenInvitacion}");

        var emailBody = File.Exists(templatePath)
            ? (await File.ReadAllTextAsync(templatePath, cancellationToken))
                .Replace("{{UserNombre}}", user.Nombre)
                .Replace("{{CompanyNombre}}", companyName)
                .Replace("{{UserEmail}}", user.Email)
                .Replace("{{InviteLink}}", inviteLink)
            : $"<h1>Hola {user.Nombre},</h1><p>Te han invitado a unirte a <b>{companyName}</b> en EvalFlow.</p><p>Haz clic <a href='{inviteLink}'>aquí</a> para aceptar la invitación y entra con tu cuenta de Vexxen usando {user.Email}.</p>";

        await emailService.SendEmailAsync(user.Email, $"Invitación a unirte a {companyName} en Evalflow", emailBody, cancellationToken);
    }
}
