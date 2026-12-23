using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using evalflow_backend_api.Domain.Constants;
using evalflow_backend_api.Domain.Entities;
using evalflow_backend_api.Domain.Enums;
using evalflow_backend_api.Features.Admin.CreateAdministrator;
using evalflow_backend_api.Tests.Common;
using Microsoft.EntityFrameworkCore;

namespace evalflow_backend_api.Tests.Features.AdminApi;

/// <summary>Create and delete (contract §14) and the second lock (§15).</summary>
public class AdminApiManagementTests : IntegrationTestBase
{
    private HttpClient AdminClient(string token, string? key = VexxenAdminTokens.AdminKey)
    {
        var client = CreateClient(includeApiKey: false);
        client.DefaultRequestHeaders.Authorization = VexxenAdminTokens.Bearer(token);
        if (key is not null) client.DefaultRequestHeaders.Add("X-Admin-Key", key);
        return client;
    }

    private HttpClient Operator => AdminClient(VexxenAdminTokens.Operator());

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private async Task<(Company Acme, User Owner, User Report)> SeedAsync()
    {
        var acme = TestDataFactory.CreateCompany(identificationId: "acme", nombre: "Acme", planId: PlanCatalog.Professional,
            billingVexxenUserId: "vx-owner");
        var internalCompany = TestDataFactory.CreateCompany(identificationId: CreateAdministratorCommand.InternalCompanyId, nombre: "evalflow");
        var owner = TestDataFactory.CreateUser(acme, email: "owner@acme.com", rol: AppRoles.Owner, vexxenUserId: "vx-owner");
        var report = TestDataFactory.CreateUser(acme, email: "report@acme.com");
        report.VexxenUserId = null;
        await using var db = Factory.CreateDbContext();
        db.Companies.AddRange(acme, internalCompany);
        db.Users.AddRange(owner, report);
        await db.SaveChangesAsync();
        report.SuperiorId = owner.Id;
        db.Users.Update(report);
        await db.SaveChangesAsync();
        return (acme, owner, report);
    }

    private Task<HttpResponseMessage> Create(string resource, object values) =>
        Operator.PostAsJsonAsync($"/admin/v1/{resource}", new { values });

    private async Task<string> CreatedIdAsync(string resource, object values)
    {
        var response = await Create(resource, values);
        var body = await JsonAsync(response);
        response.StatusCode.Should().Be(HttpStatusCode.Created, body.ToString());
        return body.GetProperty("item").GetProperty("id").GetString()!;
    }

    private async Task<HttpResponseMessage> Delete(string path, string confirm)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, $"/admin/v1/{path}") { Content = JsonContent.Create(new { confirm }) };
        return await Operator.SendAsync(request);
    }

    private async Task<JsonElement> PreviewAsync(string path) => await JsonAsync(await Operator.GetAsync($"/admin/v1/{path}/delete-preview"));

    private async Task DeleteConfirmedAsync(string path)
    {
        var preview = await PreviewAsync(path);
        var response = await Delete(path, preview.GetProperty("confirmText").GetString()!);
        response.StatusCode.Should().Be(HttpStatusCode.OK, (await JsonAsync(response)).ToString());
    }

    [Fact]
    public async Task Manifest_Create_And_Delete_OnlyForWriters_AndEveryRefExists()
    {
        var manifest = await JsonAsync(await Operator.GetAsync("/admin/v1/manifest"));
        var resources = manifest.GetProperty("resources").EnumerateArray().ToList();
        var keys = resources.Select(r => r.GetProperty("key").GetString()).ToHashSet();
        foreach (var resource in resources)
        {
            var fields = resource.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("key").GetString()).ToHashSet();
            fields.Should().Contain(resource.GetProperty("titleField").GetString());
            foreach (var form in new[] { "create", "edit" })
            {
                if (!resource.TryGetProperty(form, out var declared)) continue;
                foreach (var input in declared.GetProperty("inputs").EnumerateArray())
                {
                    if (input.GetProperty("type").GetString() == "ref")
                        keys.Should().Contain(input.GetProperty("ref").GetProperty("resource").GetString());
                }
            }
        }

        var read = await JsonAsync(await AdminClient(VexxenAdminTokens.Viewer()).GetAsync("/admin/v1/manifest"));
        read.GetProperty("resources").EnumerateArray()
            .Select(r => r.EnumerateObject().Select(p => p.Name).ToList())
            .Should().OnlyContain(names => !names.Contains("create") && !names.Contains("delete"));
    }

    [Fact]
    public async Task EveryResource_Lists_And_OpensItsFirstRecord()
    {
        var (acme, _, _) = await SeedAsync();
        await CreatedIdAsync("departments", new { company = acme.Id.ToString(), name = "IT" });
        var manifest = await JsonAsync(await Operator.GetAsync("/admin/v1/manifest"));
        foreach (var resource in manifest.GetProperty("resources").EnumerateArray())
        {
            var key = resource.GetProperty("key").GetString();
            var list = await Operator.GetAsync($"/admin/v1/{key}?q=a");
            if (resource.GetProperty("list").TryGetProperty("search", out _))
                list.StatusCode.Should().Be(HttpStatusCode.OK, key);
            var all = await JsonAsync(await Operator.GetAsync($"/admin/v1/{key}"));
            foreach (var item in all.GetProperty("items").EnumerateArray().Take(1))
                (await Operator.GetAsync($"/admin/v1/{key}/{item.GetProperty("id").GetString()}")).StatusCode.Should().Be(HttpStatusCode.OK, key);
        }
    }

    [Fact]
    public async Task Invite_SendsTheEmail_AndTheUserCanBeAssignedAndDeactivated()
    {
        var (acme, owner, _) = await SeedAsync();
        var company = acme.Id.ToString();
        var department = await CreatedIdAsync("departments", new { company, name = "IT" });
        var id = await CreatedIdAsync("users", new { company, email = "New@acme.com", firstName = "Nia", lastName = "Gil", role = "employee" });

        Factory.FakeEmailService.SentEmails.Should().ContainSingle();
        (await Create("users", new { company, email = "new@acme.com", firstName = "A", lastName = "B", role = "employee" }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);

        var edit = await Operator.PatchAsJsonAsync($"/admin/v1/users/{id}", new { changes = new { department, superior = owner.Id.ToString() } });
        edit.StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonAsync(edit)).GetProperty("item").GetProperty("department").GetProperty("label").GetString().Should().Be("IT");

        var off = await Operator.PostAsJsonAsync($"/admin/v1/users/{id}/actions/deactivate", new { inputs = new { } });
        (await JsonAsync(off)).GetProperty("item").GetProperty("status").GetString().Should().Be("inactive");
    }

    [Fact]
    public async Task WhoPaysAndWhoHasEvaluations_CantBeRemoved()
    {
        var (acme, owner, report) = await SeedAsync();
        (await PreviewAsync($"users/{owner.Id}")).GetProperty("allowed").GetBoolean().Should().BeFalse();
        (await Operator.PostAsJsonAsync($"/admin/v1/users/{owner.Id}/actions/deactivate", new { inputs = new { } }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);

        await using var db = Factory.CreateDbContext();
        var cycle = new EvaluationCycle
        {
            Nombre = "Q1", EmpresaID = acme.Id, FechaInicio = DateTime.UtcNow, FechaFin = DateTime.UtcNow.AddDays(1),
        };
        db.EvaluationCycles.Add(cycle);
        await db.SaveChangesAsync();
        var tpl = new Template { Titulo = "T", EmpresaID = acme.Id };
        db.Templates.Add(tpl);
        await db.SaveChangesAsync();
        db.EvaluationSubmissions.Add(new EvaluationSubmission
        {
            EvaluationCycleId = cycle.Id, TemplateId = tpl.Id, EvaluatedUserId = report.Id, RespondentUserId = report.Id,
        });
        await db.SaveChangesAsync();

        (await PreviewAsync($"users/{report.Id}")).GetProperty("allowed").GetBoolean().Should().BeFalse();
        (await Delete($"users/{report.Id}", "report@acme.com")).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Delete_NeedsTheExactConfirmation_AndUnlinksWhatItHas()
    {
        var (_, owner, report) = await SeedAsync();
        (await Delete($"users/{report.Id}", "REPORT@acme.com")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await DeleteConfirmedAsync($"users/{report.Id}");

        await using var db = Factory.CreateDbContext();
        (await db.Users.AnyAsync(u => u.Id == report.Id)).Should().BeFalse();
        (await db.Users.AnyAsync(u => u.Id == owner.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task Templates_Questions_And_Cycles_AreCreatedAndRemoved()
    {
        var (acme, _, _) = await SeedAsync();
        var company = acme.Id.ToString();
        var template = await CreatedIdAsync("templates", new { company, title = "Base", startDate = "2026-01-01", endDate = "2026-12-31" });
        var question = await CreatedIdAsync("questions",
            new { template, text = "¿Cómo?", type = "choice", topic = "Equipo", options = "Bien\nMal", order = 1 });
        (await Create("questions", new { template, text = "x", type = "choice", topic = "t", options = "Solo", order = 2 }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Create("templates", new { company, title = "Al revés", startDate = "2026-02-01", endDate = "2026-01-01" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var cycle = await CreatedIdAsync("evaluation-cycles",
            new { company, type = "self", name = "Q1", startDate = "2026-01-01", endDate = "2026-03-31", active = true });
        (await PreviewAsync($"evaluation-cycles/{cycle}")).GetProperty("allowed").GetBoolean().Should().BeFalse();
        (await Operator.PatchAsJsonAsync($"/admin/v1/evaluation-cycles/{cycle}", new { changes = new { active = false } }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        await DeleteConfirmedAsync($"evaluation-cycles/{cycle}");
        await DeleteConfirmedAsync($"questions/{question}");
        await DeleteConfirmedAsync($"templates/{template}");
    }

    [Fact]
    public async Task DeletingACompany_TakesEverythingItOwns()
    {
        var (acme, _, _) = await SeedAsync();
        await CreatedIdAsync("departments", new { company = acme.Id.ToString(), name = "IT" });

        await DeleteConfirmedAsync($"companies/{acme.Id}");

        await using var db = Factory.CreateDbContext();
        (await db.Companies.AnyAsync(c => c.Id == acme.Id)).Should().BeFalse();
        (await db.Users.AnyAsync(u => u.EmpresaID == acme.Id)).Should().BeFalse();
    }

    [Fact]
    public async Task DeletingACompany_WithEvaluationsResultsAndAnalyses()
    {
        var (acme, owner, report) = await SeedAsync();
        await using (var db = Factory.CreateDbContext())
        {
            var department = new Department { Nombre = "IT", EmpresaID = acme.Id };
            var position = new JobPosition { Nombre = "Dev", EmpresaID = acme.Id };
            var template = new Template { Titulo = "T", EmpresaID = acme.Id };
            var question = new Question { Texto = "¿?", Template = template, Tipo = QuestionType.Estrellas };
            var cycle = new EvaluationCycle { Nombre = "Q", EmpresaID = acme.Id };
            db.AddRange(department, position, template, question, cycle);
            await db.SaveChangesAsync();
            var user = await db.Users.FirstAsync(u => u.Id == report.Id);
            (user.DepartamentoId, user.CargoId) = (department.Id, position.Id);
            var submission = new EvaluationSubmission
            {
                EvaluationCycleId = cycle.Id, TemplateId = template.Id, EvaluatedUserId = report.Id, RespondentUserId = owner.Id,
            };
            db.Add(submission);
            await db.SaveChangesAsync();
            db.AddRange(
                new Answer { EvaluationSubmissionId = submission.Id, QuestionId = question.Id, ValorNumerico = 4, EncryptedPayload = "x" },
                new EvaluationResult
                {
                    EvaluationCycleId = cycle.Id, TemplateId = template.Id, EvaluatedUserId = report.Id, CompletedByUserId = owner.Id, EncryptedSnapshot = "x",
                },
                new ClarificationRequest
                {
                    EvaluationCycleId = cycle.Id, TemplateId = template.Id, QuestionId = question.Id, EvaluatedUserId = report.Id,
                    ManagerUserId = owner.Id, RequestedByUserId = owner.Id, Mensaje = "m",
                },
                new DiscrepancyAcceptance
                {
                    EvaluationCycleId = cycle.Id, TemplateId = template.Id, QuestionId = question.Id, EvaluatedUserId = report.Id,
                    AcceptedByUserId = owner.Id,
                },
                new AiEvaluationAnalysis
                {
                    EmpresaID = acme.Id, EvaluationCycleId = cycle.Id, TemplateId = template.Id, EvaluatedUserId = report.Id,
                    RequestedByUserId = owner.Id, InputHash = "h",
                },
                new TemplateFavoriteList { Nombre = "F", UserId = owner.Id, Templates = [template] });
            await db.SaveChangesAsync();
        }

        await DeleteConfirmedAsync($"companies/{acme.Id}");

        await using var after = Factory.CreateDbContext();
        (await after.Companies.AnyAsync(c => c.Id == acme.Id)).Should().BeFalse();
        (await after.Users.AnyAsync(u => u.EmpresaID == acme.Id)).Should().BeFalse();
        (await after.AiEvaluationAnalyses.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task DeletingADepartmentOrPosition_KeepsItsPeople()
    {
        var (acme, _, report) = await SeedAsync();
        var company = acme.Id.ToString();
        var department = await CreatedIdAsync("departments", new { company, name = "IT" });
        var jobPosition = await CreatedIdAsync("job-positions", new { company, name = "Dev" });
        (await Operator.PatchAsJsonAsync($"/admin/v1/users/{report.Id}", new { changes = new { department, jobPosition } }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        await DeleteConfirmedAsync($"departments/{department}");
        await DeleteConfirmedAsync($"job-positions/{jobPosition}");

        await using var db = Factory.CreateDbContext();
        var user = await db.Users.FirstAsync(u => u.Id == report.Id);
        (user.DepartamentoId, user.CargoId).Should().Be((null, null));
    }

    [Theory]
    [InlineData(null, "admin_key_required")]
    [InlineData("a-wrong-key-that-is-long-enough-to-pass", "admin_key_invalid")]
    public async Task WithoutTheRightKey_NothingIsReadNorChanged(string? key, string code)
    {
        var response = await AdminClient(VexxenAdminTokens.Operator(), key).GetAsync("/admin/v1/companies");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await JsonAsync(response)).GetProperty("code").GetString().Should().Be(code);
    }

    [Fact]
    public async Task RepeatedKeyFailures_AreSlowedDown_WithoutBlockingWhoHasTheKey()
    {
        var wrong = AdminClient(VexxenAdminTokens.Operator(), "a-wrong-key-that-is-long-enough-to-pass");
        HttpResponseMessage last = null!;
        for (var i = 0; i < 21; i++) last = await wrong.GetAsync("/admin/v1/companies");

        last.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        last.Headers.RetryAfter.Should().NotBeNull();
        (await Operator.GetAsync("/admin/v1/companies")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task EveryChange_IsWrittenDown_WithItsOutcome_AndNoConfirmationText()
    {
        var (acme, owner, report) = await SeedAsync();
        await CreatedIdAsync("departments", new { company = acme.Id.ToString(), name = "IT" });
        await Delete($"users/{owner.Id}", "owner@acme.com");
        await DeleteConfirmedAsync($"users/{report.Id}");

        await using var db = Factory.CreateDbContext();
        var entries = await db.AdminAuditEntries.OrderBy(a => a.Id).ToListAsync();
        entries.Select(a => (a.Operation, a.Resource, a.Outcome)).Should().Equal(
            ("create", "departments", "ok"), ("delete", "users", "failed"), ("delete", "users", "ok"));
        entries.Should().OnlyContain(a => a.Email == "admin@vexxen.test");
        entries.Where(a => a.Operation == "delete").Should().OnlyContain(a => a.Detail == null);
    }
}
