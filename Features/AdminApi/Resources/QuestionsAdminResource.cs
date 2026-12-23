using evalflow_backend_api.Domain.Entities;
using evalflow_backend_api.Domain.Enums;
using evalflow_backend_api.Features.Admin.CreateAdministrator;
using evalflow_backend_api.Features.AdminApi.Access;
using evalflow_backend_api.Features.AdminApi.Contract;
using evalflow_backend_api.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;

namespace evalflow_backend_api.Features.AdminApi.Resources;

public sealed record QuestionAdminItem(string Id, AdminRef Template, string Text, string Type, string Topic, string? Options, int Order);

/// <summary>The questions of the templates. An answered one can't be changed in type nor deleted (its answers would go).</summary>
public class QuestionsAdminResource(AppDbContext dbContext) : IAdminResource
{
    public const string Key = "questions";

    private static readonly Dictionary<string, QuestionType> Types = new()
    {
        ["stars"] = QuestionType.Estrellas, ["choice"] = QuestionType.Seleccion, ["scale"] = QuestionType.Escala1a5,
    };

    private static readonly IReadOnlyList<EnumOption> TypeOptions = [new("stars", "Estrellas"), new("choice", "Selección"), new("scale", "Escala 1 a 5")];

    private static ActionInputDescriptor[] Details =>
    [
        new("text", "Pregunta", FieldTypes.Text, true) { MaxLength = 500 },
        new("type", "Tipo", FieldTypes.Enum, true) { Enum = TypeOptions },
        new("topic", "Tema", FieldTypes.String, true) { MaxLength = 80 },
        new("options", "Opciones, una por línea (solo en Selección)", FieldTypes.Text, false) { MaxLength = 2000 },
        new("order", "Orden", FieldTypes.Number, true) { Step = 1 },
    ];

    public static readonly ResourceDescriptor Definition = new(
        Key, "Preguntas", "Pregunta", "Evaluaciones", null,
        [
            new("text", "Pregunta", FieldTypes.Text),
            new("template", "Plantilla", FieldTypes.Ref) { Ref = new RefTarget(TemplatesAdminResource.Key) },
            new("type", "Tipo", FieldTypes.Enum) { Enum = TypeOptions },
            new("topic", "Tema", FieldTypes.String),
            new("options", "Opciones", FieldTypes.Text) { Nullable = true },
            new("order", "Orden", FieldTypes.Number),
        ],
        new ListDescriptor(["order", "text", "type", "topic", "template"], "order", ["order"], new SearchDescriptor("Texto"),
            [new("template", "Plantilla", FilterTypes.Ref) { Ref = new RefTarget(TemplatesAdminResource.Key) }]),
        true, [], [])
    {
        TitleField = "text",
        Edit = new EditDescriptor(null, Details),
        Create = new CreateDescriptor(null,
            [new ActionInputDescriptor("template", "Plantilla", FieldTypes.Ref, true) { Ref = new InputRef(TemplatesAdminResource.Key) }, .. Details]),
        Delete = new DeleteDescriptor("La pregunta no se puede recuperar."),
    };

    public ResourceDescriptor Descriptor => Definition;

    private IQueryable<Question> Visible() =>
        dbContext.Questions.Where(q => q.Template!.Empresa!.IdentificationId != CreateAdministratorCommand.InternalCompanyId);

    // Options is a list in the database and one line each here: built in memory.
    private static QuestionAdminItem ToItem(Question q) => new(
        q.Id.ToString(), new AdminRef(q.TemplateId.ToString(), q.Template!.Titulo), q.Texto,
        Types.FirstOrDefault(t => t.Value == q.Tipo).Key ?? q.Tipo.ToString().ToLowerInvariant(), q.Topic,
        q.Opciones is { Count: > 0 } ? string.Join('\n', q.Opciones) : null, q.Orden);

    public async Task<AdminListResult> ListAsync(AdminListQuery query, CancellationToken cancellationToken)
    {
        var records = Visible().AsNoTracking();
        if (query.Q is { } q)
        {
            var term = q.ToLowerInvariant();
            records = records.Where(x => x.Texto.ToLower().Contains(term));
        }
        if (query.Filter<RefFilterValue>("template") is { } template)
        {
            var templateId = AdminQueryExtensions.RefId(template);
            records = records.Where(x => x.TemplateId == templateId);
        }
        var total = await records.CountAsync(cancellationToken);
        var sorted = query.Sort.Descending
            ? records.OrderByDescending(x => x.TemplateId).ThenByDescending(x => x.Orden).ThenByDescending(x => x.Id)
            : records.OrderBy(x => x.TemplateId).ThenBy(x => x.Orden).ThenBy(x => x.Id);
        var page = await sorted.Include(x => x.Template).Page(query).ToListAsync(cancellationToken);
        return new AdminListResult(page.Select(ToItem).ToList<object>(), total);
    }

    public async Task<object?> GetAsync(string id, CancellationToken cancellationToken)
    {
        if (AdminQueryExtensions.ParseId(id) is not { } recordId) return null;
        var record = await Visible().AsNoTracking().Include(q => q.Template).FirstOrDefaultAsync(q => q.Id == recordId, cancellationToken);
        return record is null ? null : ToItem(record);
    }

    private static List<string> Lines(object? value) =>
        ((string?)value ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    // Only selection questions keep options, and they need at least two.
    private static void SetOptions(Question question, List<string> options)
    {
        if (question.Tipo != QuestionType.Seleccion) question.Opciones = null;
        else if (options.Count < 2)
            throw AdminApiException.InvalidInput("A selection question needs options", [new("options", "At least two, one per line")]);
        else question.Opciones = options;
    }

    private static int Order(object? value) => (int)Math.Clamp((decimal)value!, 0, 10_000);

    public async Task<string> CreateAsync(IReadOnlyDictionary<string, object?> values, CancellationToken cancellationToken)
    {
        var templateId = AdminQueryExtensions.InputId(values, "template");
        if (!await dbContext.Templates.AnyAsync(t => t.Id == templateId
                && t.Empresa!.IdentificationId != CreateAdministratorCommand.InternalCompanyId, cancellationToken))
            throw AdminApiException.InvalidInput("Unknown template", [new("template", "Unknown template")]);
        var question = new Question
        {
            TemplateId = templateId,
            Texto = AdminQueryExtensions.Text(values, "text")!,
            Topic = AdminQueryExtensions.Text(values, "topic")!,
            Tipo = Types[AdminQueryExtensions.Text(values, "type")!],
            Orden = Order(values["order"]),
        };
        SetOptions(question, Lines(values.GetValueOrDefault("options")));
        dbContext.Questions.Add(question);
        await dbContext.SaveChangesAsync(cancellationToken);
        return question.Id.ToString();
    }

    private async Task<Question> RequireAsync(string id, CancellationToken cancellationToken)
    {
        var recordId = AdminQueryExtensions.ParseId(id);
        return await Visible().FirstOrDefaultAsync(q => q.Id == recordId, cancellationToken)
               ?? throw AdminApiException.NotFound($"{Key}/{id} doesn't exist");
    }

    private Task<bool> AnsweredAsync(int questionId, CancellationToken cancellationToken) =>
        dbContext.Answers.AnyAsync(a => a.QuestionId == questionId, cancellationToken);

    public async Task<object> EditAsync(string id, IReadOnlyDictionary<string, object?> changes, CancellationToken cancellationToken)
    {
        var question = await RequireAsync(id, cancellationToken);
        var options = changes.ContainsKey("options") ? Lines(changes["options"]) : question.Opciones ?? [];
        if (changes.ContainsKey("type"))
        {
            var type = Types[AdminQueryExtensions.Text(changes, "type")!];
            if (type != question.Tipo && await AnsweredAsync(question.Id, cancellationToken))
                throw AdminApiException.Conflict("It already has answers: its type can't change.");
            question.Tipo = type;
        }
        if (changes.ContainsKey("text")) question.Texto = AdminQueryExtensions.Text(changes, "text")!;
        if (changes.ContainsKey("topic")) question.Topic = AdminQueryExtensions.Text(changes, "topic")!;
        if (changes.ContainsKey("order")) question.Orden = Order(changes["order"]);
        SetOptions(question, options);
        await dbContext.SaveChangesAsync(cancellationToken);
        return (await GetAsync(id, cancellationToken))!;
    }

    public async Task<DeletePreview?> PreviewDeleteAsync(string id, AdminCaller caller, CancellationToken cancellationToken)
    {
        if (AdminQueryExtensions.ParseId(id) is not { } recordId) return null;
        var record = await Visible().AsNoTracking().FirstOrDefaultAsync(q => q.Id == recordId, cancellationToken);
        if (record is null) return null;
        var reason = await AnsweredAsync(recordId, cancellationToken) ? "It already has answers: it can't be deleted." : null;
        return AdminQueryExtensions.Preview(record.Id.ToString(), reason);
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        dbContext.Questions.Remove(await RequireAsync(id, cancellationToken));
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
